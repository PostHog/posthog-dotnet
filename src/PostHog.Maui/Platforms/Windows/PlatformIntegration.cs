using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using PostHog.Maui.Platforms.Windows;
using PostHog.Replay;
using WinPoint = Windows.Foundation.Point;
using WinRect = Windows.Foundation.Rect;
using XamlWindow = Microsoft.UI.Xaml.Window;

namespace PostHog.Maui.Internal;

/// <summary>
/// Windows (WinUI 3): pointer hooks for autocapture, heatmaps and replay touches, and the screenshot recorder.
/// The recorder runs on its own lowest-priority thread. Per frame it asks the UI thread (at low dispatcher priority)
/// only for each window's handle, scale and mask rectangles; grabbing, masking, hashing and JPEG encoding happen on
/// the recorder thread.
/// </summary>
internal sealed class PlatformIntegration
{
    const double ClickSlopDips = 10;

    readonly PostHogMauiClient _client;
    readonly object _sync = new();
    readonly Dictionary<XamlWindow, Tracked> _windows = [];
    readonly ReplayScene _scene = new();
    readonly List<RREvent> _touches = [];
    readonly string? _dumpDirectory = Environment.GetEnvironmentVariable("POSTHOG_MAUI_REPLAY_DUMP_DIR");
    int _nextWindowId = 1;
    int _visibleWindows;
    Thread? _thread;
    volatile bool _running;
    string? _sessionId;
    volatile bool _recording;

    public PlatformIntegration(PostHogMauiClient client) => _client = client;

    public bool IsReplayRunning => _running;

    public void AttachWindow(XamlWindow window)
    {
        lock (_sync)
        {
            if (_windows.ContainsKey(window))
            {
                return;
            }
            _windows[window] = new Tracked(_nextWindowId++, window);
            _visibleWindows++;
        }
        window.Activated += OnActivated;
    }

    public void DetachWindow(XamlWindow window)
    {
        Tracked? tracked;
        lock (_sync)
        {
            if (!_windows.Remove(window, out tracked))
            {
                return;
            }
            if (tracked.Visible)
            {
                _visibleWindows--;
            }
        }
        window.Activated -= OnActivated;
        tracked.Detach();
        if (_windows.Count == 0)
        {
            _ = _client.App.FlushAsync();
        }
    }

    public void OnWindowVisibilityChanged(XamlWindow window, bool visible)
    {
        int count;
        lock (_sync)
        {
            if (!_windows.TryGetValue(window, out var tracked) || tracked.Visible == visible)
            {
                return;
            }
            tracked.Visible = visible;
            count = _visibleWindows += visible ? 1 : -1;
        }
        // A desktop app is "backgrounded" when none of its windows is visible (all minimized or hidden).
        if (count == 0)
        {
            _client.OnBackground();
        }
        else if (visible && count == 1)
        {
            _client.OnForeground();
        }
    }

