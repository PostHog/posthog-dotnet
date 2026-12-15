namespace PostHog.Maui.Internal;

/// <summary>Masking and change detection on raw 32-bit pixels (BGRA or ARGB, top-down rows).</summary>
internal static class PixelBuffer
{
    /// <summary>
    /// Paints each mask rectangle opaque black. The rectangles are in screen pixels; <paramref name="originX"/> and
    /// <paramref name="originY"/> are the buffer's top-left corner on screen. Parts outside the buffer are clipped.
    /// </summary>
    public static void PaintMasks(byte[] pixels, int width, int height, double originX, double originY, IEnumerable<Rect> masks)
    {
        foreach (var mask in masks)
        {
            int left = Math.Max(0, (int)Math.Floor(mask.Left - originX)), top = Math.Max(0, (int)Math.Floor(mask.Top - originY));
            int right = Math.Min(width, (int)Math.Ceiling(mask.Right - originX)), bottom = Math.Min(height, (int)Math.Ceiling(mask.Bottom - originY));
            for (var y = top; y < bottom; y++)
            {
                var start = ((y * width) + left) * 4;
                for (var i = start; i < start + ((right - left) * 4); i += 4)
                {
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = 0;
                    pixels[i + 3] = 255;
                }
            }
        }
    }

    public static long Hash(ReadOnlySpan<byte> pixels)
    {
        var hash = new HashCode();
        hash.AddBytes(pixels);
        return hash.ToHashCode();
    }
}
