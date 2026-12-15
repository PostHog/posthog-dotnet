using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using System.Runtime.InteropServices;
using Activity = Android.App.Activity;
using Android.Graphics;
using Color = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;
using Handler = Android.OS.Handler;
using HandlerThread = Android.OS.HandlerThread;
using Android.Views;
using Android.Views.Accessibility;
using PostHog.Replay;
using AView = Android.Views.View;
using MauiWindow = Microsoft.Maui.Controls.Window;
using Window = Android.Views.Window;
using Rect = Microsoft.Maui.Graphics.Rect;

namespace PostHog.Maui.Internal;

/// <summary>
/// Android: a <see cref="Window.ICallback"/> wrapper on the MAUI activity sees every touch (even ones a button
/// consumes) for autocapture, heatmaps and replay touches, as posthog-android does. The recorder runs on its own
/// low-priority thread; per frame it asks the UI thread only for the mask rectangles, then grabs the window with
/// <see cref="PixelCopy"/> (API 26+, includes WebView and SurfaceView content), downscales to DIPs, paints the masks,
/// hashes and JPEG-encodes off the UI thread.
/// </summary>
internal sealed class PlatformIntegration : IDisposable
{
    const double ClickSlopDips = 10;
    const int WindowId = 1;

    readonly PostHogMauiClient _client;
    readonly object _sync = new();
    readonly ReplayScene _scene = new();
    readonly List<RREvent> _touches = [];
    readonly string? _dumpDirectory = Environment.GetEnvironmentVariable("POSTHOG_MAUI_REPLAY_DUMP_DIR");
    WeakReference<Activity>? _activity;
    volatile bool _resumed;
    List<Rect> _masks = [];
    (float X, float Y)? _press;
    Thread? _thread;
    HandlerThread? _copyThread;
    Handler? _copyHandler;
    volatile bool _running;
    volatile bool _recording;
    string? _sessionId;
    long? _lastHash;
    int[]? _pixels;
    Bitmap? _bitmap;

    public PlatformIntegration(PostHogMauiClient client) => _client = client;

    public bool IsReplayRunning => _running;

    public void OnResumed(Activity activity)
    {
        _activity = new WeakReference<Activity>(activity);
        _resumed = true;
        _client.EnsureAppHooks();
        if (activity.Window is { } window && window.Callback is not TouchCallback)
        {
            window.Callback = new TouchCallback(window.Callback, this);
        }
    }

    public void OnPaused() => _resumed = false;

