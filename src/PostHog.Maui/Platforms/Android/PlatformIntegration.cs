using System.Diagnostics;
using System.Runtime.InteropServices;
using Activity = Android.App.Activity;
using Android.Graphics;
using Android.Runtime;
using Android.Text;
using Android.Text.Method;
using Android.Views;
using Android.Views.Accessibility;
using Android.Widget;
using Color = Android.Graphics.Color;
using Context = Android.Content.Context;
using ContextWrapper = Android.Content.ContextWrapper;
using Paint = Android.Graphics.Paint;
using Handler = Android.OS.Handler;
using HandlerThread = Android.OS.HandlerThread;
using PostHog.Replay;
using AView = Android.Views.View;
using MauiWindow = Microsoft.Maui.Controls.Window;
using Window = Android.Views.Window;
using Rect = Microsoft.Maui.Graphics.Rect;

namespace PostHog.Maui.Internal;

/// <summary>
/// Android: a <see cref="Window.ICallback"/> wrapper on the MAUI activity (and on each dialog window) sees every
/// touch, even ones a button consumes, for autocapture, heatmaps and replay touches, as posthog-android does.
/// Dialogs and popups are separate windows, found through the window manager's root views as posthog-android
/// (Curtains) does. The recorder runs on its own low-priority thread; per frame it asks the UI thread for the mask
/// rectangles and draws dialog and popup windows (<see cref="AView.Draw(Canvas)"/>), grabs the activity window with
/// <see cref="PixelCopy"/> (API 26+, includes WebView and SurfaceView content) at DIP size, then paints the masks,
/// hashes and JPEG-encodes off the UI thread. A window with <see cref="WindowManagerFlags.Secure"/> is recorded solid
/// black and its touches are ignored (sdk-specs session-replay-privacy, as posthog-android does).
/// </summary>
internal sealed class PlatformIntegration : IDisposable
{
    const int MainWindowId = 1;

    readonly PostHogMauiClient _client;
    readonly object _sync = new();

    // Held while bitmaps are drawn or read (Describe on the UI thread, Grab on the recorder thread) and while Dispose
    // frees them; the recorder doesn't hold it while it waits for the UI thread.
    readonly object _bitmaps = new();
    readonly ReplayRecorder _recorder;
    readonly Surface _main = new(MainWindowId);
    readonly Dictionary<AView, Surface> _roots = [];
    readonly List<WeakReference<Window>> _hooked = [];
    WeakReference<Activity>? _activity;
    volatile bool _resumed;
    volatile bool _disposed;
    HandlerThread? _copyThread;
    Handler? _copyHandler;

    public PlatformIntegration(PostHogMauiClient client)
    {
        _client = client;
        _recorder = new ReplayRecorder(
            () => client.ShouldRecord && OperatingSystem.IsAndroidVersionAtLeast(26) ? client.SessionId : null,
            () => ScreenNames.HeatmapUrl(client.Options.Heatmaps.UrlPrefix, client.CurrentScreen).ToString(),
            Grab,
            ForgetHashes,
            (events, sessionId, generation) => client.App.CaptureSnapshot(events, sessionId, generation),
            () => client.Options.SessionReplay.ThrottleDelay,
            () => client.App.MaskingGeneration);
        // Core dropped held frames (stricter masking, or the queue cap evicted the segment's start); start over.
        client.App.FullSnapshotNeeded += _recorder.ResetSegment;
    }

    public bool IsReplayRunning => _recorder.IsRunning;

    /// <summary>The recorder, for tests that drive it frame by frame.</summary>
    internal ReplayRecorder Recorder => _recorder;

    /// <summary>Whether anything needs touches or dialog windows; when nothing does, no window is hooked.</summary>
    bool InputWanted => _client.Options.Autocapture.Enabled || _client.Options.Heatmaps.Enabled || _recorder.IsRunning;

    public void OnResumed(Activity activity)
    {
        _activity = new WeakReference<Activity>(activity);
        _resumed = true;
        _client.EnsureAppHooks();
        HookActivity(activity);
    }

    public void OnPaused() => _resumed = false;

    public void StartReplay()
    {
        _recorder.Start();
        // Replay can start after the activity resumed, with nothing else hooked yet.
        if (CurrentActivity() is { } activity)
        {
            activity.RunOnUiThread(() => Safely("hooking the activity", () => HookActivity(activity)));
        }
    }

