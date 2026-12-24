using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PostHog.Maui.Platforms.Windows;
using PostHog.Replay;
using WinPoint = Windows.Foundation.Point;
using WinRect = Windows.Foundation.Rect;
using AutomationProperties = Microsoft.UI.Xaml.Automation.AutomationProperties;
using MenuFlyoutItem = Microsoft.UI.Xaml.Controls.MenuFlyoutItem;
using Slider = Microsoft.UI.Xaml.Controls.Slider;
using Visibility = Microsoft.UI.Xaml.Visibility;
using XamlWindow = Microsoft.UI.Xaml.Window;

namespace PostHog.Maui.Internal;

/// <summary>
/// Windows (WinUI 3): pointer hooks for autocapture, heatmaps and replay touches, and the screenshot recorder.
/// Dialogs and flyouts live outside the window's content: in-window ones (<c>ContentDialog</c>) in the popup layer,
/// windowed ones (menus, combo box drop-downs) in popup windows owned by the app window. Both are hooked for clicks
/// and masked with the native rules, and the popup windows are captured next to their owner.
/// The recorder runs on its own lowest-priority thread. Per frame it asks each window's UI thread (at low dispatcher
/// priority) only for window handles, scales and mask rectangles; grabbing, masking, hashing and JPEG encoding happen
/// on the recorder thread. Pointer hooks go in only when autocapture or heatmaps are on, or once replay records.
/// Callbacks on the UI thread log and swallow their errors (a throwing resolver must not take the app down).
/// </summary>
internal sealed class PlatformIntegration
{
    readonly PostHogMauiClient _client;
    readonly object _sync = new();
    readonly Dictionary<XamlWindow, Tracked> _windows = [];
    readonly Dictionary<IntPtr, Surface> _popupSurfaces = [];
    readonly ReplayRecorder _recorder;
    int _nextSurfaceId = 1;
    int _visibleWindows;
    volatile bool _disposed;

