using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using PostHog.Maui.Internal;
using AView = Android.Views.View;
using Rect = Microsoft.Maui.Graphics.Rect;

namespace DeviceTests.Maui;

/// <summary>
/// Android test helpers. Touches are dispatched to a window's root view, which hands them to the window callback
/// first, the same path real input takes into the SDK's hook.
/// </summary>
internal static class Native
{
    static Android.App.Activity Activity => Microsoft.Maui.ApplicationModel.Platform.CurrentActivity!;

    static float Density => Activity.Resources!.DisplayMetrics!.Density;

    public static (byte R, byte G, byte B) DecodePixel(byte[] jpeg, int x, int y)
    {
        using var bitmap = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length)!;
        var color = new Android.Graphics.Color(bitmap.GetPixel(x, y));
        return (color.R, color.G, color.B);
    }

    /// <summary>An element's bounds in the activity window, in DIPs.</summary>
    public static Task<Rect> BoundsInWindowAsync(VisualElement element) =>
        Harness.OnUi(() => Bounds((AView)element.Handler!.PlatformView!));

    /// <summary>A tap at a point of the activity window (DIPs).</summary>
    public static Task TapAsync(double x, double y) =>
        DispatchTapAsync(Activity.Window!.DecorView, (float)(x * Density), (float)(y * Density));

    /// <summary>The prompt dialog's text field: in the dialog's own window, so its bounds are relative to that window.</summary>
    /// <summary>The dialog's text field in the main shot, in DIPs: dialogs are composited onto the activity frame.</summary>
    public static Task<Rect> DialogInputAsync() =>
        Harness.OnUi(() => BoundsInActivity(Find<EditText>(DialogRoot(), _ => true) ?? throw new InvalidOperationException("no dialog text field")));

    /// <summary>
    /// Opens a native dialog holding a red <c>TextureView</c>, and returns it in the main shot, in DIPs. A TextureView
    /// draws nothing on a software canvas, so it shows whether the dialog was captured from its hardware surface.
    /// </summary>
    public static async Task<Rect?> ShowHardwareContentDialogAsync()
    {
        var texture = await Harness.OnUi(() =>
        {
            var view = new TextureView(Activity);
            var frame = new FrameLayout(Activity);
            frame.AddView(view, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(200 * Density)));
            new Android.App.AlertDialog.Builder(Activity).SetView(frame)!.Show();
            return view;
        });
        for (var wait = 0; wait < 50 && !await Harness.OnUi(() => texture.IsAvailable); wait++)
        {
            await Task.Delay(100);
        }
        await Harness.OnUi(() =>
        {
            var canvas = texture.LockCanvas() ?? throw new InvalidOperationException("the TextureView has no surface");
            canvas.DrawColor(Android.Graphics.Color.Red);
            texture.UnlockCanvasAndPost(canvas);
        });
        await Task.Delay(500);
        return await Harness.OnUi(() => BoundsInActivity(texture));
    }

    /// <summary>Opens a native dialog holding <paramref name="content"/>, with <c>FLAG_SECURE</c> when <paramref name="secure"/>.</summary>
    public static async Task<T> ShowDialogAsync<T>(Func<Android.Content.Context, T> content, bool secure = false)
        where T : AView
    {
        var view = await Harness.OnUi(() =>
        {
            var view = content(Activity);
            var dialog = new Android.App.AlertDialog.Builder(Activity).SetView(view)!.Create()!;
            if (secure)
            {
                dialog.Window!.AddFlags(WindowManagerFlags.Secure);
            }
            dialog.Show();
            return view;
        });
        await Task.Delay(1500);
        return view;
    }

    /// <summary>A plain red view <paramref name="heightDips"/> tall, to tell captured pixels from black ones.</summary>
    public static AView RedBlock(Android.Content.Context context, int heightDips)
    {
        var frame = new FrameLayout(context);
        var red = new AView(context);
        red.SetBackgroundColor(Android.Graphics.Color.Red);
        frame.AddView(red, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(heightDips * Density)));
        return frame;
    }

    public static Task SetActivitySecureAsync(bool secure) => Harness.OnUi(() =>
    {
        if (secure)
        {
            Activity.Window!.AddFlags(WindowManagerFlags.Secure);
        }
        else
        {
            Activity.Window!.ClearFlags(WindowManagerFlags.Secure);
        }
    });

    /// <summary>A native view's bounds in the main shot, in DIPs.</summary>
    public static Task<Rect> BoundsInActivityAsync(AView view) => Harness.OnUi(() => BoundsInActivity(view));

    /// <summary>A tap on the center of a view in the top dialog, through the dialog window's callback.</summary>
    public static async Task TapInDialogAsync(AView view)
    {
        var (root, x, y) = await Harness.OnUi(() =>
        {
            var location = new int[2];
            view.GetLocationInWindow(location);
            return (DialogRoot(), location[0] + (view.Width / 2f), location[1] + (view.Height / 2f));
        });
        await DispatchTapAsync(root, x, y);
    }

    /// <summary>A tap at a point of the activity window (DIPs), straight into a window callback.</summary>
    public static async Task TapThroughAsync(Android.Views.Window.ICallback callback, double x, double y)
    {
        float px = (float)(x * Density), py = (float)(y * Density);
        var down = SystemClock.UptimeMillis();
        await Harness.OnUi(() => callback.DispatchTouchEvent(MotionEvent.Obtain(down, down, MotionEventActions.Down, px, py, 0)));
        await Task.Delay(80);
        await Harness.OnUi(() => callback.DispatchTouchEvent(MotionEvent.Obtain(down, SystemClock.UptimeMillis(), MotionEventActions.Up, px, py, 0)));
    }

    /// <summary>The picker dialog in the main shot, in DIPs.</summary>
    public static Task<Rect?> CompositedDropDownAsync() => Harness.OnUi<Rect?>(() => BoundsInActivity(DialogRoot()));

    public static async Task TapDialogButtonAsync(string text)
    {
        var (root, x, y) = await Harness.OnUi(() =>
        {
            var root = DialogRoot();
            var button = Find<TextView>(root, b => b is Android.Widget.Button && string.Equals(b.Text, text, StringComparison.OrdinalIgnoreCase))
                         ?? throw new InvalidOperationException($"no {text} button");
            var location = new int[2];
            button.GetLocationInWindow(location);
            return (root, location[0] + (button.Width / 2f), location[1] + (button.Height / 2f));
        });
        await DispatchTapAsync(root, x, y);
    }

    /// <summary>Cancels dialogs until none is left.</summary>
    public static async Task DismissDialogAsync()
    {
        for (var attempt = 0; attempt < 3 && await Harness.OnUi(() => OpenDialog() is not null); attempt++)
        {
            // Cancel is what Back does. A Back key can't be used: with predictive back (target SDK 36) one dispatched to
            // the view tree no longer reaches the dialog, and injecting one needs INJECT_EVENTS.
            await Harness.OnUi(() =>
            {
                var callback = PlatformIntegration.WindowManagerRoots.WindowOf(DialogRoot())?.Callback;
                (Unwrap(callback) ?? throw new InvalidOperationException("the dialog window has no callback")).JavaCast<Android.App.Dialog>().Cancel();
            });
            await Task.Delay(800);
        }
        if (await Harness.OnUi(() => OpenDialog() is not null))
        {
            var roots = await Harness.OnUi(() => string.Join("; ", PlatformIntegration.WindowManagerRoots.Get().Select(r =>
                $"{r.Class.SimpleName} shown={r.IsShown} attached={r.IsAttachedToWindow} {r.Width}x{r.Height} window={PlatformIntegration.WindowManagerRoots.WindowOf(r)?.Callback?.GetType().Name ?? "-"} title={(r.LayoutParameters as WindowManagerLayoutParams)?.Title}")));
            throw new InvalidOperationException("the dialog did not close: " + roots);
        }
    }

    /// <summary>A dialog window's callback is the dialog, under the SDK's and AppCompat's wrappers.</summary>
    static Android.Views.Window.ICallback? Unwrap(Android.Views.Window.ICallback? callback)
    {
        var appCompat = Java.Lang.Class.FromType(typeof(AndroidX.AppCompat.View.WindowCallbackWrapper));
        while (true)
        {
            if (callback is PlatformIntegration.TouchCallback ours)
            {
                callback = ours.Inner;
            }
            else if (callback is Java.Lang.Object java && appCompat.IsInstance(java))
            {
                callback = java.JavaCast<AndroidX.AppCompat.View.WindowCallbackWrapper>().Wrapped;
            }
            else
            {
                return callback;
            }
        }
    }

    /// <summary>A MAUI picker opens a dialog when tapped.</summary>
    public static async Task OpenDropDownAsync(Picker picker)
    {
        var bounds = await BoundsInWindowAsync(picker);
        await TapAsync(bounds.Center.X, bounds.Center.Y);
        await Task.Delay(1000);
    }

    public static Task CloseDropDownAsync(Picker picker) => DismissDialogAsync();

    static AView DialogRoot() => OpenDialog() ?? throw new InvalidOperationException("no dialog window");

    /// <summary>The top dialog window: only dialogs have a <c>Window</c>; a focused text field adds popups of its own (handles).</summary>
    static AView? OpenDialog() =>
        PlatformIntegration.WindowManagerRoots.Get().LastOrDefault(r =>
            !r.Equals(Activity.Window!.DecorView) && r.IsShown && PlatformIntegration.WindowManagerRoots.WindowOf(r) is not null);

    static async Task DispatchTapAsync(AView root, float x, float y)
    {
        var down = SystemClock.UptimeMillis();
        await Harness.OnUi(() => root.DispatchTouchEvent(MotionEvent.Obtain(down, down, MotionEventActions.Down, x, y, 0)));
        await Task.Delay(80);
        await Harness.OnUi(() => root.DispatchTouchEvent(MotionEvent.Obtain(down, SystemClock.UptimeMillis(), MotionEventActions.Up, x, y, 0)));
        await Task.Delay(500);
    }

    static T? Find<T>(AView view, Func<T, bool> match)
        where T : AView
    {
        if (view is T typed && match(typed))
        {
            return typed;
        }
        if (view is ViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child && Find(child, match) is { } found)
                {
                    return found;
                }
            }
        }
        return null;
    }

    static Rect BoundsInActivity(AView view)
    {
        int[] at = new int[2], decor = new int[2];
        view.GetLocationOnScreen(at);
        Activity.Window!.DecorView.GetLocationOnScreen(decor);
        return new Rect((at[0] - decor[0]) / Density, (at[1] - decor[1]) / Density, view.Width / Density, view.Height / Density);
    }

    static Rect Bounds(AView view)
    {
        var location = new int[2];
        view.GetLocationInWindow(location);
        return new Rect(location[0] / Density, location[1] / Density, view.Width / Density, view.Height / Density);
    }
}
