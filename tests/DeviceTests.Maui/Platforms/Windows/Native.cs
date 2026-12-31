using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRect = Windows.Foundation.Rect;
using XamlButton = Microsoft.UI.Xaml.Controls.Button;
using XamlWindow = Microsoft.UI.Xaml.Window;

namespace DeviceTests.Maui;

/// <summary>Windows test helpers: real mouse input, popup lookups and JPEG decoding.</summary>
internal static partial class Native
{
    static XamlWindow XWindow => (XamlWindow)Harness.Window.Handler!.PlatformView!;

    public static (byte R, byte G, byte B) DecodePixel(byte[] jpeg, int x, int y)
    {
        using var stream = new InMemoryRandomAccessStream();
        stream.WriteAsync(jpeg.AsBuffer()).AsTask().GetAwaiter().GetResult();
        stream.Seek(0);
        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
        var data = decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
        var pixels = data.DetachPixelData();
        var i = ((y * (int)decoder.PixelWidth) + x) * 4;
        return (pixels[i + 2], pixels[i + 1], pixels[i]);
    }

    /// <summary>An element's bounds in the window's client area, in DIPs.</summary>
    public static Task<Rect> BoundsInWindowAsync(VisualElement element) =>
        Harness.OnUi(() => Bounds((FrameworkElement)element.Handler!.PlatformView!));

    /// <summary>A real left click at a point of the window's client area (DIPs).</summary>
    public static async Task TapAsync(double x, double y)
    {
        var (screenX, screenY, hwnd) = await Harness.OnUi(() =>
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(XWindow);
            var scale = XWindow.Content.XamlRoot.RasterizationScale;
            var origin = default(NativePoint);
            ClientToScreen(handle, ref origin);
            return ((int)Math.Round(origin.X + (x * scale)), (int)Math.Round(origin.Y + (y * scale)), handle);
        });
        SetForegroundWindow(hwnd);
        SetCursorPos(screenX, screenY);
        await Task.Delay(80);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // left down
        await Task.Delay(60);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // left up
        await Task.Delay(500);
    }

    /// <summary>The prompt dialog's text box: drawn inside the app window, so its bounds are window DIPs.</summary>
    /// <summary>The dialog's text box in the main window's shot, in DIPs: a ContentDialog is drawn in the window.</summary>
    public static Task<Rect> DialogInputAsync() =>
        Harness.OnUi(() => Bounds(InPopups<TextBox>(_ => true) ?? throw new InvalidOperationException("no dialog text box")));

    public static async Task TapDialogButtonAsync(string text)
    {
        var bounds = await Harness.OnUi(() => Bounds(InPopups<XamlButton>(b => b.Content as string == text) ?? throw new InvalidOperationException($"no {text} button")));
        await TapAsync(bounds.Center.X, bounds.Center.Y);
    }

    public static Task DismissDialogAsync() => Harness.OnUi(() => InPopups<ContentDialog>(_ => true)?.Hide());

    public static async Task OpenDropDownAsync(Picker picker)
    {
        await Harness.OnUi(() => ((ComboBox)picker.Handler!.PlatformView!).IsDropDownOpen = true);
        await Task.Delay(1000);
    }

    /// <summary>Null: a ContentDialog is part of the window's own capture, which DWM composes in hardware.</summary>
    public static Task<Rect?> ShowHardwareContentDialogAsync() => Task.FromResult<Rect?>(null);

    /// <summary>Null: the drop-down is its own window, captured as its own shot.</summary>
    public static Task<Rect?> CompositedDropDownAsync() => Task.FromResult<Rect?>(null);

    public static Task CloseDropDownAsync(Picker picker) =>
        Harness.OnUi(() => ((ComboBox)picker.Handler!.PlatformView!).IsDropDownOpen = false);

    static T? InPopups<T>(Func<T, bool> match)
        where T : DependencyObject =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(XWindow.Content.XamlRoot)
            .Select(p => p.Child is { } child ? Find(child, match) : null)
            .FirstOrDefault(found => found is not null);

    static T? Find<T>(DependencyObject node, Func<T, bool> match)
        where T : DependencyObject
    {
        if (node is T typed && match(typed))
        {
            return typed;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (Find(VisualTreeHelper.GetChild(node, i), match) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    static Rect Bounds(FrameworkElement view)
    {
        var bounds = view.TransformToVisual(null).TransformBounds(new WinRect(0, 0, view.ActualWidth, view.ActualHeight));
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    private static partial void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extraInfo);
}