    public void StartReplay()
    {
        lock (_sync)
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _thread = new Thread(RecordLoop) { IsBackground = true, Name = "PostHog replay", Priority = System.Threading.ThreadPriority.Lowest };
            _thread.Start();
        }
    }

    public void StopReplay() => _running = false;

    public void Dispose()
    {
        _running = false;
        _copyThread?.QuitSafely();
        _copyHandler?.Dispose();
        _copyThread?.Dispose();
        _bitmap?.Dispose();
    }

    // ---------- touch input (UI thread) ----------

    void OnTouch(MotionEvent e)
    {
        var activity = CurrentActivity();
        var density = activity?.Resources?.DisplayMetrics?.Density ?? 1f;
        double x = e.GetX() / density, y = e.GetY() / density;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _press = (e.GetX(), e.GetY());
                AddTouch(x, y, RRMouseInteraction.TouchStart);
                break;
            case MotionEventActions.Up:
                AddTouch(x, y, RRMouseInteraction.TouchEnd);
                if (_press is not { } press || (Math.Abs(e.GetX() - press.X) + Math.Abs(e.GetY() - press.Y)) / density > ClickSlopDips)
                {
                    _press = null;
                    return; // a scroll or drag, not a tap
                }
                _press = null;
                OnTap(activity, x, y, density);
                break;
            case MotionEventActions.Cancel:
                _press = null;
                break;
        }
    }

    void OnTap(Activity? activity, double x, double y, float density)
    {
        var options = _client.Options;
        if ((!options.Autocapture.Enabled && !options.Heatmaps.Enabled) || activity?.Window?.DecorView is not { } decor)
        {
            return;
        }
        var hit = FindMauiWindow(activity)?.GetVisualTreeElements(x, y).OfType<Element>().FirstOrDefault();
        _client.OnClick(hit, x, y, decor.Width / density, decor.Height / density, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    void AddTouch(double x, double y, RRMouseInteraction type)
    {
        if (!_recording || !_client.Options.SessionReplay.CaptureTouches)
        {
            return;
        }
        lock (_sync)
        {
            // Touches on masked areas could reveal what was typed there.
            if (_masks.Any(m => m.Contains(x, y)) || !_scene.TryMapToScene(WindowId, x, y, out var sceneX, out var sceneY))
            {
                return;
            }
            _touches.Add(new RRIncrementalMouseInteractionEvent(
                new RRIncrementalMouseInteractionData(0, type, sceneX, sceneY),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
    }

    Activity? CurrentActivity() => _activity is not null && _activity.TryGetTarget(out var activity) ? activity : null;

    static MauiWindow? FindMauiWindow(Activity activity) =>
        Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault(w => ReferenceEquals(w.Handler?.PlatformView, activity));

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
                lock (_sync)
                {
                    _scene.Reset();
                }
            }
            var delay = _client.Options.SessionReplay.ThrottleDelay - Stopwatch.GetElapsedTime(started);
            Thread.Sleep(delay > TimeSpan.FromMilliseconds(50) ? delay : TimeSpan.FromMilliseconds(50));
        }
        _recording = false;
    }

    void RecordFrame()
    {
        var sessionId = _client.SessionId;
        if (!_client.ShouldRecord || sessionId is null || !OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            StopRecordingSegment();
            return;
        }
        if (sessionId != _sessionId)
        {
            StopRecordingSegment(); // a new session starts with meta and a full snapshot
            _sessionId = sessionId;
        }
        if (!_resumed || CurrentActivity() is not { } activity || Grab(activity) is not { } shot)
        {
            return;
        }

        List<RREvent> events;
        lock (_sync)
        {
            var href = ScreenNames.HeatmapUrl(_client.Options.Heatmaps.UrlPrefix, _client.CurrentScreen).ToString();
            events = _scene.Update([shot], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), href).ToList();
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
            _lastHash = null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    WindowShot? Grab(Activity activity)
    {
        var started = Stopwatch.GetTimestamp();
        var frame = OnUiThread(activity, () =>
        {
            if (activity.Window is not { } window || window.DecorView is not { Width: > 0, Height: > 0 } decor)
            {
                return null;
            }
            var density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
            var masks = new List<Rect>();
            if (FindMauiWindow(activity) is IVisualTreeElement root)
            {
                MaskRules.Collect(root, _client.Options, _client.MaskAllText, _client.MaskAllImages, e => Bounds(e, density), masks);
            }
            lock (_sync)
            {
                _masks = masks;
            }
            return new FrameInput(window, decor.Width, decor.Height, density, masks);
        });
        if (frame is null)
        {
            return null;
        }

        // PixelCopy scales the window straight into a DIP-sized bitmap (reused across frames), so no full-resolution
        // copy is ever made; the masks are painted on it before anything reads the pixels.
        int width = (int)Math.Round(frame.Width / frame.Density), height = (int)Math.Round(frame.Height / frame.Density);
        if (_bitmap is null || _bitmap.Width != width || _bitmap.Height != height)
        {
            _bitmap?.Dispose();
            _bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        }
        var scaled = _bitmap;
        if (!Copy(frame.Window, frame.Width, frame.Height, scaled))
        {
            return null;
        }
        var captured = Stopwatch.GetElapsedTime(started);

        using (var canvas = new Canvas(scaled))
        using (var black = new Paint { Color = Color.Black })
        {
            foreach (var mask in frame.Masks)
            {
                canvas.DrawRect((float)mask.Left, (float)mask.Top, (float)mask.Right, (float)mask.Bottom, black);
            }
        }

        var pixels = _pixels?.Length == width * height ? _pixels : _pixels = new int[width * height];
        scaled.GetPixels(pixels, 0, width, 0, 0, width, height);
        var hasher = new HashCode();
        hasher.AddBytes(MemoryMarshal.AsBytes(pixels.AsSpan()));
        long hash = hasher.ToHashCode();
        var hashed = Stopwatch.GetElapsedTime(started);
        var bounds = new Rect(0, 0, width, height);
        if (hash == _lastHash)
        {
            Dump(null, captured, hashed, hashed);
            return new WindowShot(WindowId, bounds, null);
        }
        _lastHash = hash;

        using var jpeg = new MemoryStream();
        scaled.Compress(Bitmap.CompressFormat.Jpeg!, Math.Clamp(_client.Options.SessionReplay.ScreenshotQuality, 1, 100), jpeg);
        var base64 = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg.GetBuffer(), 0, (int)jpeg.Length);
        Dump(base64, captured, hashed, Stopwatch.GetElapsedTime(started));
        return new WindowShot(WindowId, bounds, base64);
    }

    sealed record FrameInput(Window Window, int Width, int Height, float Density, List<Rect> Masks);

    /// <summary>An element's bounds in its window, in DIPs.</summary>
    static Rect? Bounds(VisualElement element, float density)
    {
        if (element.Handler?.PlatformView is not AView { IsShown: true, Width: > 0 } view)
        {
            return null;
        }
        var location = new int[2];
        view.GetLocationInWindow(location);
        return new Rect(location[0] / density, location[1] / density, view.Width / density, view.Height / density);
    }

    static T? OnUiThread<T>(Activity activity, Func<T?> work)
        where T : class
    {
        var done = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            try
            {
                done.SetResult(work());
            }
#pragma warning disable CA1031 // Report any failure to the recorder thread.
            catch (Exception e)
#pragma warning restore CA1031
            {
                done.SetException(e);
            }
        });
        return done.Task.Wait(TimeSpan.FromSeconds(2)) ? done.Task.Result : null; // UI thread busy: skip this frame
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    bool Copy(Window window, int width, int height, Bitmap destination)
    {
        if (_copyHandler is null)
        {
            _copyThread = new HandlerThread("PostHog replay copy", (int)Android.OS.ThreadPriority.Background);
            _copyThread.Start();
            _copyHandler = new Handler(_copyThread.Looper!);
        }
        using var listener = new CopyListener();
        using var source = new Android.Graphics.Rect(0, 0, width, height);
        PixelCopy.Request(window, source, destination, listener, _copyHandler);
        return listener.Done.Task.Wait(TimeSpan.FromSeconds(2)) && listener.Done.Task.Result == (int)PixelCopyResult.Success;
    }

    /// <summary>Diagnostics: <c>POSTHOG_MAUI_REPLAY_DUMP_DIR</c> saves each encoded frame and every frame's timings.</summary>
    void Dump(string? base64, TimeSpan captured, TimeSpan hashed, TimeSpan total)
    {
        if (_dumpDirectory is null)
        {
            return;
        }
        Directory.CreateDirectory(_dumpDirectory);
        var name = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-w{WindowId}");
        var bytes = base64 is null ? [] : Convert.FromBase64String(base64.Substring(base64.IndexOf(',', StringComparison.Ordinal) + 1));
        if (bytes.Length > 0)
        {
            File.WriteAllBytes(System.IO.Path.Combine(_dumpDirectory, name + ".jpg"), bytes);
        }
        File.AppendAllText(
            System.IO.Path.Combine(_dumpDirectory, "timings.csv"),
            string.Create(CultureInfo.InvariantCulture, $"{name},capture={captured.TotalMilliseconds:F1},hash={hashed.TotalMilliseconds:F1},total={total.TotalMilliseconds:F1},bytes={bytes.Length}\n"));
    }

    sealed class CopyListener : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        public TaskCompletionSource<int> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnPixelCopyFinished(int copyResult) => Done.TrySetResult(copyResult);
    }

    /// <summary>Forwards everything to the activity's own callback and watches touches on the way.</summary>
    sealed class TouchCallback(Window.ICallback? inner, PlatformIntegration owner) : Java.Lang.Object, Window.ICallback
    {
        public bool DispatchTouchEvent(MotionEvent? e)
        {
            var handled = inner?.DispatchTouchEvent(e) ?? false;
            if (e is not null)
            {
                try
                {
                    owner.OnTouch(e);
                }
#pragma warning disable CA1031 // Analytics must never break input.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
            return handled;
        }

        public bool DispatchGenericMotionEvent(MotionEvent? e) => inner?.DispatchGenericMotionEvent(e) ?? false;

        public bool DispatchKeyEvent(KeyEvent? e) => inner?.DispatchKeyEvent(e) ?? false;

        public bool DispatchKeyShortcutEvent(KeyEvent? e) => inner?.DispatchKeyShortcutEvent(e) ?? false;

        public bool DispatchPopulateAccessibilityEvent(AccessibilityEvent? e) => inner?.DispatchPopulateAccessibilityEvent(e) ?? false;

        public bool DispatchTrackballEvent(MotionEvent? e) => inner?.DispatchTrackballEvent(e) ?? false;

        public void OnActionModeFinished(ActionMode? mode) => inner?.OnActionModeFinished(mode);

        public void OnActionModeStarted(ActionMode? mode) => inner?.OnActionModeStarted(mode);

        public void OnAttachedToWindow() => inner?.OnAttachedToWindow();

        public void OnContentChanged() => inner?.OnContentChanged();

        public bool OnCreatePanelMenu(int featureId, IMenu menu) => inner?.OnCreatePanelMenu(featureId, menu) ?? false;

        public AView? OnCreatePanelView(int featureId) => inner?.OnCreatePanelView(featureId);

        public void OnDetachedFromWindow() => inner?.OnDetachedFromWindow();

        public bool OnMenuItemSelected(int featureId, IMenuItem item) => inner?.OnMenuItemSelected(featureId, item) ?? false;

        public bool OnMenuOpened(int featureId, IMenu menu) => inner?.OnMenuOpened(featureId, menu) ?? false;

        public void OnPanelClosed(int featureId, IMenu menu) => inner?.OnPanelClosed(featureId, menu);

        public bool OnPreparePanel(int featureId, AView? view, IMenu menu) => inner?.OnPreparePanel(featureId, view, menu) ?? false;

        public bool OnSearchRequested() => inner?.OnSearchRequested() ?? false;

        [System.Runtime.Versioning.SupportedOSPlatform("android23.0")]
        public bool OnSearchRequested(SearchEvent? searchEvent) => inner?.OnSearchRequested(searchEvent) ?? false;

        public void OnWindowAttributesChanged(WindowManagerLayoutParams? attrs) => inner?.OnWindowAttributesChanged(attrs);

        public void OnWindowFocusChanged(bool hasFocus) => inner?.OnWindowFocusChanged(hasFocus);

        public ActionMode? OnWindowStartingActionMode(ActionMode.ICallback? callback) => inner?.OnWindowStartingActionMode(callback);

        [System.Runtime.Versioning.SupportedOSPlatform("android23.0")]
        public ActionMode? OnWindowStartingActionMode(ActionMode.ICallback? callback, ActionModeType type) =>
            inner?.OnWindowStartingActionMode(callback, type);
    }
}
