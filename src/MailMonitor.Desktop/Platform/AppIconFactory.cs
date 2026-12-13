using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// The application icon: an original vector design (a white envelope on a blue tile with a green
/// "pulse" badge for active monitoring), drawn with Avalonia's renderer, so the project ships no
/// third-party or PopMan artwork. Variants: paused (grey badge with pause bars) and unread (orange dot).
/// The same drawing produces the multi-size <c>Assets/MailMonitor.ico</c> used as the executable icon.
/// </summary>
internal static class AppIconFactory
{
    /// <summary>Sizes of the executable and window icon (Windows picks the best match per DPI).</summary>
    public static IReadOnlyList<int> IcoSizes { get; } = [16, 20, 24, 32, 48, 256];

    /// <summary>Sizes of the tray icon (the notification area never needs more than 48 px).</summary>
    public static IReadOnlyList<int> TraySizes { get; } = [16, 20, 24, 32, 48];

    private const double Canvas = 64;

    private static readonly Color TileTop = Color.FromRgb(0x2B, 0x88, 0xD8);
    private static readonly Color TileBottom = Color.FromRgb(0x0F, 0x5B, 0xA8);
    private static readonly Color Flap = Color.FromRgb(0x0F, 0x5B, 0xA8);
    private static readonly Color Active = Color.FromRgb(0x10, 0x89, 0x0E);
    private static readonly Color Paused = Color.FromRgb(0x6E, 0x6E, 0x6E);
    private static readonly Color Unread = Color.FromRgb(0xF7, 0x63, 0x0C);

    /// <summary>Window or tray icon with every size in <paramref name="sizes"/> (default: <see cref="IcoSizes"/>).</summary>
    public static WindowIcon CreateIcon(bool paused = false, bool unread = false, IReadOnlyList<int>? sizes = null)
    {
        using var stream = new MemoryStream(CreateIco(sizes ?? IcoSizes, paused, unread));
        return new WindowIcon(stream);
    }

    /// <summary>Renders the icon at <paramref name="size"/> × <paramref name="size"/> pixels.</summary>
    public static RenderTargetBitmap Render(int size, bool paused = false, bool unread = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 256);
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var scale = size / Canvas;
            using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            {
                Draw(context, paused, unread);
            }
        }

        return bitmap;
    }

    /// <summary>Encodes the icon as PNG.</summary>
    public static byte[] RenderPng(int size, bool paused = false, bool unread = false)
    {
        using var bitmap = Render(size, paused, unread);
        using var stream = new MemoryStream();
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        return stream.ToArray();
    }

    /// <summary>
    /// Builds a Windows .ico file with one PNG-compressed 32-bit image per size (supported since
    /// Windows Vista; also read by Avalonia on every platform).
    /// </summary>
    public static byte[] CreateIco(IReadOnlyList<int> sizes, bool paused = false, bool unread = false)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        if (sizes.Count is 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(sizes), "An icon needs 1 to 16 sizes.");
        }

        var images = sizes.Select(size => RenderPng(size, paused, unread)).ToList();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            const int headerSize = 6;
            const int entrySize = 16;
            writer.Write((ushort)0); // reserved
            writer.Write((ushort)1); // type: icon
            writer.Write((ushort)images.Count);

            var offset = headerSize + (entrySize * images.Count);
            for (var i = 0; i < images.Count; i++)
            {
                var size = sizes[i];
                writer.Write((byte)(size >= 256 ? 0 : size)); // 0 means 256
                writer.Write((byte)(size >= 256 ? 0 : size));
                writer.Write((byte)0); // no palette
                writer.Write((byte)0); // reserved
                writer.Write((ushort)1); // colour planes
                writer.Write((ushort)32); // bits per pixel
                writer.Write(images[i].Length);
                writer.Write(offset);
                offset += images[i].Length;
            }

            foreach (var image in images)
            {
                writer.Write(image);
            }
        }

        return stream.ToArray();
    }

    /// <summary>Draws the icon on a 64 × 64 canvas.</summary>
    internal static void Draw(DrawingContext context, bool paused, bool unread)
    {
        ArgumentNullException.ThrowIfNull(context);
        var white = new ImmutableSolidColorBrush(Colors.White);

        // Tile
        var tile = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(TileTop, 0), new GradientStop(TileBottom, 1) },
        };
        context.DrawRectangle(tile, null, new Rect(2, 2, 60, 60), 13, 13);

        // Envelope with its flap
        context.DrawRectangle(white, null, new Rect(10, 17, 42, 29), 3.5, 3.5);
        var flapPen = new Pen(new SolidColorBrush(Flap), 3.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, flapPen, new PolylineGeometry([new Point(12.5, 20), new Point(31, 33.5), new Point(49.5, 20)], isFilled: false));

        // Monitoring badge: pulse line (active) or pause bars (paused)
        var badgeCentre = new Point(47, 46);
        context.DrawEllipse(new SolidColorBrush(paused ? Paused : Active), new Pen(white, 3), badgeCentre, 13.5, 13.5);
        if (paused)
        {
            context.DrawRectangle(white, null, new Rect(41.5, 40, 3.8, 12), 1, 1);
            context.DrawRectangle(white, null, new Rect(48.7, 40, 3.8, 12), 1, 1);
        }
        else
        {
            var pulsePen = new Pen(white, 2.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            context.DrawGeometry(null, pulsePen, new PolylineGeometry(
                [new Point(38, 46.5), new Point(42, 46.5), new Point(44.5, 40.5), new Point(48.5, 52.5), new Point(51, 46.5), new Point(56, 46.5)],
                isFilled: false));
        }

        // Unread dot
        if (unread)
        {
            context.DrawEllipse(new SolidColorBrush(Unread), new Pen(white, 3), new Point(51, 13), 9.5, 9.5);
        }
    }
}