    public PlatformIntegration(PostHogMauiClient client)
    {
        _client = client;
        _recorder = new ReplayRecorder(
            () => client.ShouldRecord ? client.SessionId : null,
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

    public void AttachWindow(XamlWindow window)
    {
        if (_disposed)
        {
            return;
        }
        Tracked tracked;
        lock (_sync)
        {
            if (_windows.ContainsKey(window))
            {
                return;
            }
            _windows[window] = tracked = new Tracked(new Surface(_nextSurfaceId++), window);
            _visibleWindows++;
        }
        window.Activated += OnActivated;
        if (WantsPointerInput && window.Content is UIElement content)
        {
            tracked.Attach(content, this); // attached after the window was shown
        }
    }

    /// <summary>Clicks feed autocapture and heatmaps. Replay hooks a window itself when it first describes it.</summary>
    bool WantsPointerInput => _client.Options.Autocapture.Enabled || _client.Options.Heatmaps.Enabled;

    public void DetachWindow(XamlWindow window)
    {
        Tracked? tracked;
        int remaining;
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
            remaining = _windows.Count;
        }
        window.Activated -= OnActivated;
        Safely("unhooking a window", tracked.Detach);
        if (remaining == 0)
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

    public void StartReplay() => _recorder.Start();

    public void StopReplay() => _recorder.Stop();

    /// <summary>Callable from any thread: each window is unhooked on its own UI thread.</summary>
    public void Dispose()
    {
        // First: a Describe queued at low priority can run after Unhook and must not hook the window again.
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _client.App.FullSnapshotNeeded -= _recorder.ResetSegment;
        _recorder.Stop();
        Tracked[] windows;
        lock (_sync)
        {
            windows = [.. _windows.Values];
            _windows.Clear();
        }
        foreach (var tracked in windows)
        {
            try
            {
                if (tracked.Queue.HasThreadAccess)
                {
                    Unhook(tracked);
                }
                else
                {
                    tracked.Queue.TryEnqueue(() => Unhook(tracked));
                }
            }
#pragma warning disable CA1031 // The window's thread is already shutting down: nothing left to unhook.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        void Unhook(Tracked tracked) => Safely("unhooking a window", () =>
        {
            tracked.Window.Activated -= OnActivated;
            tracked.Detach();
        });
    }

    void OnActivated(object sender, WindowActivatedEventArgs args) => Safely("window activation", () =>
    {
        if (_disposed)
        {
            return;
        }
        _client.EnsureAppHooks();
        Tracked? tracked;
        lock (_sync)
        {
            _windows.TryGetValue((XamlWindow)sender, out tracked);
        }
        if (tracked is not null && tracked.Content is null && WantsPointerInput && tracked.Window.Content is UIElement content)
        {
            tracked.Attach(content, this);
        }
    });

    /// <summary>Runs a UI-thread callback, logging instead of throwing: an error there would crash the app.</summary>
    static void Safely(string what, Action action)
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

    // ---------- pointer input (UI thread) ----------

    void OnPointerPressed(Tracked tracked, PointerRoutedEventArgs e)
    {
        if (tracked.Content is not { } content)
        {
            return;
        }
        var point = e.GetCurrentPoint(content).Position;
        tracked.Taps.Press(e.Pointer.PointerId, point.X, point.Y);
        AddTouch(tracked, point, RRMouseInteraction.TouchStart);
    }

    /// <param name="tracked">The app window.</param>
    /// <param name="e">The event.</param>
    /// <param name="popupRoot">The popup's content when the release happened in a dialog or flyout, else null.</param>
    void OnPointerReleased(Tracked tracked, PointerRoutedEventArgs e, UIElement? popupRoot)
    {
        if (tracked.Content is not { } content)
        {
            return; // detached meanwhile
        }
        // Popup content shares the window's XAML root, so points are relative to the window's content either way.
        var point = e.GetCurrentPoint(content).Position;
        AddTouch(tracked, point, RRMouseInteraction.TouchEnd);
        var options = _client.Options;
        if (!tracked.Taps.Release(e.Pointer.PointerId, point.X, point.Y) || (!options.Autocapture.Enabled && !options.Heatmaps.Enabled))
        {
            return; // a drag, not a click
        }

        var size = content.ActualSize;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var touch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        if (popupRoot is not null)
        {
            var target = e.OriginalSource is DependencyObject source ? DescribeNative(source, popupRoot) : null;
            _client.OnNativeClick(target, point.X, point.Y, size.X, size.Y, timestamp, touch);
            return;
        }
        var hit = FindMauiWindow(tracked.Window)?.GetVisualTreeElements(point.X, point.Y).OfType<Element>().FirstOrDefault();
        _client.OnClick(hit, point.X, point.Y, size.X, size.Y, timestamp, touch);
    }

    void OnPointerMoved(Tracked tracked, PointerRoutedEventArgs e)
    {
        if (!_client.Options.Heatmaps.Enabled || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || tracked.Content is not { } content)
        {
            return;
        }
        tracked.LastMove = e.GetCurrentPoint(content).Position;
        tracked.RestTimer ??= CreateRestTimer(tracked);
        tracked.RestTimer.Stop();
        tracked.RestTimer.Start();
    }

    DispatcherQueueTimer CreateRestTimer(Tracked tracked)
    {
        var timer = tracked.Window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Safely("mouse rest", () =>
        {
            var size = tracked.Content?.ActualSize ?? default;
            _client.OnMouseRest(tracked.LastMove.X, tracked.LastMove.Y, size.X, size.Y);
        });
        return timer;
    }

    void AddTouch(Tracked tracked, WinPoint point, RRMouseInteraction type)
    {
        if (!_client.Options.SessionReplay.CaptureTouches)
        {
            return;
        }
        List<Rect> masks;
        lock (_sync)
        {
            masks = tracked.Masks;
        }
        _recorder.AddTouch(tracked.Main.Id, point.X, point.Y, type, masks);
    }

    /// <summary>
    /// Hooks the pointer events of popups that opened since the last call and unhooks closed ones. WinUI has no
    /// popup-opened event for a whole XAML root, so a timer and every replay frame call this.
    /// </summary>
    IReadOnlyList<Popup> SyncPopups(Tracked tracked)
    {
        if (tracked.Content?.XamlRoot is not { } root)
        {
            return [];
        }
        var open = VisualTreeHelper.GetOpenPopupsForXamlRoot(root);
        var children = open.Select(p => p.Child).OfType<UIElement>().ToHashSet();
        foreach (var closed in tracked.PopupHooks.Keys.Where(c => !children.Contains(c)).ToList())
        {
            tracked.PopupHooks[closed].Unhook(closed);
            tracked.PopupHooks.Remove(closed);
        }
        foreach (var child in children.Where(c => !tracked.PopupHooks.ContainsKey(c)))
        {
            var hooks = new PointerHooks((_, e) => OnPointerPressed(tracked, e), (_, e) => OnPointerReleased(tracked, e, child), null);
            hooks.Hook(child);
            tracked.PopupHooks[child] = hooks;
        }
        return open;
    }

    /// <summary>The elements chain for a click on a native element inside a popup.</summary>
    internal static NativeTarget DescribeNative(DependencyObject source, UIElement popupRoot)
    {
        var path = new List<FrameworkElement>();
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement element)
            {
                path.Add(element);
            }
            if (ReferenceEquals(node, popupRoot))
            {
                break;
            }
        }
        // Start at the nearest interactive element (the button, not the text block inside it), as the user sees it.
        var start = Math.Max(0, path.FindIndex(IsInteractive));
        var chain = path.Skip(start).Select(e =>
        {
            var (nthChild, nthOfType) = Position(e);
            var id = AutomationProperties.GetAutomationId(e) is { Length: > 0 } automationId ? automationId : e.Name;
            return new NativeNode(e.GetType().Name, id is { Length: > 0 } ? id : null, NativeText(e), nthChild, nthOfType);
        }).ToList();
        // Displayed text is masked in replay pixels but still names the button for autocapture, as on MAUI elements;
        // inputs and passwords keep their text on the device.
        var masked = path.Select(KindOf).Any(MaskRules.IsTextMasked);
        return new NativeTarget(chain, path.Any(IsInteractive), masked);
    }

