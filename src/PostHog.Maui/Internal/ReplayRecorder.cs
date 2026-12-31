using System.Diagnostics;
using PostHog.Replay;

namespace PostHog.Maui.Internal;

/// <summary>
/// The platform-neutral half of screenshot replay, shared by the Windows and Android recorders: the low-priority
/// loop thread, session segments (a new session starts with meta and a full snapshot), the scene and replay touches.
/// The platform supplies <c>grab</c>, which returns this frame's window shots or null when the frame must be skipped.
/// </summary>
internal sealed class ReplayRecorder
{
    /// <summary>Touches held between frames, oldest dropped first, in case frames keep failing.</summary>
    internal const int MaxPendingTouches = 1000;

    static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    readonly object _sync = new();
    readonly object _lifecycle = new();
    readonly object _frame = new();
    readonly ReplayScene _scene = new();
    readonly List<RREvent> _touches = [];
    readonly Func<string?> _sessionToRecord;
    readonly Func<string> _href;
    readonly Func<IReadOnlyList<WindowShot>?> _grab;
    readonly Action _newSegment;
    readonly Func<IReadOnlyList<RREvent>, string, long, bool> _send;
    readonly Func<long> _maskingGeneration;
    readonly Func<TimeSpan> _throttle;
    readonly Func<long> _now;
    string? _sessionId;
    volatile CancellationTokenSource? _run;
    Thread? _thread;
    volatile bool _recording;
    volatile bool _resetRequested;

    /// <param name="sessionToRecord">The session to record now, or null when replay must not record.</param>
    /// <param name="href">The current screen's URL, for meta events.</param>
    /// <param name="grab">Grabs this frame's window shots; null skips the frame (for example, the UI thread is busy).</param>
    /// <param name="newSegment">Forgets per-window state (last hashes), so the next frame sends every window's pixels.</param>
    /// <param name="send">Queues the events for the session, with the masking generation the frame was grabbed under; false when rejected.</param>
    /// <param name="throttle">The minimum time between frames.</param>
    /// <param name="maskingGeneration">Changes when a resolved mask flag turns on; a frame grabbed across a change is dropped.</param>
    /// <param name="now">The clock, in Unix milliseconds.</param>
    public ReplayRecorder(
        Func<string?> sessionToRecord,
        Func<string> href,
        Func<IReadOnlyList<WindowShot>?> grab,
        Action newSegment,
        Func<IReadOnlyList<RREvent>, string, long, bool> send,
        Func<TimeSpan> throttle,
        Func<long> maskingGeneration,
        Func<long>? now = null)
    {
        _sessionToRecord = sessionToRecord;
        _href = href;
        _grab = grab;
        _newSegment = newSegment;
        _send = send;
        _throttle = throttle;
        _maskingGeneration = maskingGeneration;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool IsRunning => _run is not null;

    /// <summary>Whether a full snapshot was sent for the current session, so touches can be mapped and sent.</summary>
    public bool IsRecording => _recording;

    public void Start()
    {
        lock (_lifecycle)
        {
            if (_run is not null)
            {
                return;
            }
            // Each run has its own token, so a loop Stop left behind (it timed out) never resumes. Frames are
            // serialized by _frame, so even that loop's last frame can't overlap the new loop's.
            var run = new CancellationTokenSource();
            _run = run;
            _thread = new Thread(() => Loop(run))
            {
                IsBackground = true,
                Name = "PostHog replay",
                Priority = ThreadPriority.Lowest, // audio or video work in the same process must never wait for us
            };
            _thread.Start();
        }
    }

    /// <summary>Stops the loop and waits, up to 2 seconds, for the frame in flight. From the loop itself it doesn't wait.</summary>
    public void Stop()
    {
        Thread? thread;
        lock (_lifecycle)
        {
            if (_run is not { } run)
            {
                return;
            }
            _run = null; // before Cancel, so the loop sees it stopped for good when it wakes
            run.Cancel();
            thread = _thread;
            _thread = null;
        }
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(StopTimeout);
        }
    }

    /// <summary>
    /// Starts a new segment at the next frame: the scene and window hashes are forgotten, so it sends meta and a full
    /// snapshot with the current masks even when nothing changed. Safe from any thread; the recorder thread does it.
    /// </summary>
    public void ResetSegment() => _resetRequested = true;

    /// <summary>Records one frame. The loop calls it; tests call it directly.</summary>
    public void RecordFrame()
    {
        lock (_frame)
        {
            RecordFrameCore();
        }
    }

    void RecordFrameCore()
    {
        try
        {
            if (_resetRequested)
            {
                _resetRequested = false;
                StopSegment();
            }
            // Read before the session decision and before grab computes the masks, so a config applied after either
            // (stricter flags, or replay no longer permitted) is caught below.
            var generation = _maskingGeneration();
            var sessionId = _sessionToRecord();
            if (sessionId is null)
            {
                StopSegment();
                return;
            }
            if (sessionId != _sessionId)
            {
                StopSegment();
                _sessionId = sessionId;
            }
            if (_grab() is not { } shots)
            {
                return;
            }
            if (_resetRequested || generation != _maskingGeneration())
            {
                StopSegment(); // never sent (sdk-specs session-replay-privacy); the next frame starts a new segment
                return;
            }

            List<RREvent> events;
            lock (_sync)
            {
                events = _scene.Update(shots, _now(), _href()).ToList();
                _recording = _scene.Box is not null;
                // The touches happened before this frame: after an opening Meta and full snapshot, before the changes,
                // so timestamps stay in order.
                events.InsertRange(events.TakeWhile(e => e is RRMetaEvent or RRFullSnapshotEvent).Count(), _touches);
                _touches.Clear();
            }
            if (events.Count > 0 && !_send(events, sessionId, generation))
            {
                StopSegment(); // the scene counts the frame as sent; the next one must start a new full snapshot
            }
        }
#pragma warning disable CA1031 // The recorder must never crash the app.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Start over with a full snapshot. The window hashes go too, or unchanged windows would never be resent.
            StopSegment();
        }
    }

    /// <summary>
    /// Adds a replay touch at a point in a window (DIPs), unless it falls on a masked area (it could reveal what was
    /// typed there) or the window isn't in the scene yet.
    /// </summary>
    public void AddTouch(int windowId, double x, double y, RRMouseInteraction type, IEnumerable<Rect> masks)
    {
        if (!_recording)
        {
            return;
        }
        lock (_sync)
        {
            if (masks.Any(m => m.Contains(x, y)) || !_scene.TryMapToScene(windowId, x, y, out var sceneX, out var sceneY))
            {
                return;
            }
            if (_touches.Count >= MaxPendingTouches)
            {
                _touches.RemoveAt(0);
            }
            _touches.Add(new RRIncrementalMouseInteractionEvent(new RRIncrementalMouseInteractionData(0, type, sceneX, sceneY), _now()));
        }
    }

    void Loop(CancellationTokenSource run)
    {
        using (run)
        {
            var token = run.Token;
            while (!token.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                RecordFrame();
                var delay = _throttle() - Stopwatch.GetElapsedTime(started);
                if (token.WaitHandle.WaitOne(delay > TimeSpan.FromMilliseconds(50) ? delay : TimeSpan.FromMilliseconds(50)))
                {
                    break;
                }
            }
        }
        if (_run is null)
        {
            _recording = false;
        }
    }

    void StopSegment()
    {
        lock (_sync)
        {
            _recording = false;
            _scene.Reset();
            _touches.Clear();
        }
        _newSegment();
    }
}