    public void StartReplay()
    {
        lock (_sync)
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _thread = new Thread(RecordLoop)
            {
                IsBackground = true,
                Name = "PostHog replay",
                Priority = ThreadPriority.Lowest, // audio capture in the same process must never wait for us
            };
            _thread.Start();
        }
    }

    public void StopReplay() => _running = false;

    public void Dispose()
    {
        _running = false;
        lock (_sync)
        {
            foreach (var tracked in _windows.Values)
            {
                tracked.Detach();
            }
            _windows.Clear();
        }
    }

    void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        _client.EnsureAppHooks();
        Tracked? tracked;
        lock (_sync)
        {
            _windows.TryGetValue((XamlWindow)sender, out tracked);
        }
        if (tracked is not null && tracked.Content is null && tracked.Window.Content is UIElement content)
        {
            tracked.Attach(content, this);
        }
    }

    // ---------- pointer input (UI thread) ----------

    void OnPointerPressed(Tracked tracked, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(tracked.Content).Position;
        tracked.Presses[e.Pointer.PointerId] = point;
        AddTouch(tracked, point, RRMouseInteraction.TouchStart);
    }

    void OnPointerReleased(Tracked tracked, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(tracked.Content).Position;
        AddTouch(tracked, point, RRMouseInteraction.TouchEnd);
        if (!tracked.Presses.Remove(e.Pointer.PointerId, out var pressed)
            || Math.Abs(point.X - pressed.X) + Math.Abs(point.Y - pressed.Y) > ClickSlopDips)
        {
            return; // a drag, not a click
        }

        var options = _client.Options;
        if (!options.Autocapture.Enabled && !options.Heatmaps.Enabled)
        {
            return;
        }
        Element? hit = null;
        if (options.Autocapture.Enabled || options.Heatmaps.Enabled)
        {
            var mauiWindow = FindMauiWindow(tracked.Window);
            hit = mauiWindow?.GetVisualTreeElements(point.X, point.Y).OfType<Element>().FirstOrDefault();
        }
        var size = tracked.Content!.ActualSize;
        _client.OnClick(hit, point.X, point.Y, size.X, size.Y, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    void OnPointerMoved(Tracked tracked, PointerRoutedEventArgs e)
    {
        if (!_client.Options.Heatmaps.Enabled || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
        {
            return;
        }
        tracked.LastMove = e.GetCurrentPoint(tracked.Content).Position;
        tracked.RestTimer ??= CreateRestTimer(tracked);
        tracked.RestTimer.Stop();
        tracked.RestTimer.Start();
    }

    DispatcherQueueTimer CreateRestTimer(Tracked tracked)
    {
        var timer = tracked.Window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            var size = tracked.Content?.ActualSize ?? default;
            _client.OnMouseRest(tracked.LastMove.X, tracked.LastMove.Y, size.X, size.Y);
        };
        return timer;
    }

    void AddTouch(Tracked tracked, WinPoint point, RRMouseInteraction type)
    {
        if (!_recording || !_client.Options.SessionReplay.CaptureTouches)
        {
            return;
        }
        lock (_sync)
        {
            // Touches on masked areas could reveal what was typed there.
            if (tracked.Masks.Any(m => m.Contains(point.X, point.Y))
                || !_scene.TryMapToScene(tracked.Id, point.X, point.Y, out var x, out var y))
            {
                return;
            }
            _touches.Add(new RRIncrementalMouseInteractionEvent(
                new RRIncrementalMouseInteractionData(0, type, x, y),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
    }

    static Microsoft.Maui.Controls.Window? FindMauiWindow(XamlWindow window) =>
        Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault(w => ReferenceEquals(w.Handler?.PlatformView, window));

    // ---------- recorder (its own thread) ----------

    void RecordLoop()
    {
        while (_running)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                RecordFrame();
            }
#pragma warning disable CA1031 // The recorder must never crash the app.
            catch (Exception)
#pragma warning restore CA1031
            {
                _scene.Reset();
            }
            var elapsed = Stopwatch.GetElapsedTime(started);
            var delay = _client.Options.SessionReplay.ThrottleDelay - elapsed;
            Thread.Sleep(delay > TimeSpan.FromMilliseconds(50) ? delay : TimeSpan.FromMilliseconds(50));
        }
        _recording = false;
    }

    void RecordFrame()
    {
        var sessionId = _client.SessionId;
        if (!_client.ShouldRecord || sessionId is null)
        {
            StopRecordingSegment();
            return;
        }
        if (sessionId != _sessionId)
        {
            // A new session starts with meta and a full snapshot.
            StopRecordingSegment();
            _sessionId = sessionId;
        }

        var frames = GatherOnUiThread();
        if (frames is null)
        {
            return; // UI thread busy: skip this frame
        }

        var shots = new List<WindowShot>();
        foreach (var frame in frames)
        {
            if (Grab(frame) is { } shot)
            {
                shots.Add(shot);
            }
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        List<RREvent> events;
        lock (_sync)
        {
            events = _scene.Update(shots, timestamp, ScreenNames.HeatmapUrl(_client.Options.Heatmaps.UrlPrefix, _client.CurrentScreen).ToString()).ToList();
            _recording = _scene.Box is not null;
            events.AddRange(_touches);
            _touches.Clear();
        }
        if (events.Count > 0)
        {
            _client.App.CaptureSnapshot(events, sessionId);
        }
    }

    void StopRecordingSegment()
    {
        lock (_sync)
        {
            _recording = false;
            _scene.Reset();
            _touches.Clear();
            foreach (var tracked in _windows.Values)
            {
                tracked.LastHash = null;
            }
        }
    }

    sealed record FrameInput(Tracked Tracked, IntPtr Hwnd, double Scale, List<Rect> Masks);

    List<FrameInput>? GatherOnUiThread()
    {
        Tracked[] windows;
        lock (_sync)
        {
            windows = _windows.Values.Where(w => w.Visible).ToArray();
        }
        if (windows.Length == 0)
        {
            return [];
        }

        var done = new TaskCompletionSource<List<FrameInput>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = windows[0].Window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try
            {
                done.SetResult(windows.Select(Describe).OfType<FrameInput>().ToList());
            }
#pragma warning disable CA1031 // Report any failure to the recorder thread.
            catch (Exception e)
#pragma warning restore CA1031
            {
                done.SetException(e);
            }
        });
        return queued && done.Task.Wait(TimeSpan.FromSeconds(2)) ? done.Task.Result : null;
    }

    FrameInput? Describe(Tracked tracked)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(tracked.Window);
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return null;
        }
        var scale = tracked.Window.Content?.XamlRoot?.RasterizationScale ?? NativeMethods.GetDpiForWindow(hwnd) / 96.0;
        var masks = new List<Rect>();
        if (FindMauiWindow(tracked.Window) is IVisualTreeElement root)
        {
            MaskRules.Collect(root, _client.Options, _client.MaskAllText, _client.MaskAllImages, PlatformBounds, masks);
        }
        lock (_sync)
        {
            tracked.Masks = masks;
        }
        return new FrameInput(tracked, hwnd, scale, masks);
    }

    /// <summary>An element's bounds relative to its window's client area, in DIPs.</summary>
    static Rect? PlatformBounds(VisualElement element)
    {
        if (element.Handler?.PlatformView is not FrameworkElement view || view.XamlRoot is null || view.ActualWidth <= 0)
        {
            return null;
        }
        var bounds = view.TransformToVisual(null).TransformBounds(new WinRect(0, 0, view.ActualWidth, view.ActualHeight));
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    WindowShot? Grab(FrameInput frame)
    {
        var started = Stopwatch.GetTimestamp();
        if (WindowCapture.Capture(frame.Hwnd, frame.Tracked.Buffer) is not { } capture)
        {
            return null;
        }
        var captured = Stopwatch.GetElapsedTime(started);
        var (pixels, client) = capture;
        frame.Tracked.Buffer = pixels;
        int width = client.Right - client.Left, height = client.Bottom - client.Top;
        var scale = frame.Scale;
        WindowCapture.PaintMasks(
            pixels,
            width,
            height,
            frame.Masks.Select(m => new Rect(m.X * scale, m.Y * scale, m.Width * scale, m.Height * scale)));

        var bounds = new Rect(client.Left / scale, client.Top / scale, width / scale, height / scale);
        var hash = WindowCapture.Hash(pixels);
        var hashed = Stopwatch.GetElapsedTime(started);
        if (hash == frame.Tracked.LastHash)
        {
            Dump(frame.Tracked.Id, null, captured, hashed, hashed);
            return new WindowShot(frame.Tracked.Id, bounds, null);
        }
        frame.Tracked.LastHash = hash;

        var base64 = WindowCapture.EncodeJpeg(
            pixels,
            width,
            height,
            (int)Math.Round(width / scale),
            (int)Math.Round(height / scale),
            _client.Options.SessionReplay.ScreenshotQuality);
        Dump(frame.Tracked.Id, base64, captured, hashed, Stopwatch.GetElapsedTime(started));
        return new WindowShot(frame.Tracked.Id, bounds, base64);
    }

    /// <summary>Diagnostics: <c>POSTHOG_MAUI_REPLAY_DUMP_DIR</c> saves each encoded frame and every frame's timings.</summary>
    void Dump(int windowId, string? base64, TimeSpan captured, TimeSpan hashed, TimeSpan total)
    {
        if (_dumpDirectory is null)
        {
            return;
        }
        Directory.CreateDirectory(_dumpDirectory);
        var name = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-w{windowId}");
        var bytes = base64 is null ? [] : Convert.FromBase64String(base64.Substring(base64.IndexOf(',', StringComparison.Ordinal) + 1));
        if (bytes.Length > 0)
        {
            File.WriteAllBytes(Path.Combine(_dumpDirectory, name + ".jpg"), bytes);
        }
        File.AppendAllText(
            Path.Combine(_dumpDirectory, "timings.csv"),
            string.Create(CultureInfo.InvariantCulture, $"{name},capture={captured.TotalMilliseconds:F1},hash={hashed.TotalMilliseconds:F1},total={total.TotalMilliseconds:F1},bytes={bytes.Length}\n"));
    }

    sealed class Tracked(int id, XamlWindow window)
    {
        PointerEventHandler? _pressed;
        PointerEventHandler? _released;
        PointerEventHandler? _moved;

        public int Id { get; } = id;
        public XamlWindow Window { get; } = window;
        public UIElement? Content { get; private set; }
        public bool Visible { get; set; } = true;
        public long? LastHash { get; set; }
        public byte[]? Buffer { get; set; }
        public List<Rect> Masks { get; set; } = [];
        public Dictionary<uint, WinPoint> Presses { get; } = [];
        public WinPoint LastMove { get; set; }
        public DispatcherQueueTimer? RestTimer { get; set; }

        public void Attach(UIElement content, PlatformIntegration owner)
        {
            Content = content;
            _pressed = (_, e) => owner.OnPointerPressed(this, e);
            _released = (_, e) => owner.OnPointerReleased(this, e);
            _moved = (_, e) => owner.OnPointerMoved(this, e);
            // handledEventsToo: buttons mark pointer events handled, and we still want to see them.
            content.AddHandler(UIElement.PointerPressedEvent, _pressed, true);
            content.AddHandler(UIElement.PointerReleasedEvent, _released, true);
            content.AddHandler(UIElement.PointerMovedEvent, _moved, true);
        }

        public void Detach()
        {
            if (Content is null)
            {
                return;
            }
            Content.RemoveHandler(UIElement.PointerPressedEvent, _pressed);
            Content.RemoveHandler(UIElement.PointerReleasedEvent, _released);
            Content.RemoveHandler(UIElement.PointerMovedEvent, _moved);
            RestTimer?.Stop();
            Content = null;
        }
    }
}
