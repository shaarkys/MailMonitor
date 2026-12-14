using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Sync;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Renders real frames (Skia, Inter font) of every window into PNG files for visual review. These
/// tests are skipped unless <c>MAILMONITOR_SCREENSHOTS=1</c>; the output directory is
/// <c>MAILMONITOR_SCREENSHOT_DIR</c> (default: <c>%TEMP%/mailmonitor-screens</c>).
/// </summary>
public sealed class ScreenshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static bool Enabled => Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOTS") == "1";

    internal static string OutputDirectory
    {
        get
        {
            var directory = Environment.GetEnvironmentVariable("MAILMONITOR_SCREENSHOT_DIR") is { Length: > 0 } configured
                ? configured
                : Path.Combine(Path.GetTempPath(), "mailmonitor-screens");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark", 1280, 720)]
    [InlineData("cs", "Light", 1280, 720)]
    [InlineData("en", "Dark", 1280, 720)]
    [InlineData("en", "Light", 1280, 720)]
    [InlineData("cs", "Dark", 800, 600)]
    [InlineData("en", "Light", 800, 600)]
    [InlineData("cs", "Light", 1400, 820)]
    public async Task Main_window_with_demo_data(string language, string theme, int width, int height)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = width, Height = height };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            if (viewModel.Navigation.OfType<AccountNodeViewModel>().FirstOrDefault() is { } account)
            {
                account.IsExpanded = true;
                await account.FolderLoad;
            }

            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = Math.Min(1, viewModel.Messages.Count - 1);
            await WaitForPreviewAsync(viewModel, grid);

            Save(window, $"main-{language}-{theme.ToLowerInvariant()}-{width}x{height}");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark")]
    [InlineData("en", "Light")]
    public async Task Main_window_without_accounts(string language, string theme)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Save(window, $"main-empty-{language}-{theme.ToLowerInvariant()}");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark", true)]
    [InlineData("cs", "Light", true)]
    [InlineData("en", "Dark", true)]
    [InlineData("cs", "Dark", false)]
    [InlineData("en", "Light", false)]
    public async Task Accounts_window(string language, string theme, bool withAccounts)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: withAccounts, Ct);
        var viewModel = environment.Services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        if (withAccounts)
        {
            viewModel.SelectedItem = viewModel.Items[^1];
        }

        var window = new AccountsWindow();
        window.Attach(viewModel);
        window.Show();
        Save(window, $"accounts-{(withAccounts ? "list" : "empty")}-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark")]
    [InlineData("cs", "Light")]
    [InlineData("en", "Dark")]
    public async Task Settings_window(string language, string theme)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;
        var viewModel = new SettingsViewModel(
            services.GetRequiredService<ConfigurationUpdater>(),
            services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            services.GetRequiredService<ILogger<SettingsViewModel>>());
        await viewModel.LoadAsync(Ct);
        var window = new SettingsWindow();
        window.Attach(viewModel);
        window.Show();
        Save(window, $"settings-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark")]
    [InlineData("en", "Light")]
    public async Task Diagnostics_window(string language, string theme)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var viewModel = environment.Services.GetRequiredService<DiagnosticsViewModel>();
        await viewModel.RefreshAsync();
        var window = new DiagnosticsWindow();
        window.Attach(viewModel);
        window.Show();
        Save(window, $"diagnostics-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Dark")]
    [InlineData("en", "Light")]
    public void Message_dialogs_and_text_viewer(string language, string theme)
    {
        Assert.SkipUnless(Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new UiScope(language, theme);
        var variant = theme.ToLowerInvariant();

        var confirm = MessageDialog.CreateConfirmation(
            Resources.Strings.Accounts_RemoveTitle,
            UiCulture.Format(Resources.Strings.Accounts_RemoveMessage, "Osobní pošta"),
            Resources.Strings.Accounts_RemoveButton,
            isDestructive: true);
        confirm.Show();
        Save(confirm, $"dialog-confirm-{language}-{variant}");
        confirm.Close();

        var information = MessageDialog.CreateInformation(
            Resources.Strings.Settings_Title,
            Resources.Strings.Settings_RestartNotice,
            Resources.Strings.Common_Ok);
        information.Show();
        Save(information, $"dialog-info-{language}-{variant}");
        information.Close();

        var viewer = TextViewerWindow.Create(
            Resources.Strings.Command_ViewHeaders,
            "Received: from mail.example.net (mail.example.net [192.0.2.10])\r\nFrom: Alice <alice@example.com>\r\nTo: bob@example.org\r\nSubject: Quarterly report\r\nDate: Thu, 10 Dec 2026 09:15:00 +0100\r\nMessage-ID: <1234@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8");
        viewer.Width = 760;
        viewer.Height = 420;
        viewer.Show();
        Save(viewer, $"textviewer-{language}-{variant}");
        viewer.Close();
    }

    /// <summary>
    /// The preview follows the selection after a short debounce on the real clock; screenshot runs
    /// wait (bounded) until it shows the selected message.
    /// </summary>
    internal static async Task WaitForPreviewAsync(MainWindowViewModel viewModel, DataGrid grid)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await viewModel.Preview.CurrentLoad;
            if (grid.SelectedItem is MessageRowViewModel row && viewModel.Preview.Subject == row.Subject)
            {
                return;
            }

            await Task.Delay(50, Ct);
        }
    }

    internal static void Save(Window window, string name)
    {
        // Let bindings, deferred layout and the first render settle.
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
        }

        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        frame.Save(Path.Combine(OutputDirectory, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    /// <summary>Applies a UI language and theme variant for one test and restores the previous ones.</summary>
    internal sealed class UiScope : IDisposable
    {
        private readonly CultureInfo? _previousCulture = Resources.Strings.Culture;
        private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
        private readonly ThemeVariant? _previousTheme = Avalonia.Application.Current!.RequestedThemeVariant;

        public UiScope(string language, string theme)
        {
            UiCulture.Apply(CultureInfo.GetCultureInfo(language));
            Avalonia.Application.Current!.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        }

        public void Dispose()
        {
            Resources.Strings.Culture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = null;
            Avalonia.Application.Current!.RequestedThemeVariant = _previousTheme;
        }
    }
}