    public void StopReplay() => _recorder.Stop();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return; // a second call would reach the disposed copy thread
            }
            _disposed = true;
        }
        _client.App.FullSnapshotNeeded -= _recorder.ResetSegment;
        _recorder.Stop();
        lock (_sync)
        {
            // Give the windows their own callbacks back, so a disposed client no longer sees input.
            foreach (var reference in _hooked)
            {
                if (reference.TryGetTarget(out var window) && window.Callback is TouchCallback { Owner: var owner, Inner: var inner } && owner == this)
                {
                    window.Callback = inner;
                }
            }
            _hooked.Clear();
        }
        // Waits for a frame in progress, which checks _disposed under the same lock before touching anything.
        lock (_bitmaps)
        {
            _copyThread?.QuitSafely();
            try
            {
                _copyThread?.Join(500); // a copy that timed out may still be running on it
            }
            catch (Java.Lang.InterruptedException)
            {
            }
            _copyHandler?.Dispose();
            _copyThread?.Dispose();
            _copyHandler = null;
            _copyThread = null;
            lock (_sync)
            {
                _main.Dispose();
                foreach (var surface in _roots.Values)
                {
                    surface.Dispose();
                }
                _roots.Clear();
            }
        }
    }

    /// <summary>Runs a UI-thread callback, logging instead of throwing: an error there would crash the app.</summary>
    static void Safely(string what, System.Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // The SDK must never crash the host app.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Trace.TraceWarning("PostHog: {0} failed: {1}", what, e);
        }
    }

    Activity? CurrentActivity() => _activity is not null && _activity.TryGetTarget(out var activity) ? activity : null;

    static MauiWindow? FindMauiWindow(Activity activity) =>
        Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault(w => ReferenceEquals(w.Handler?.PlatformView, activity));

    void HookActivity(Activity activity)
    {
        if (InputWanted && activity.Window is { } window)
        {
            Hook(window, null);
        }
    }

    void Hook(Window window, AView? root)
    {
        if (!_disposed && window.Callback is not TouchCallback)
        {
            window.Callback = new TouchCallback(window.Callback, this, root);
            lock (_sync)
            {
                _hooked.RemoveAll(w => !w.TryGetTarget(out _));
                _hooked.Add(new WeakReference<Window>(window));
            }
        }
    }

    // ---------- dialog and popup windows (UI thread) ----------

    /// <summary>
    /// The activity's other root views (dialogs, popup menus, drop-downs), bottom-most first, as the window manager
    /// added them. Dialog windows get the touch callback too.
    /// </summary>
    List<AView> SecondaryRoots(Activity activity)
    {
        var decor = activity.Window?.DecorView;
        var roots = new List<AView>();
        foreach (var root in WindowManagerRoots.Get())
        {
            if (root.Equals(decor) || !root.IsShown || root.Width <= 0 || root.Height <= 0 || OwningActivity(root.Context) != activity)
            {
                continue;
            }
            if (WindowManagerRoots.WindowOf(root) is { } window)
            {
                Hook(window, root);
            }
            roots.Add(root);
        }
        return roots;
    }

    static Activity? OwningActivity(Context? context)
    {
        for (var c = context; c is not null; c = (c as ContextWrapper)?.BaseContext)
        {
            if (c is Activity activity)
            {
                return activity;
            }
            if (c is not ContextWrapper)
            {
                break;
            }
        }
        return null;
    }

    /// <summary>A window lost focus, so a dialog or popup probably opened: hook its window soon, after it's attached.</summary>
    void OnFocusLost() => Safely("hooking dialog windows", () =>
    {
        if (!_disposed && InputWanted && CurrentActivity() is { } activity)
        {
            activity.Window?.DecorView?.PostDelayed(() => Safely("hooking dialog windows", () =>
            {
                // The client may be disposed, or the activity destroyed, within the delay.
                if (!_disposed && !activity.IsDestroyed)
                {
                    SecondaryRoots(activity);
                }
            }), 100);
        }
    });

    static NativeKind KindOf(AView view) => view switch
    {
        EditText edit when IsPassword(edit) => NativeKind.PasswordInput,
        EditText => NativeKind.TextInput,
        TextView => NativeKind.Text, // labels, buttons, checkable and list item text
        Android.Webkit.WebView => NativeKind.WebView,
        ImageView => NativeKind.Image,
        _ => NativeKind.Other,
    };

    /// <summary>A password field, also while its "show password" toggle shows the text (as posthog-android).</summary>
    static bool IsPassword(EditText edit)
    {
        var type = (int)edit.InputType;
        int variation = type & (int)InputTypes.MaskVariation, kind = type & (int)InputTypes.MaskClass;
        return edit.TransformationMethod is PasswordTransformationMethod
               || (kind == (int)InputTypes.ClassText && (variation == (int)InputTypes.TextVariationPassword
                                                         || variation == (int)InputTypes.TextVariationVisiblePassword
                                                         || variation == (int)InputTypes.TextVariationWebPassword))
               || (kind == (int)InputTypes.ClassNumber && variation == (int)InputTypes.NumberVariationPassword);
    }

    /// <summary>Whether the activity window has <see cref="WindowManagerFlags.Secure"/>.</summary>
    static bool IsSecure(Window? window) => IsSecure(window?.Attributes);

    /// <summary>Whether a dialog or popup's root window has <see cref="WindowManagerFlags.Secure"/>.</summary>
    static bool IsSecure(AView root) =>
        IsSecure(root.LayoutParameters as WindowManagerLayoutParams) || IsSecure(WindowManagerRoots.WindowOf(root));

    static bool IsSecure(WindowManagerLayoutParams? attributes) =>
        attributes is not null && (attributes.Flags & WindowManagerFlags.Secure) != 0;

    /// <summary>Adds the bounds (DIPs, relative to the root's window) of masked native views under <paramref name="view"/>.</summary>
    static void CollectNativeMasks(AView view, bool maskAllText, bool maskAllImages, float density, List<Rect> masks)
    {
        if (!view.IsShown)
        {
            return;
        }
        if (MaskRules.IsMasked(KindOf(view), maskAllText, maskAllImages))
        {
            if (Bounds(view, density) is { } rect)
            {
                masks.Add(rect);
            }
            return;
        }
        if (view is ViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child)
                {
                    CollectNativeMasks(child, maskAllText, maskAllImages, density, masks);
                }
            }
        }
    }

    /// <summary>The elements chain for a tap at (x, y) in a root's window (pixels).</summary>
    static NativeTarget? DescribeNative(AView root, float x, float y)
    {
        var path = new List<AView>(); // deepest first
        var location = new int[2];
        root.GetLocationOnScreen(location);
        float screenX = location[0] + x, screenY = location[1] + y;
        for (AView? view = root; view is not null;)
        {
            path.Insert(0, view);
            view = view is ViewGroup group ? ChildAt(group, screenX, screenY, location) : null;
        }
        if (path.Count == 0)
        {
            return null;
        }
        // Start at the nearest interactive view (the list row, not the text inside it), as the user sees it.
        var start = Math.Max(0, path.FindIndex(IsInteractive));
        var chain = path.Skip(start).Select(v =>
        {
            var (nthChild, nthOfType) = Position(v);
            // What was typed into a field never leaves the device, as with MAUI inputs and on Windows.
            return new NativeNode(v.Class.SimpleName, ResourceName(v), v is EditText ? null : (v as TextView)?.Text, nthChild, nthOfType);
        }).ToList();
        // Displayed text (a button's label) stays in autocapture whatever replay masks, as on MAUI pages; inputs keep theirs out.
        var masked = path.Any(v => MaskRules.IsTextMasked(KindOf(v)));
        return new NativeTarget(chain, path.Any(IsInteractive), masked);
    }

    /// <summary>The top-most visible child under a screen point, if any.</summary>
    static AView? ChildAt(ViewGroup group, float screenX, float screenY, int[] location)
    {
        for (var i = group.ChildCount - 1; i >= 0; i--)
        {
            if (group.GetChildAt(i) is { IsShown: true, Width: > 0 } child)
            {
                child.GetLocationOnScreen(location);
                if (screenX >= location[0] && screenX < location[0] + child.Width && screenY >= location[1] && screenY < location[1] + child.Height)
                {
                    return child;
                }
            }
        }
        return null;
    }

    static bool IsInteractive(AView view) => view.Clickable || view is EditText or CompoundButton || view.Parent is AdapterView;

    static string? ResourceName(AView view)
    {
        if (view.Id == AView.NoId || view.Resources is not { } resources)
        {
            return null;
        }
        try
        {
            return resources.GetResourceEntryName(view.Id);
        }
        catch (Android.Content.Res.Resources.NotFoundException)
        {
            return null;
        }
    }

    static (int NthChild, int NthOfType) Position(AView view)
    {
        if (view.Parent is not ViewGroup parent)
        {
            return (1, 1);
        }
        var ofType = 0;
        for (var i = 0; i < parent.ChildCount; i++)
        {
            var sibling = parent.GetChildAt(i);
            if (sibling?.Class.Equals(view.Class) == true)
            {
                ofType++;
            }
            if (view.Equals(sibling))
            {
                return (i + 1, ofType);
            }
        }
        return (1, 1);
    }

    // ---------- touch input (UI thread) ----------

    /// <summary>Runs before the window handles the event, so a tap that closes a dialog or navigates is described as it was.</summary>
    /// <param name="e">The event, in the window's pixels.</param>
    /// <param name="root">The dialog or popup's root view, or null for the activity window.</param>
    /// <param name="taps">The window's tap tracker.</param>
    void OnTouch(MotionEvent e, AView? root, TapTracker taps)
    {
        var activity = CurrentActivity();
        // A callback wrapped over ours by another SDK can't be unwrapped on Dispose, so touches may still arrive.
        if (_disposed || activity?.Window?.DecorView is not { } decor)
        {
            return;
        }
        if (root is null ? IsSecure(activity.Window) : IsSecure(root))
        {
            taps.Cancel(); // no replay touch, autocapture or heatmap point from a secure window
            return;
        }
        var density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
        // Replay has one wireframe, the activity window with dialogs composited on, so touches use its coordinates.
        var (offsetX, offsetY) = root is null ? (0, 0) : Offset(decor, root);
        double x = (offsetX + e.GetX()) / density, y = (offsetY + e.GetY()) / density;
        var surface = _main;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                taps.Press(e.GetPointerId(0), x, y);
                AddTouch(surface, x, y, RRMouseInteraction.TouchStart);
                break;
            case MotionEventActions.Up:
                AddTouch(surface, x, y, RRMouseInteraction.TouchEnd);
                if (taps.Release(e.GetPointerId(0), x, y))
                {
                    OnTap(activity, decor, root, e.GetX(), e.GetY(), density);
                }
                break;
            case MotionEventActions.Cancel:
                taps.Cancel();
                break;
        }
    }

    void OnTap(Activity activity, AView decor, AView? root, float x, float y, float density)
    {
        var options = _client.Options;
        if (!options.Autocapture.Enabled && !options.Heatmaps.Enabled)
        {
            return;
        }
        double width = decor.Width / density, height = decor.Height / density;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (root is null)
        {
            double dipX = x / density, dipY = y / density;
            var hit = FindMauiWindow(activity)?.GetVisualTreeElements(dipX, dipY).OfType<Element>().FirstOrDefault();
            _client.OnClick(hit, dipX, dipY, width, height, timestamp, touch: true);
            return;
        }
        // Heatmap points are relative to the activity window, where the dialog is drawn over.
        var (offsetX, offsetY) = Offset(decor, root);
        _client.OnNativeClick(
            DescribeNative(root, x, y),
            (offsetX + x) / density,
            (offsetY + y) / density,
            width,
            height,
            timestamp,
            touch: true);
    }

    /// <summary>Where a dialog or popup's root sits in the activity window, in pixels.</summary>
    static (int X, int Y) Offset(AView decor, AView root)
    {
        int[] rootOnScreen = new int[2], decorOnScreen = new int[2];
        root.GetLocationOnScreen(rootOnScreen);
        decor.GetLocationOnScreen(decorOnScreen);
        return (rootOnScreen[0] - decorOnScreen[0], rootOnScreen[1] - decorOnScreen[1]);
    }

    void AddTouch(Surface? surface, double x, double y, RRMouseInteraction type)
    {
        if (surface is null || !_client.Options.SessionReplay.CaptureTouches)
        {
            return;
        }
        List<Rect> masks;
        lock (_sync)
        {
            masks = surface.Masks;
        }
        _recorder.AddTouch(surface.Id, x, y, type, masks);
    }

    // ---------- recorder (its own thread) ----------

    /// <summary>A dialog or popup window to composite over the activity window.</summary>
    /// <param name="Surface">Its state; its bitmap holds the window at DIP size.</param>
    /// <param name="Root">Its root view.</param>
    /// <param name="Window">A dialog's window, copied with PixelCopy on the recorder thread; null when already drawn or secure.</param>
    /// <param name="Width">The window's width in pixels.</param>
    /// <param name="Height">The window's height in pixels.</param>
    /// <param name="X">Its left edge relative to the activity window, in DIPs.</param>
    /// <param name="Y">Its top edge relative to the activity window, in DIPs.</param>
    /// <param name="Masks">Its masks, relative to itself, in DIPs.</param>
    /// <param name="Dim">How much the window manager dims what is behind it (0 to 1).</param>
    /// <param name="Secure">Whether it had <see cref="WindowManagerFlags.Secure"/> when the frame was described.</param>
    sealed record Overlay(Surface Surface, AView Root, Window? Window, int Width, int Height, float X, float Y, List<Rect> Masks, float Dim, bool Secure);

    /// <summary>One frame to capture: the activity window plus the dialogs and popups over it, bottom-most first.</summary>
    /// <param name="Window">The activity window, grabbed with PixelCopy.</param>
    /// <param name="Width">The window's width in pixels.</param>
    /// <param name="Height">The window's height in pixels.</param>
    /// <param name="Bounds">The window on screen, in DIPs.</param>
    /// <param name="Masks">The activity window's masks, in DIPs.</param>
    /// <param name="Overlays">The dialogs and popups.</param>
    /// <param name="Secure">Whether the activity window had <see cref="WindowManagerFlags.Secure"/> when the frame was described.</param>
    sealed record FrameInput(Window Window, int Width, int Height, Rect Bounds, List<Rect> Masks, List<Overlay> Overlays, bool Secure);

    internal void ForgetHashes()
    {
        lock (_sync)
        {
            _main.LastHash = null;
        }
    }

    /// <summary>
    /// This frame's shot. Dialogs and popups are composited onto the activity window, as the screen shows them, so
    /// replay keeps one wireframe: separate windows would carry transparent margins that JPEG turns black.
    /// </summary>
    internal IReadOnlyList<WindowShot>? Grab()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || !_resumed || _disposed || CurrentActivity() is not { } activity)
        {
            return null;
        }
        // A Describe that timed out still runs later, but the UI thread runs it before the next frame's Describe,
        // and it holds _bitmaps as Grab(frame) does, so it never draws into bitmaps a frame is reading.
        var frame = OnUiThread(activity, () =>
        {
            lock (_bitmaps)
            {
                return _disposed ? null : Describe(activity);
            }
        });
        if (frame is null)
        {
            return null;
        }
        lock (_bitmaps)
        {
            return !_disposed && Grab(frame) is { } shot ? [shot] : null;
        }
    }

    /// <summary>UI thread: collects masks, draws dialog and popup windows, and describes the frame.</summary>
    FrameInput? Describe(Activity activity)
    {
        if (activity.Window is not { } window || window.DecorView is not { Width: > 0, Height: > 0 } decor)
        {
            return null;
        }
        var density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
        bool maskAllText = _client.MaskAllText, maskAllImages = _client.MaskAllImages;
        var masks = new List<Rect>();
        if (FindMauiWindow(activity) is IVisualTreeElement root)
        {
            MaskRules.Collect(root, _client.Options, maskAllText, maskAllImages, e => Bounds(e, density), masks);
        }
        var bounds = ScreenBounds(decor, density);
        var touchMasks = new List<Rect>(masks); // touches are in activity-window DIPs, over every window
        var overlays = new List<Overlay>();
        var seen = new HashSet<AView>();
        foreach (var secondary in SecondaryRoots(activity))
        {
            seen.Add(secondary);
            Surface? surface;
            lock (_sync)
            {
                if (!_roots.TryGetValue(secondary, out surface))
                {
                    _roots[secondary] = surface = new Surface(MainWindowId);
                }
            }
            var at = ScreenBounds(secondary, density);
            double dx = at.X - bounds.X, dy = at.Y - bounds.Y;
            var rootMasks = new List<Rect>();
            CollectNativeMasks(secondary, maskAllText, maskAllImages, density, rootMasks);
            touchMasks.AddRange(rootMasks.Select(m => new Rect(m.X + dx, m.Y + dy, m.Width, m.Height)));
            var bitmap = surface.EnsureBitmap((int)Math.Round(secondary.Width / density), (int)Math.Round(secondary.Height / density));
            // Dialogs are copied with PixelCopy, which keeps hardware-drawn content such as a WebView. Popups have no
            // window to copy, and a dialog falls back to them once a copy fails: both are drawn in software, where a
            // WebView comes out blank. Video on its own surface is blank either way. A secure window is neither
            // copied nor drawn: Grab paints it black.
            var secure = IsSecure(secondary);
            var copyFrom = secure || surface.CopyFailed ? null : WindowManagerRoots.WindowOf(secondary);
            if (copyFrom is null && !secure)
            {
                bitmap.EraseColor(Color.Transparent);
                using var canvas = new Canvas(bitmap);
                canvas.Scale(1 / density, 1 / density);
                secondary.Draw(canvas);
            }
            var dim = secondary.LayoutParameters is WindowManagerLayoutParams attributes
                && attributes.Flags.HasFlag(WindowManagerFlags.DimBehind) ? attributes.DimAmount : 0f;
            overlays.Add(new Overlay(surface, secondary, copyFrom, secondary.Width, secondary.Height, (float)dx, (float)dy, rootMasks, dim, secure));
        }
        lock (_sync)
        {
            _main.Masks = touchMasks;
            foreach (var gone in _roots.Keys.Where(r => !seen.Contains(r)).ToList())
            {
                _roots[gone].Dispose();
                _roots.Remove(gone);
            }
        }
        return new FrameInput(window, decor.Width, decor.Height, bounds, masks, overlays, IsSecure(window));
    }

    static Rect ScreenBounds(AView view, float density)
    {
        var location = new int[2];
        view.GetLocationOnScreen(location);
        return new Rect(location[0] / density, location[1] / density, view.Width / density, view.Height / density);
    }

    /// <summary>An element's bounds in its window, in DIPs.</summary>
    static Rect? Bounds(VisualElement element, float density) =>
        element.Handler?.PlatformView is AView view ? Bounds(view, density) : null;

    static Rect? Bounds(AView view, float density)
    {
        if (!view.IsShown || view.Width <= 0)
        {
            return null;
        }
        var location = new int[2];
        view.GetLocationInWindow(location);
        return new Rect(location[0] / density, location[1] / density, view.Width / density, view.Height / density);
    }

    WindowShot? Grab(FrameInput frame)
    {
        var surface = _main;
        int width = (int)Math.Round(frame.Bounds.Width), height = (int)Math.Round(frame.Bounds.Height);
        // PixelCopy scales the window straight into a DIP-sized bitmap (reused across frames), so no full-resolution
        // copy is ever made; the masks are painted on it before anything reads the pixels. A secure window is painted
        // black instead of copied, and its flag is checked again once the copies are done: a window secure at either
        // check is recorded black.
        var bitmap = surface.EnsureBitmap(width, height);
        if (frame.Secure)
        {
            bitmap.EraseColor(Color.Black);
        }
        else if (!OperatingSystem.IsAndroidVersionAtLeast(26) || !Copy(frame.Window, frame.Width, frame.Height, surface))
        {
            return null;
        }
        foreach (var overlay in frame.Overlays.Where(o => o.Window is not null))
        {
            var copied = OperatingSystem.IsAndroidVersionAtLeast(26) && Copy(overlay.Window!, overlay.Width, overlay.Height, overlay.Surface);
            if (IsSecure(overlay.Root) && overlay.Surface.Bitmap is { } secureBitmap) // no bitmap: a timed-out copy took it
            {
                secureBitmap.EraseColor(Color.Black); // never the software fallback
            }
            else if (!copied)
            {
                overlay.Surface.CopyFailed = true; // drawn in software from the next frame
                return null;
            }
        }
        if (IsSecure(frame.Window))
        {
            bitmap.EraseColor(Color.Black);
        }

        using (var canvas = new Canvas(bitmap))
        using (var black = new Paint { Color = Color.Black })
        {
            PaintMasks(canvas, frame.Masks, black);
            foreach (var overlay in frame.Overlays)
            {
                if (overlay.Dim > 0)
                {
                    using var dim = new Paint { Color = Color.Black, Alpha = (int)Math.Round(Math.Clamp(overlay.Dim, 0, 1) * 255) };
                    canvas.DrawRect(0, 0, width, height, dim);
                }
                var drawn = overlay.Surface.Bitmap!;
                if (overlay.Secure || IsSecure(overlay.Root))
                {
                    drawn.EraseColor(Color.Black);
                }
                else
                {
                    using var own = new Canvas(drawn);
                    PaintMasks(own, overlay.Masks, black);
                }
                canvas.DrawBitmap(drawn, overlay.X, overlay.Y, null);
            }
        }

        var pixels = surface.Pixels?.Length == width * height ? surface.Pixels : surface.Pixels = new int[width * height];
        bitmap.GetPixels(pixels, 0, width, 0, 0, width, height);
        var hash = PixelBuffer.Hash(MemoryMarshal.AsBytes(pixels.AsSpan()));
        lock (_sync)
        {
            if (hash == surface.LastHash)
            {
                return new WindowShot(surface.Id, frame.Bounds, null);
            }
            surface.LastHash = hash;
        }

        using var jpeg = new MemoryStream();
        bitmap.Compress(Bitmap.CompressFormat.Jpeg!, Math.Clamp(_client.Options.SessionReplay.ScreenshotQuality, 1, 100), jpeg);
        var base64 = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg.GetBuffer(), 0, (int)jpeg.Length);
        return new WindowShot(surface.Id, frame.Bounds, base64);
    }

    static void PaintMasks(Canvas canvas, List<Rect> masks, Paint black)
    {
        foreach (var mask in masks)
        {
            canvas.DrawRect((float)mask.Left, (float)mask.Top, (float)mask.Right, (float)mask.Bottom, black);
        }
    }

    static T? OnUiThread<T>(Activity activity, Func<T?> work)
        where T : class
    {
        var done = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            // Logged here and completed with null (skip the frame): after a timeout nobody would observe an exception.
            T? result = null;
            Safely("describing a replay frame", () => result = work());
            done.SetResult(result);
        });
        return done.Task.Wait(TimeSpan.FromSeconds(2)) ? done.Task.Result : null; // UI thread busy: skip this frame
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    bool Copy(Window window, int width, int height, Surface destination)
    {
        if (_copyHandler is null)
        {
            _copyThread = new HandlerThread("PostHog replay copy", (int)Android.OS.ThreadPriority.Background);
            _copyThread.Start();
            _copyHandler = new Handler(_copyThread.Looper!);
        }
        // Not disposed here: PixelCopy can still call it after the wait below gives up. It disposes itself when called.
#pragma warning disable CA2000
        var listener = new CopyListener();
#pragma warning restore CA2000
        using var source = new Android.Graphics.Rect(0, 0, width, height);
        try
        {
            PixelCopy.Request(window, source, destination.Bitmap!, listener, _copyHandler);
        }
        catch (Java.Lang.RuntimeException) // IllegalArgumentException: the window has no surface (yet)
        {
            listener.Dispose();
            return false;
        }
        if (listener.Done.Task.Wait(TimeSpan.FromSeconds(2)))
        {
            return listener.Done.Task.Result == (int)PixelCopyResult.Success;
        }
        // PixelCopy may still write into the bitmap: the listener owns it now, and the next frame makes a new one.
        listener.Adopt(destination.Detach()!);
        return false;
    }

    /// <summary>A captured window's replay state.</summary>
    sealed class Surface(int id) : IDisposable
    {
        public int Id { get; } = id;
        public long? LastHash { get; set; }
        public List<Rect> Masks { get; set; } = [];
        public Bitmap? Bitmap { get; private set; }
        public int[]? Pixels { get; set; }
        public bool CopyFailed { get; set; }

        /// <summary>A DIP-sized bitmap, reused across frames while the size stays the same.</summary>
        public Bitmap EnsureBitmap(int width, int height)
        {
            if (Bitmap is null || Bitmap.Width != width || Bitmap.Height != height)
            {
                Bitmap?.Dispose();
                Bitmap = Bitmap.CreateBitmap(Math.Max(1, width), Math.Max(1, height), Bitmap.Config.Argb8888!)!;
            }
            return Bitmap;
        }

        /// <summary>Gives up the bitmap without disposing it; the next <see cref="EnsureBitmap"/> makes a new one.</summary>
        public Bitmap? Detach()
        {
            var bitmap = Bitmap;
            Bitmap = null;
            return bitmap;
        }

        public void Dispose() => Bitmap?.Dispose();
    }

    /// <summary>
    /// The window manager's root views (<c>WindowManagerGlobal.mViews</c>) and a decor view's window
    /// (<c>DecorView.mWindow</c>), read by reflection as posthog-android's Curtains does. Both are on Android's
    /// unsupported (but accessible) hidden API list; when either is blocked, dialogs and popups are just not captured.
    /// </summary>
    internal static class WindowManagerRoots
    {
        static readonly Lazy<(Java.Lang.Object Global, Java.Lang.Reflect.Field Views)?> Views = new(() =>
        {
            try
            {
                var type = Java.Lang.Class.ForName("android.view.WindowManagerGlobal");
                var global = type.GetMethod("getInstance")!.Invoke(null)!;
                var views = type.GetDeclaredField("mViews");
                views.Accessible = true;
                return (global, views);
            }
#pragma warning disable CA1031 // Reflection on hidden API: any failure means "not available".
            catch (Exception)
#pragma warning restore CA1031
            {
                return null;
            }
        });

        static Java.Lang.Reflect.Field? _decorWindow;

        public static List<AView> Get()
        {
            var roots = new List<AView>();
            try
            {
                if (Views.Value is not { } views || views.Views.Get(views.Global) is not { } value)
                {
                    return roots;
                }
                using var list = value.JavaCast<Java.Util.ArrayList>()!;
                for (var i = 0; i < list.Size(); i++)
                {
                    if (list.Get(i)?.JavaCast<AView>() is { } view)
                    {
                        roots.Add(view);
                    }
                }
                return roots;
            }
#pragma warning disable CA1031 // Reflection on hidden API: any failure means "not available".
            catch (Exception)
#pragma warning restore CA1031
            {
                return [];
            }
        }

        public static Window? WindowOf(AView root)
        {
            if (root.Class.Name != "com.android.internal.policy.DecorView")
            {
                return null; // a popup's root, which has no window of its own
            }
            try
            {
                if (_decorWindow is null)
                {
                    var field = root.Class.GetDeclaredField("mWindow");
                    field.Accessible = true;
                    _decorWindow = field;
                }
                return _decorWindow.Get(root)?.JavaCast<Window>();
            }
#pragma warning disable CA1031 // Reflection on hidden API: any failure means "not available".
            catch (Exception)
#pragma warning restore CA1031
            {
                return null;
            }
        }
    }

    internal sealed class CopyListener : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        readonly object _gate = new();
        Bitmap? _adopted;
        bool _finished;

        public TaskCompletionSource<int> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Takes a bitmap a timed-out copy may still write into, and disposes it once the copy has ended.</summary>
        public void Adopt(Bitmap bitmap)
        {
            lock (_gate)
            {
                if (!_finished)
                {
                    _adopted = bitmap;
                    return;
                }
            }
            bitmap.Dispose();
        }

        public void OnPixelCopyFinished(int copyResult)
        {
            Bitmap? adopted;
            lock (_gate)
            {
                _finished = true;
                adopted = _adopted;
            }
            adopted?.Dispose();
            Done.TrySetResult(copyResult);
            Dispose(); // PixelCopy calls it once, and Copy only reads Done
        }
    }

    /// <summary>Forwards everything to the window's own callback and watches touches and focus on the way.</summary>
    /// <param name="inner">The window's own callback.</param>
    /// <param name="owner">The platform integration.</param>
    /// <param name="root">The dialog's root view, or null for the activity window.</param>
    internal sealed class TouchCallback(Window.ICallback? inner, PlatformIntegration owner, AView? root) : Java.Lang.Object, Window.ICallback
    {
        readonly TapTracker _taps = new();

        public Window.ICallback? Inner => inner;

        public PlatformIntegration Owner => owner;

        public bool DispatchTouchEvent(MotionEvent? e)
        {
            // Before the window handles it, as posthog-android does: a tap that closes a dialog or navigates is
            // described on the view tree and screen it landed on.
            if (e is not null)
            {
                try
                {
                    owner.OnTouch(e, root, _taps);
                }
#pragma warning disable CA1031 // Analytics must never break input.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
            return inner?.DispatchTouchEvent(e) ?? false;
        }

        public void OnWindowFocusChanged(bool hasFocus)
        {
            inner?.OnWindowFocusChanged(hasFocus);
            if (!hasFocus)
            {
                owner.OnFocusLost();
            }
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

        public ActionMode? OnWindowStartingActionMode(ActionMode.ICallback? callback) => inner?.OnWindowStartingActionMode(callback);

        [System.Runtime.Versioning.SupportedOSPlatform("android23.0")]
        public ActionMode? OnWindowStartingActionMode(ActionMode.ICallback? callback, ActionModeType type) =>
            inner?.OnWindowStartingActionMode(callback, type);

        [System.Runtime.Versioning.SupportedOSPlatform("android24.0")]
        public void OnProvideKeyboardShortcuts(IList<KeyboardShortcutGroup>? data, IMenu? menu, int deviceId) =>
            inner?.OnProvideKeyboardShortcuts(data, menu, deviceId);

        [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
        public void OnPointerCaptureChanged(bool hasCapture) => inner?.OnPointerCaptureChanged(hasCapture);
    }
}
