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
    readonly object _sync = new();
    readonly ReplayScene _scene = new();
    readonly List<RREvent> _touches = [];
    readonly Func<string?> _sessionToRecord;
    readonly Func<string> _href;
    readonly Func<IReadOnlyList<WindowShot>?> _grab;
    readonly Action _newSegment;
    readonly Action<IReadOnlyList<RREvent>, string> _send;
    readonly Func<TimeSpan> _throttle;
    readonly Func<long> _now;
    string? _sessionId;
    volatile bool _running;
    volatile bool _recording;

    /// <param name="sessionToRecord">The session to record now, or null when replay must not record.</param>
    /// <param name="href">The current screen's URL, for meta events.</param>
    /// <param name="grab">Grabs this frame's window shots; null skips the frame (for example, the UI thread is busy).</param>
    /// <param name="newSegment">Forgets per-window state (last hashes), so the next frame sends every window's pixels.</param>
    /// <param name="send">Queues the events for the session.</param>
    /// <param name="throttle">The minimum time between frames.</param>
    /// <param name="now">The clock, in Unix milliseconds.</param>
    public ReplayRecorder(
        Func<string?> sessionToRecord,
        Func<string> href,
        Func<IReadOnlyList<WindowShot>?> grab,
        Action newSegment,
        Action<IReadOnlyList<RREvent>, string> send,
        Func<TimeSpan> throttle,
        Func<long>? now = null)
    {
        _sessionToRecord = sessionToRecord;
        _href = href;
        _grab = grab;
        _newSegment = newSegment;
        _send = send;
        _throttle = throttle;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool IsRunning => _running;

    /// <summary>Whether a full snapshot was sent for the current session, so touches can be mapped and sent.</summary>
    public bool IsRecording => _recording;

    public void Start()
    {
        lock (_sync)
        {
            if (_running)
            {
                return;
            }
            _running = true;
            new Thread(Loop)
            {
                IsBackground = true,
                Name = "PostHog replay",
                Priority = ThreadPriority.Lowest, // audio or video work in the same process must never wait for us
            }.Start();
        }
    }

    public void Stop() => _running = false;

    /// <summary>Records one frame. The loop calls it; tests call it directly.</summary>
    public void RecordFrame()
    {
        try
        {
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

            List<RREvent> events;
            lock (_sync)
            {
                events = _scene.Update(shots, _now(), _href()).ToList();
                _recording = _scene.Box is not null;
                events.AddRange(_touches);
                _touches.Clear();
            }
            if (events.Count > 0)
            {
                _send(events, sessionId);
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
            _touches.Add(new RRIncrementalMouseInteractionEvent(new RRIncrementalMouseInteractionData(0, type, sceneX, sceneY), _now()));
        }
    }

    void Loop()
    {
        while (_running)
        {
            var started = Stopwatch.GetTimestamp();
            RecordFrame();
            var delay = _throttle() - Stopwatch.GetElapsedTime(started);
            Thread.Sleep(delay > TimeSpan.FromMilliseconds(50) ? delay : TimeSpan.FromMilliseconds(50));
        }
        _recording = false;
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
