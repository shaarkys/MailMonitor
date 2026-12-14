using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// The application icon: an original vector design (a white envelope on a blue tile with a green
/// "pulse" badge for active monitoring), drawn with Avalonia's renderer, so the project ships no
/// third-party or PopMan artwork. Variants: paused (grey badge with pause bars), unread (orange dot) and a number badge
/// for the tray (<see cref="TrayBadge"/>: red for new, orange for unread messages).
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
    private static readonly Color NewBadge = Color.FromRgb(0xC4, 0x2B, 0x1C);
    private static readonly Color UnreadBadge = Color.FromRgb(0xCA, 0x50, 0x10);

    /// <summary>Window or tray icon with every size in <paramref name="sizes"/> (default: <see cref="IcoSizes"/>).</summary>
    public static WindowIcon CreateIcon(bool paused = false, bool unread = false, IReadOnlyList<int>? sizes = null)
    {
        using var stream = new MemoryStream(CreateIco(sizes ?? IcoSizes, paused, unread));
        return new WindowIcon(stream);
    }

    /// <summary>Tray icon with a number badge (<see cref="TraySizes"/>); an invisible badge gives the plain icon.</summary>
    public static WindowIcon CreateTrayIcon(bool paused, TrayBadge badge)
    {
        using var stream = new MemoryStream(CreateIco(TraySizes, paused, unread: false, badge));
        return new WindowIcon(stream);
    }

    /// <summary>Renders the icon at <paramref name="size"/> × <paramref name="size"/> pixels.</summary>
    public static RenderTargetBitmap Render(int size, bool paused = false, bool unread = false) => Render(size, paused, unread, TrayBadge.None);

    /// <summary>Renders the icon with a number badge at <paramref name="size"/> × <paramref name="size"/> pixels.</summary>
    public static RenderTargetBitmap Render(int size, bool paused, bool unread, TrayBadge badge)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 256);
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var scale = size / Canvas;

            // Grayscale text antialiasing: subpixel (ClearType) rendering leaves coloured fringes on the badge digits,
            // which an icon (drawn on any background, often scaled) must not have.
            using (context.PushTextOptions(new TextOptions { TextRenderingMode = TextRenderingMode.Antialias }))
            using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            {
                Draw(context, paused, unread, badge, size);
            }
        }

        return bitmap;
    }

    /// <summary>Encodes the icon as PNG.</summary>
    public static byte[] RenderPng(int size, bool paused = false, bool unread = false) => RenderPng(size, paused, unread, TrayBadge.None);

    /// <summary>Encodes the icon with a number badge as PNG.</summary>
    public static byte[] RenderPng(int size, bool paused, bool unread, TrayBadge badge)
    {
        using var bitmap = Render(size, paused, unread, badge);
        using var stream = new MemoryStream();
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        return stream.ToArray();
    }

    /// <summary>
    /// Builds a Windows .ico file with one PNG-compressed 32-bit image per size (supported since
    /// Windows Vista; also read by Avalonia on every platform).
    /// </summary>
    public static byte[] CreateIco(IReadOnlyList<int> sizes, bool paused = false, bool unread = false) =>
        CreateIco(sizes, paused, unread, TrayBadge.None);

    /// <summary>Builds a Windows .ico file of the icon with a number badge (see the overload without one).</summary>
    public static byte[] CreateIco(IReadOnlyList<int> sizes, bool paused, bool unread, TrayBadge badge)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        if (sizes.Count is 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(sizes), "An icon needs 1 to 16 sizes.");
        }

        var images = sizes.Select(size => RenderPng(size, paused, unread, badge)).ToList();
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
    internal static void Draw(DrawingContext context, bool paused, bool unread) => Draw(context, paused, unread, TrayBadge.None);

    /// <summary>
    /// Draws the icon on a 64 × 64 canvas; a visible <paramref name="badge"/> replaces the unread dot. <paramref name="pixelSize"/>
    /// is the size of the final image, which decides how many digits the badge shows (<see cref="TrayBadge.TextFor"/>).
    /// </summary>
    internal static void Draw(DrawingContext context, bool paused, bool unread, TrayBadge badge, int pixelSize = (int)Canvas)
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

        if (badge.IsVisible)
        {
            DrawNumberBadge(context, badge.TextFor(pixelSize), badge.Kind, white);
        }
        else if (unread)
        {
            // Unread dot
            context.DrawEllipse(new SolidColorBrush(Unread), new Pen(white, 3), new Point(51, 13), 9.5, 9.5);
        }
    }

    /// <summary>
    /// A white-rimmed pill in the top-right corner with the count in bold white digits. It is large on purpose: the
    /// notification area shows the icon at 16 to 24 pixels, where only a big number stays legible.
    /// </summary>
    private static void DrawNumberBadge(DrawingContext context, string text, TrayBadgeKind kind, IBrush white)
    {
        var fontSize = text.Length switch { 1 => 36, 2 => 31, _ => 24 };
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Black);
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, white);

        const double height = 38;
        const double right = 63.5;
        const double top = 0.5;
        var width = Math.Clamp(formatted.Width + 12, height, 63);
        var pill = new Rect(right - width, top, width, height);
        var fill = new SolidColorBrush(kind == TrayBadgeKind.New ? NewBadge : UnreadBadge);
        context.DrawRectangle(fill, new Pen(white, 2.5), pill, height / 2, height / 2);

        // FormattedText's height includes the line gap; digits sit on the baseline and Extent is their ink height, so the
        // ink is centred in the pill (not the line box).
        var origin = new Point(pill.Center.X - (formatted.Width / 2), pill.Center.Y - formatted.Baseline + (formatted.Extent / 2));
        context.DrawText(formatted, origin);
    }
}
