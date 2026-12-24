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

    /// <summary>
    /// The smallest rectangle holding every pixel that isn't pure black (alpha ignored), or null when all are. Windows
    /// popup windows are larger than their content and capture the rest as pure black, with opaque alpha.
    /// </summary>
    public static (int X, int Y, int Width, int Height)? ContentBounds(byte[] pixels, int width, int height)
    {
        bool Black(int x, int y)
        {
            var i = ((y * width) + x) * 4;
            return pixels[i] == 0 && pixels[i + 1] == 0 && pixels[i + 2] == 0;
        }
        bool RowBlack(int y) => Enumerable.Range(0, width).All(x => Black(x, y));
        int top = 0, bottom = height - 1;
        while (top <= bottom && RowBlack(top))
        {
            top++;
        }
        if (top > bottom)
        {
            return null;
        }
        while (RowBlack(bottom))
        {
            bottom--;
        }
        bool ColumnBlack(int x) => Enumerable.Range(top, bottom - top + 1).All(y => Black(x, y));
        int left = 0, right = width - 1;
        while (ColumnBlack(left))
        {
            left++;
        }
        while (ColumnBlack(right))
        {
            right--;
        }
        return (left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>A copy of a rectangle of the pixels.</summary>
    public static byte[] Crop(byte[] pixels, int width, int x, int y, int cropWidth, int cropHeight)
    {
        var cropped = new byte[cropWidth * cropHeight * 4];
        for (var row = 0; row < cropHeight; row++)
        {
            Buffer.BlockCopy(pixels, (((y + row) * width) + x) * 4, cropped, row * cropWidth * 4, cropWidth * 4);
        }
        return cropped;
    }

    public static long Hash(ReadOnlySpan<byte> pixels)
    {
        var hash = new HashCode();
        hash.AddBytes(pixels);
        return hash.ToHashCode();
    }
}
