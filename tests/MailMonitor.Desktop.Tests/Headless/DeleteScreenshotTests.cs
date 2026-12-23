using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of rows marked for deletion in mark mode and of the Settings "Deleting" card (opt-in, same harness and
/// output directory as <see cref="ScreenshotTests"/>).
/// </summary>
public sealed class DeleteScreenshotTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Main_window_with_marked_messages(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        await environment.Services.GetRequiredService<ConfigurationUpdater>()
            .UpdateGeneralAsync(g => g with { DeleteMode = DeleteMode.MarkForDeletion }, Ct);
        var cache = environment.Services.GetRequiredService<IMailboxCache>();
        var keys = (await cache.QueryAsync(new MessageQuery { Limit = 10 }, Ct)).Select(m => m.Summary.Key).ToList();
        Assert.True(keys.Count >= 5, "The demo data has too few messages.");
        await cache.SetMarkedForDeleteAsync([keys[1], keys[2], keys[4]], marked: true, Ct);

        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, viewModel.MarkedCount);
            Assert.True(viewModel.IsMarkMode);
            Assert.Equal(3, viewModel.Messages.Count(r => r.IsMarkedForDelete));
            Assert.True(window.FindControl<Button>("DeleteMarkedButton")!.IsVisible);

            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = 2;
            await ScreenshotTests.WaitForPreviewAsync(viewModel, grid);
            ScreenshotTests.Save(window, $"main-marked-{language}-{theme.ToLowerInvariant()}");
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
    public async Task Settings_deleting_card(string language, string theme)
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
        // Rendered with the documented defaults (Immediate, both confirmations on).
        Assert.Equal(DeleteMode.Immediate, viewModel.SelectedDeleteMode.Value);
        Assert.True(viewModel.ConfirmMoveToTrash);
        Assert.True(viewModel.ConfirmPermanentDelete);
        var window = new SettingsWindow { Height = 900 };
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("DeletingCard")!.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"settings-deleting-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }
}