    static bool IsInteractive(FrameworkElement element) =>
        element is ButtonBase or SelectorItem or MenuFlyoutItemBase or ToggleSwitch or TextBox or PasswordBox or Slider;

    static string? NativeText(FrameworkElement element) => element switch
    {
        TextBlock text => text.Text,
        MenuFlyoutItem item => item.Text,
        ContentControl { Content: string content } => content,
        ContentControl control => FirstText(control),
        _ => null,
    };

    static string? FirstText(DependencyObject node)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            var text = child is TextBlock { Text.Length: > 0 } block ? block.Text : FirstText(child);
            if (text is not null)
            {
                return text;
            }
        }
        return null;
    }

    static (int NthChild, int NthOfType) Position(DependencyObject element)
    {
        if (VisualTreeHelper.GetParent(element) is not { } parent)
        {
            return (1, 1);
        }
        var ofType = 0;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var sibling = VisualTreeHelper.GetChild(parent, i);
            if (sibling.GetType() == element.GetType())
            {
                ofType++;
            }
            if (ReferenceEquals(sibling, element))
            {
                return (i + 1, ofType);
            }
        }
        return (1, 1);
    }

    /// <summary>Buttons, list items and menu items show their text in a <c>TextBlock</c>, so they are covered too.</summary>
    static NativeKind KindOf(FrameworkElement element) => element switch
    {
        PasswordBox => NativeKind.PasswordInput,
        TextBox or RichEditBox or AutoSuggestBox => NativeKind.TextInput,
        TextBlock or RichTextBlock => NativeKind.Text,
        WebView2 => NativeKind.WebView,
        Microsoft.UI.Xaml.Controls.Image => NativeKind.Image,
        _ => NativeKind.Other,
    };

    /// <summary>Adds the bounds of masked native elements under <paramref name="node"/> (a popup's content).</summary>
    static void CollectNativeMasks(DependencyObject node, bool maskAllText, bool maskAllImages, List<Rect> masks)
    {
        if (node is UIElement { Visibility: Visibility.Collapsed })
        {
            return;
        }
        if (node is FrameworkElement element && MaskRules.IsMasked(KindOf(element), maskAllText, maskAllImages))
        {
            if (Bounds(element) is { } rect)
            {
                masks.Add(rect);
            }
            return;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            CollectNativeMasks(VisualTreeHelper.GetChild(node, i), maskAllText, maskAllImages, masks);
        }
    }

    static Microsoft.Maui.Controls.Window? FindMauiWindow(XamlWindow window) =>
        Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault(w => ReferenceEquals(w.Handler?.PlatformView, window));

    // ---------- recorder (its own thread) ----------

    /// <summary>One window to capture: an app window or a popup window it owns.</summary>
    /// <param name="Surface">The window's replay state.</param>
    /// <param name="Hwnd">The window handle.</param>
    /// <param name="Scale">Physical pixels per DIP.</param>
    /// <param name="Masks">Every mask of the owning app window, in physical screen pixels.</param>
    /// <param name="Popup">Whether it is a popup window, cropped to its content.</param>
    sealed record FrameInput(Surface Surface, IntPtr Hwnd, double Scale, List<Rect> Masks, bool Popup = false);

    /// <summary>This frame's shots: app windows first, then popup windows, so popups are drawn on top.</summary>
    internal IReadOnlyList<WindowShot>? Grab()
    {
        if (GatherOnUiThread() is not { } described)
        {
            return null;
        }
        var frames = described.Where(d => d.Count > 0).Select(d => d[0]).Concat(described.SelectMany(d => d.Skip(1))).ToList();
        lock (_sync)
        {
            foreach (var gone in _popupSurfaces.Keys.Where(h => frames.All(f => f.Hwnd != h)).ToList())
            {
                _popupSurfaces.Remove(gone);
            }
        }
        return frames.Select(Grab).OfType<WindowShot>().ToList();
    }

    internal void ForgetHashes()
    {
        lock (_sync)
        {
            foreach (var tracked in _windows.Values)
            {
                tracked.Main.LastHash = null;
            }
            _popupSurfaces.Clear();
        }
    }

    List<List<FrameInput>>? GatherOnUiThread()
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

        // Each window on its own UI thread, so one that is closing (or busy) doesn't take the others with it.
        var described = windows.Select(w => OnUiThread(w.Queue, () => Describe(w))).ToArray();
        try
        {
            Task.WaitAll(described, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // a window that failed is left out of this frame
        }
        var frames = described.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).OfType<List<FrameInput>>().ToList();
        return frames.Count > 0 ? frames : null; // UI threads busy: skip this frame
    }

    static Task<T?> OnUiThread<T>(DispatcherQueue queue, Func<T> work)
        where T : class
    {
        var done = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            // Logged here and completed with null (window left out): after a timeout nobody would observe an exception.
            T? result = null;
            Safely("describing a replay frame", () => result = work());
            done.SetResult(result);
        });
        if (!queued)
        {
            done.SetCanceled();
        }
        return done.Task;
    }

    /// <summary>The app window first, then the popup windows it owns, top-most first.</summary>
    List<FrameInput> Describe(Tracked tracked)
    {
        if (_disposed)
        {
            return [];
        }
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(tracked.Window);
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return [];
        }
        if (tracked.Content is null && tracked.Window.Content is UIElement content)
        {
            tracked.Attach(content, this); // replay needs the popup hooks for masks, and records touches
        }
        var scale = tracked.Window.Content?.XamlRoot?.RasterizationScale ?? NativeMethods.Scale(NativeMethods.GetDpiForWindow(hwnd));
        bool maskAllText = _client.MaskAllText, maskAllImages = _client.MaskAllImages;
        var masks = new List<Rect>();
        if (FindMauiWindow(tracked.Window) is IVisualTreeElement root)
        {
            MaskRules.Collect(root, _client.Options, maskAllText, maskAllImages, Bounds, masks);
        }
        foreach (var popup in SyncPopups(tracked))
        {
            if (popup.Child is { } child)
            {
                CollectNativeMasks(child, maskAllText, maskAllImages, masks);
            }
        }
        lock (_sync)
        {
            tracked.Masks = masks;
        }

        var origin = default(NativeMethods.NativePoint);
        if (!NativeMethods.ClientToScreen(hwnd, ref origin))
        {
            return []; // masks can't be placed
        }
        var screenMasks = masks.Select(m => new Rect(origin.X + (m.X * scale), origin.Y + (m.Y * scale), m.Width * scale, m.Height * scale)).ToList();
        var frames = new List<FrameInput> { new(tracked.Main, hwnd, scale, screenMasks) };
        // Bottom-most first, so later (higher) popups are drawn over earlier ones.
        foreach (var popup in Enumerable.Reverse(NativeMethods.OwnedPopups(hwnd)))
        {
            Surface? surface;
            lock (_sync)
            {
                if (!_popupSurfaces.TryGetValue(popup, out surface))
                {
                    _popupSurfaces[popup] = surface = new Surface(_nextSurfaceId++);
                }
            }
            frames.Add(new FrameInput(surface, popup, NativeMethods.Scale(NativeMethods.GetDpiForWindow(popup)), screenMasks, Popup: true));
        }
        return frames;
    }

    /// <summary>An element's bounds relative to its window's client area, in DIPs.</summary>
    static Rect? Bounds(VisualElement element) =>
        element.Handler?.PlatformView is FrameworkElement view ? Bounds(view) : null;

    static Rect? Bounds(FrameworkElement view)
    {
        if (view.XamlRoot is null || view.ActualWidth <= 0)
        {
            return null;
        }
        var bounds = view.TransformToVisual(null).TransformBounds(new WinRect(0, 0, view.ActualWidth, view.ActualHeight));
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    WindowShot? Grab(FrameInput frame)
    {
        var surface = frame.Surface;
        if (WindowCapture.Capture(frame.Hwnd, surface.Buffer) is not { } capture)
        {
            return null;
        }
        var (pixels, client) = capture;
        surface.Buffer = pixels;
        int width = client.Right - client.Left, height = client.Bottom - client.Top;
        if (frame.Popup)
        {
            // The window is larger than the drop-down or menu in it (room for its shadow); the rest comes back black.
            if (PixelBuffer.ContentBounds(pixels, width, height) is not { } content)
            {
                return null; // nothing drawn yet
            }
            if (content.Width != width || content.Height != height)
            {
                pixels = PixelBuffer.Crop(pixels, width, content.X, content.Y, content.Width, content.Height);
                client = new NativeMethods.NativeRect { Left = client.Left + content.X, Top = client.Top + content.Y, Right = client.Left + content.X + content.Width, Bottom = client.Top + content.Y + content.Height };
                (width, height) = (content.Width, content.Height);
            }
        }
        var scale = frame.Scale;
        PixelBuffer.PaintMasks(pixels, width, height, client.Left, client.Top, frame.Masks);

        var bounds = new Rect(client.Left / scale, client.Top / scale, width / scale, height / scale);
        var hash = PixelBuffer.Hash(pixels);
        if (hash == surface.LastHash)
        {
            return new WindowShot(surface.Id, bounds, null);
        }
        surface.LastHash = hash;

        var base64 = WindowCapture.EncodeJpeg(
            pixels,
            width,
            height,
            (int)Math.Round(width / scale),
            (int)Math.Round(height / scale),
            _client.Options.SessionReplay.ScreenshotQuality);
        return new WindowShot(surface.Id, bounds, base64);
    }

    /// <summary>A captured window's replay state, touched only by the recorder thread.</summary>
    sealed class Surface(int id)
    {
        public int Id { get; } = id;
        public long? LastHash { get; set; }
        public byte[]? Buffer { get; set; }
    }

    /// <summary>Pointer handlers that log instead of throwing on the UI thread.</summary>
    sealed class PointerHooks(PointerEventHandler pressed, PointerEventHandler released, PointerEventHandler? moved)
    {
        readonly PointerEventHandler _pressed = Safe(pressed);
        readonly PointerEventHandler _released = Safe(released);
        readonly PointerEventHandler? _moved = moved is null ? null : Safe(moved);

        public void Hook(UIElement element)
        {
            // handledEventsToo: buttons mark pointer events handled, and we still want to see them.
            element.AddHandler(UIElement.PointerPressedEvent, _pressed, true);
            element.AddHandler(UIElement.PointerReleasedEvent, _released, true);
            if (_moved is not null)
            {
                element.AddHandler(UIElement.PointerMovedEvent, _moved, true);
            }
        }

        public void Unhook(UIElement element)
        {
            element.RemoveHandler(UIElement.PointerPressedEvent, _pressed);
            element.RemoveHandler(UIElement.PointerReleasedEvent, _released);
            if (_moved is not null)
            {
                element.RemoveHandler(UIElement.PointerMovedEvent, _moved);
            }
        }

        static PointerEventHandler Safe(PointerEventHandler handler) => (sender, e) => Safely("pointer input", () => handler(sender, e));
    }

    sealed class Tracked(Surface main, XamlWindow window)
    {
        PointerHooks? _hooks;
        DispatcherQueueTimer? _popupTimer;

        public Surface Main { get; } = main;
        public XamlWindow Window { get; } = window;
        public DispatcherQueue Queue { get; } = window.DispatcherQueue;
        public UIElement? Content { get; private set; }
        public bool Visible { get; set; } = true;
        public List<Rect> Masks { get; set; } = [];
        public TapTracker Taps { get; } = new();
        public Dictionary<UIElement, PointerHooks> PopupHooks { get; } = [];
        public WinPoint LastMove { get; set; }
        public DispatcherQueueTimer? RestTimer { get; set; }

        public void Attach(UIElement content, PlatformIntegration owner)
        {
            Content = content;
            _hooks = new PointerHooks(
                (_, e) => owner.OnPointerPressed(this, e),
                (_, e) => owner.OnPointerReleased(this, e, null),
                (_, e) => owner.OnPointerMoved(this, e));
            _hooks.Hook(content);
            // shortcut: polls for newly opened dialogs and flyouts 4 times a second; switch to an event if WinUI adds one.
            _popupTimer = Window.DispatcherQueue.CreateTimer();
            _popupTimer.Interval = TimeSpan.FromMilliseconds(250);
            _popupTimer.Tick += (_, _) => Safely("popup sync", () => owner.SyncPopups(this));
            _popupTimer.Start();
        }

        public void Detach()
        {
            if (Content is null)
            {
                return;
            }
            _hooks?.Unhook(Content);
            foreach (var (child, hooks) in PopupHooks)
            {
                hooks.Unhook(child);
            }
            PopupHooks.Clear();
            _popupTimer?.Stop();
            RestTimer?.Stop();
            Content = null;
        }
    }
}
