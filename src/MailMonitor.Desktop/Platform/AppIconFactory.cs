using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Draws the application icon (a simple envelope) pixel by pixel, so the project ships no third-party
/// or PopMan artwork. The paused variant adds a grey bar badge.
/// </summary>
internal static class AppIconFactory
{
    public const int Size = 32;

    private const uint Transparent = 0x00000000;
    private const uint Border = 0xFF1565C0;
    private const uint Paper = 0xFFE3F2FD;
    private const uint PausedBadge = 0xFF616161;

    public static WindowIcon CreateIcon(bool paused = false) => new(CreateBitmap(paused));

    public static Bitmap CreateBitmap(bool paused = false)
    {
        var pixels = RenderPixels(paused);
        var bitmap = new WriteableBitmap(new PixelSize(Size, Size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var buffer = bitmap.Lock())
        {
            for (var y = 0; y < Size; y++)
            {
                var row = new int[Size];
                for (var x = 0; x < Size; x++)
                {
                    row[x] = unchecked((int)pixels[(y * Size) + x]);
                }

                Marshal.Copy(row, 0, buffer.Address + (y * buffer.RowBytes), Size);
            }
        }

        return bitmap;
    }

    /// <summary>Returns BGRA (as 0xAARRGGBB little-endian words) premultiplied pixels, row-major.</summary>
    internal static uint[] RenderPixels(bool paused)
    {
        var pixels = new uint[Size * Size];
        Array.Fill(pixels, Transparent);

        const int left = 2, right = 29, top = 7, bottom = 25;
        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                var edge = x <= left + 1 || x >= right - 1 || y <= top + 1 || y >= bottom - 1;
                pixels[(y * Size) + x] = edge ? Border : Paper;
            }
        }

        // Envelope flap: two lines from the top corners meeting below the centre.
        DrawThickLine(pixels, left + 1, top + 1, 16, 18, Border);
        DrawThickLine(pixels, right - 1, top + 1, 15, 18, Border);

        if (paused)
        {
            for (var y = 18; y <= 29; y++)
            {
                for (var x = 20; x <= 30; x++)
                {
                    var inBar = (x is >= 22 and <= 24) || (x is >= 26 and <= 28);
                    pixels[(y * Size) + x] = inBar ? PausedBadge : 0xFFFFFFFF;
                }
            }
        }

        return pixels;
    }

    private static void DrawThickLine(uint[] pixels, int x0, int y0, int x1, int y1, uint color)
    {
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var error = dx + dy;
        while (true)
        {
            Plot(pixels, x0, y0, color);
            Plot(pixels, x0, y0 + 1, color);
            if (x0 == x1 && y0 == y1)
            {
                return;
            }

            var doubled = 2 * error;
            if (doubled >= dy)
            {
                error += dy;
                x0 += sx;
            }

            if (doubled <= dx)
            {
                error += dx;
                y0 += sy;
            }
        }
    }

    private static void Plot(uint[] pixels, int x, int y, uint color)
    {
        if (x is >= 0 and < Size && y is >= 0 and < Size)
        {
            pixels[(y * Size) + x] = color;
        }
    }
}
