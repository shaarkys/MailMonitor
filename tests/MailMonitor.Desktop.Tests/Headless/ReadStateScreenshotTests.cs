using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of new and unread rows, the tray icon the main window's counts produce, and the Reading and Notifications
/// settings with the read-state and tray options (opt-in, same harness and output directory as <see cref="ScreenshotTests"/>).
/// </summary>
public sealed class ReadStateScreenshotTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Main_window_with_new_and_unread_messages(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var cache = environment.Services.GetRequiredService<IMailboxCache>();

        // Newest first: two new, one read in this app only, the rest as the demo server reports them.
        var unread = (await cache.QueryAsync(new MessageQuery { UnreadOnly = true, Limit = 10 }, Ct)).Select(m => m.Summary.Key).ToList();
        Assert.True(unread.Count >= 4, "The demo data has too few unread messages.");
        await cache.MarkNewAsync([unread[0], unread[2]], Ct);
        await cache.SetLocalReadAsync([unread[3]], read: true, Ct);

        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, viewModel.TotalNew);
            Assert.Contains(viewModel.Messages, r => r.IsNew);

            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = Math.Min(4, viewModel.Messages.Count - 1);
            await ScreenshotTests.WaitForPreviewAsync(viewModel, grid);
            ScreenshotTests.Save(window, $"main-new-unread-{language}-{theme.ToLowerInvariant()}");

            // The tray as the shell would show it for these counts.
            foreach (var mode in new[] { TrayCountMode.New, TrayCountMode.Unread })
            {
                var badge = TrayIndicator.Badge(mode, viewModel.TotalNew, viewModel.TotalUnread);
                await File.WriteAllBytesAsync(
                    Path.Combine(ScreenshotTests.OutputDirectory, $"tray-main-{mode.ToString().ToLowerInvariant()}-{language}-32.png"),
                    AppIconFactory.RenderPng(32, paused: false, unread: false, badge),
                    Ct);
            }

            var toolTip = TrayIndicator.ToolTip("MailMonitor", viewModel.TotalNew, viewModel.TotalUnread, viewModel.AccountCounts, paused: true);
            Assert.True(toolTip.Length <= TrayIndicator.MaxToolTipLength);
            await File.WriteAllTextAsync(Path.Combine(ScreenshotTests.OutputDirectory, $"tray-tooltip-{language}.txt"), toolTip, Ct);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Settings_reading_and_tray_options(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;
        var viewModel = new SettingsViewModel(
            services.GetRequiredService<ConfigurationUpdater>(),
            services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            services.GetRequiredService<ILogger<SettingsViewModel>>());
        await viewModel.LoadAsync(Ct);
        viewModel.SelectedTrayCountMode = viewModel.TrayCountModeOptions.Single(o => o.Value == TrayCountMode.NewAndUnread);
        var window = new SettingsWindow { Height = 900 };
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("ReadingCard")!.BringIntoView();
        ScreenshotTests.Save(window, $"settings-read-state-{language}-{theme.ToLowerInvariant()}");
        window.FindControl<Border>("NotificationsCard")!.BringIntoView();
        ScreenshotTests.Save(window, $"settings-tray-count-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }
}
