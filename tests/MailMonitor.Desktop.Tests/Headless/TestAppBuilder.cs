using Avalonia;
using Avalonia.Headless;
using Xunit;
using MailMonitor.Desktop;
using MailMonitor.Desktop.Tests.Headless;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

// Several tests change process-wide state (resource culture, application theme), so they run serially.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Headless Avalonia application: the real App (styles, themes) without the shell/host. Rendering uses
/// Skia with the bundled Inter font, so layout uses real text metrics and the screenshot tests can
/// capture real frames (<see cref="ScreenshotTests"/>).
/// </summary>
internal static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();
}
