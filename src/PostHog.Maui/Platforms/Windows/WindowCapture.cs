using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static PostHog.Maui.Platforms.Windows.NativeMethods;

namespace PostHog.Maui.Platforms.Windows;

/// <summary>Grabs a window's client area with GDI <c>PrintWindow</c>, masks it and encodes it as JPEG via WIC.</summary>
internal static class WindowCapture
{
    /// <summary>
    /// The client area's pixels (BGRA, top-down) and its screen rectangle in physical pixels, or null when the window
    /// can't be captured. <c>PW_RENDERFULLCONTENT</c> asks DWM for the composed content, which includes WebView2 and
    /// other DirectComposition visuals that XAML <c>RenderTargetBitmap</c> renders black. Without the flag the whole
    /// WinUI 3 window comes back black. <paramref name="buffer"/> is reused when it has the right size, so a steady
    /// window doesn't allocate a large object every frame.
    /// </summary>
    public static unsafe (byte[] Pixels, NativeRect Client)? Capture(IntPtr hwnd, byte[]? buffer, uint flags = PwRenderFullContent)
    {
        if (!GetWindowRect(hwnd, out var window) || !GetClientRect(hwnd, out var client))
        {
            return null;
        }
        var origin = default(NativePoint);
        ClientToScreen(hwnd, ref origin);
        int windowWidth = window.Right - window.Left, windowHeight = window.Bottom - window.Top;
        int width = client.Right, height = client.Bottom;
        if (width <= 0 || height <= 0 || windowWidth <= 0 || windowHeight <= 0)
        {
            return null;
        }

        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader),
            Width = windowWidth,
            Height = -windowHeight, // top-down
            Planes = 1,
            BitCount = 32,
        };
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var bitmap = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (bitmap == IntPtr.Zero)
            {
                return null;
            }
            var old = SelectObject(dc, bitmap);
            var ok = PrintWindow(hwnd, dc, flags);
            SelectObject(dc, old);
            if (!ok)
            {
                return null;
            }

            // Crop the client area out of the whole-window capture (which includes the invisible resize borders).
            int offsetX = origin.X - window.Left, offsetY = origin.Y - window.Top;
            width = Math.Min(width, windowWidth - offsetX);
            height = Math.Min(height, windowHeight - offsetY);
            if (offsetX < 0 || offsetY < 0 || width <= 0 || height <= 0)
            {
                return null;
            }
            var pixels = buffer?.Length == width * height * 4 ? buffer : new byte[width * height * 4];
            for (var row = 0; row < height; row++)
            {
                Marshal.Copy(bits + (((offsetY + row) * windowWidth) + offsetX) * 4, pixels, row * width * 4, width * 4);
            }
            return (pixels, new NativeRect { Left = origin.X, Top = origin.Y, Right = origin.X + width, Bottom = origin.Y + height });
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }
            DeleteDC(dc);
        }
    }

    /// <summary>Paints each mask rectangle (physical pixels, relative to the client area) solid black.</summary>
    public static void PaintMasks(byte[] pixels, int width, int height, IEnumerable<Rect> masks)
    {
        foreach (var mask in masks)
        {
            int left = Math.Max(0, (int)Math.Floor(mask.Left)), top = Math.Max(0, (int)Math.Floor(mask.Top));
            int right = Math.Min(width, (int)Math.Ceiling(mask.Right)), bottom = Math.Min(height, (int)Math.Ceiling(mask.Bottom));
            for (var y = top; y < bottom; y++)
            {
                var start = ((y * width) + left) * 4;
                Array.Clear(pixels, start, Math.Max(0, right - left) * 4);
                for (var i = start + 3; i < start + ((right - left) * 4); i += 4)
                {
                    pixels[i] = 255; // opaque black
                }
            }
        }
    }

    public static long Hash(byte[] pixels)
    {
        var hash = new HashCode();
        hash.AddBytes(pixels);
        return hash.ToHashCode();
    }

    /// <summary>Encodes BGRA pixels as a JPEG <c>data:</c> URL, scaled to the given size (device-independent pixels).</summary>
    public static string EncodeJpeg(byte[] pixels, int width, int height, int outputWidth, int outputHeight, int quality)
    {
        using var stream = new InMemoryRandomAccessStream();
        var properties = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(Math.Clamp(quality, 1, 100) / 100f, global::Windows.Foundation.PropertyType.Single),
        };
        var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, properties).AsTask().GetAwaiter().GetResult();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        if (outputWidth != width || outputHeight != height)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, outputWidth);
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, outputHeight);
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        encoder.FlushAsync().AsTask().GetAwaiter().GetResult();

        var bytes = new byte[stream.Size];
        using (var reader = new DataReader(stream.GetInputStreamAt(0)))
        {
            reader.LoadAsync((uint)stream.Size).AsTask().GetAwaiter().GetResult();
            reader.ReadBytes(bytes);
        }
        return "data:image/jpeg;base64," + Convert.ToBase64String(bytes);
    }
}
