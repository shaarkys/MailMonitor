using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless.XUnit;
using MailMonitor.Desktop.Platform;

namespace MailMonitor.Desktop.Tests.Platform;

/// <summary>The vector application icon, its variants and the generated .ico file.</summary>
public sealed class AppIconTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [AvaloniaFact]
    public void Ico_contains_one_png_image_per_size()
    {
        var ico = AppIconFactory.CreateIco(AppIconFactory.IcoSizes);

        var entries = ParseIco(ico);

        Assert.Equal([16, 20, 24, 32, 48, 256], entries.Select(e => e.Size));
        Assert.All(entries, e => Assert.Equal(PngSignature, ico.AsSpan(e.Offset, PngSignature.Length).ToArray()));
        Assert.Equal(ico.Length, entries[^1].Offset + entries[^1].Length);
    }

    [AvaloniaFact]
    public void Rendered_icon_has_transparent_corners_and_an_opaque_tile()
    {
        var pixels = RenderPixels(32, paused: false, unread: false);

        Assert.Equal(0, Alpha(pixels, 32, 0, 0));
        Assert.Equal(255, Alpha(pixels, 32, 16, 16));
        Assert.Equal(255, Alpha(pixels, 32, 4, 28));
    }

    [AvaloniaFact]
    public void Paused_and_unread_variants_differ_from_the_normal_icon()
    {
        var normal = RenderPixels(32, paused: false, unread: false);
        var paused = RenderPixels(32, paused: true, unread: false);
        var unread = RenderPixels(32, paused: false, unread: true);

        Assert.NotEqual(normal, paused);
        Assert.NotEqual(normal, unread);
        Assert.NotEqual(paused, unread);
    }

    [AvaloniaFact]
    public void Window_and_tray_icons_are_created_for_every_variant()
    {
        // The headless platform keeps no icon data, so this checks creation only; the .ico bytes are
        // covered by the tests above.
        Assert.NotNull(AppIconFactory.CreateIcon());
        Assert.NotNull(AppIconFactory.CreateIcon(paused: true, unread: true, AppIconFactory.TraySizes));
    }

    [AvaloniaTheory]
    [InlineData(0, false)]
    [InlineData(7, false)]
    [InlineData(150, false)]
    [InlineData(7, true)]
    [InlineData(150, true)]
    public void Tray_icon_with_a_count_badge_renders_at_every_tray_size(int count, bool paused)
    {
        foreach (var kind in new[] { TrayBadgeKind.New, TrayBadgeKind.Unread })
        {
            var badge = new TrayBadge(count, kind);
            Assert.NotNull(AppIconFactory.CreateTrayIcon(paused, badge));
            foreach (var size in AppIconFactory.TraySizes)
            {
                Assert.NotEmpty(AppIconFactory.RenderPng(size, paused, unread: false, badge));
            }
        }
    }

    [AvaloniaFact]
    public void Count_badges_differ_by_number_and_kind_and_an_empty_badge_draws_nothing()
    {
        var plain = RenderPixels(32, paused: false, unread: false);
        var none = RenderPixels(32, false, new TrayBadge(0, TrayBadgeKind.New));
        var seven = RenderPixels(32, false, new TrayBadge(7, TrayBadgeKind.New));
        var eight = RenderPixels(32, false, new TrayBadge(8, TrayBadgeKind.New));
        var sevenUnread = RenderPixels(32, false, new TrayBadge(7, TrayBadgeKind.Unread));
        var many = RenderPixels(32, false, new TrayBadge(150, TrayBadgeKind.New));

        Assert.Equal(plain, none);
        Assert.NotEqual(plain, seven);
        Assert.NotEqual(seven, eight);
        Assert.NotEqual(seven, sevenUnread);
        Assert.NotEqual(seven, many);
    }

    /// <summary>Writes tray icon variants to <c>MAILMONITOR_SCREENSHOT_DIR</c> for visual review (only with <c>MAILMONITOR_SCREENSHOTS=1</c>).</summary>
    [AvaloniaFact]
    public void Tray_icon_previews()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOTS") == "1"
                && Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOT_DIR") is { Length: > 0 },
            "Set MAILMONITOR_SCREENSHOTS=1 and MAILMONITOR_SCREENSHOT_DIR to render the tray icon previews.");
        var directory = Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOT_DIR")!;
        Directory.CreateDirectory(directory);
        var variants = new (string Name, bool Paused, TrayBadge Badge)[]
        {
            ("none", false, TrayBadge.None),
            ("new-3", false, new TrayBadge(3, TrayBadgeKind.New)),
            ("new-42", false, new TrayBadge(42, TrayBadgeKind.New)),
            ("new-150", false, new TrayBadge(150, TrayBadgeKind.New)),
            ("unread-7", false, new TrayBadge(7, TrayBadgeKind.Unread)),
            ("unread-150-paused", true, new TrayBadge(150, TrayBadgeKind.Unread)),
            ("paused", true, TrayBadge.None),
        };
        foreach (var (name, paused, badge) in variants)
        {
            foreach (var size in new[] { 16, 32, 64 })
            {
                File.WriteAllBytes(Path.Combine(directory, $"tray-{name}-{size}.png"), AppIconFactory.RenderPng(size, paused, unread: false, badge));
            }
        }
    }

    [Fact]
    public void Invalid_sizes_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AppIconFactory.CreateIco([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => AppIconFactory.Render(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AppIconFactory.Render(257));
    }

    [Fact]
    public void Committed_executable_icon_has_every_size()
    {
        var path = Path.Combine(DesktopSourceDirectory(), "Assets", "MailMonitor.ico");

        var entries = ParseIco(File.ReadAllBytes(path));

        Assert.Equal(AppIconFactory.IcoSizes, entries.Select(e => e.Size));
    }

    /// <summary>
    /// Regenerates <c>src/MailMonitor.Desktop/Assets/MailMonitor.ico</c> (the executable icon) from the
    /// vector drawing. Runs only with <c>MAILMONITOR_GENERATE_ICON=1</c>; the PNG previews go to
    /// <c>MAILMONITOR_SCREENSHOT_DIR</c> when that is set.
    /// </summary>
    [AvaloniaFact]
    public void Generate_executable_icon()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MAILMONITOR_GENERATE_ICON") == "1", "Set MAILMONITOR_GENERATE_ICON=1 to regenerate the icon.");
        var assets = Path.Combine(DesktopSourceDirectory(), "Assets");
        Directory.CreateDirectory(assets);
        File.WriteAllBytes(Path.Combine(assets, "MailMonitor.ico"), AppIconFactory.CreateIco(AppIconFactory.IcoSizes));

        if (Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOT_DIR") is { Length: > 0 } previews)
        {
            Directory.CreateDirectory(previews);
            foreach (var (name, paused, unread) in new[] { ("normal", false, false), ("paused", true, false), ("unread", false, true) })
            {
                foreach (var size in new[] { 16, 32, 256 })
                {
                    File.WriteAllBytes(Path.Combine(previews, $"icon-{name}-{size}.png"), AppIconFactory.RenderPng(size, paused, unread));
                }
            }
        }
    }

    private static string DesktopSourceDirectory() =>
        typeof(AppIconTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "DesktopSourceDirectory").Value!;

    private static List<(int Size, int Length, int Offset)> ParseIco(byte[] ico)
    {
        Assert.True(ico.Length >= 6);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(0)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        var entries = new List<(int, int, int)>();
        for (var i = 0; i < count; i++)
        {
            var entry = ico.AsSpan(6 + (16 * i), 16);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            Assert.Equal(width, height);
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]));
            entries.Add((width, BinaryPrimitives.ReadInt32LittleEndian(entry[8..]), BinaryPrimitives.ReadInt32LittleEndian(entry[12..])));
        }

        return entries;
    }

    private static byte[] RenderPixels(int size, bool paused, bool unread) => RenderPixels(size, paused, unread, TrayBadge.None);

    private static byte[] RenderPixels(int size, bool paused, TrayBadge badge) => RenderPixels(size, paused, unread: false, badge);

    private static byte[] RenderPixels(int size, bool paused, bool unread, TrayBadge badge)
    {
        using var bitmap = AppIconFactory.Render(size, paused, unread, badge);
        var stride = size * 4;
        var buffer = new byte[stride * size];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, size, size), handle.AddrOfPinnedObject(), buffer.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        return buffer;
    }

    /// <summary>Alpha of a BGRA/RGBA pixel (alpha is the fourth byte in both layouts).</summary>
    private static int Alpha(byte[] pixels, int size, int x, int y) => pixels[(((y * size) + x) * 4) + 3];
}
