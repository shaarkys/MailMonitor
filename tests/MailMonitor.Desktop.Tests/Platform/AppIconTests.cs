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

    private static byte[] RenderPixels(int size, bool paused, bool unread)
    {
        using var bitmap = AppIconFactory.Render(size, paused, unread);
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
