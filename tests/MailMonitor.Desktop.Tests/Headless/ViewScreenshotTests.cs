using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of the message window, the Reading settings, the per-account view settings and the flat account view
/// (opt-in, same harness and output directory as <see cref="ScreenshotTests"/>).
/// </summary>
public sealed class ViewScreenshotTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", "Dark", 900, 640)]
    [InlineData("cs", "Light", 900, 640)]
    [InlineData("cs", "Dark", 560, 480)]
    [InlineData("en", "Light", 560, 480)]
    public async Task Message_window(string language, string theme, int width, int height)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var main = environment.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync(Ct);
        // The wide windows show a manageable account (enabled commands), the narrow one a read-only account (disabled commands).
        // A hostile demo message (deceptive link, dangerous attachment) is preferred, so the side panel is rendered too.
        var wantManage = width >= 900;
        var candidates = main.Messages.Where(m => main.FindAccount(m.Key.AccountId)?.AccessMode == (wantManage ? AccessMode.Manage : AccessMode.ReadOnly)).ToList();
        var row = candidates.FirstOrDefault(m => m.SenderAddress == "security-alert@example-bank.test" && m.AttachmentIconKey is not null)
            ?? candidates.FirstOrDefault()
            ?? main.Messages[Math.Min(1, main.Messages.Count - 1)];
        main.SetSelection([row]);
        Assert.True(main.OpenMessageWindow(row, reuseReadingWindow: false, activate: true));
        var viewModel = Assert.Single(main.MessageWindows);
        var window = new MessageWindow { Width = width, Height = height };
        try
        {
            window.Attach(viewModel, placement: null, cascadeIndex: 0);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            await viewModel.CurrentLoad;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(row.Subject, window.Title);
            ScreenshotTests.Save(window, $"message-window-{language}-{theme.ToLowerInvariant()}-{width}x{height}");
        }
        finally
        {
            window.Close();
            main.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("Light", false, 1200, 720)]
    [InlineData("Dark", false, 1200, 720)]
    [InlineData("Light", false, 660, 420)]
    [InlineData("Light", true, 1200, 720)]
    [InlineData("Dark", true, 1200, 720)]
    public async Task Main_window_account_bands_and_folder_groups(string theme, bool tabs, int width, int height)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope("en", theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var main = environment.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync(Ct);
        main.IsDarkTheme = theme == "Dark";
        var window = new MainWindow { Width = width, Height = height };
        window.Attach(main, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
        window.Width = width;
        window.Height = height;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        if (tabs)
        {
            main.NavigationLayout = NavigationLayout.Tabs;
        }

        var node = main.Navigation.OfType<AccountNodeViewModel>().First(n => n.SupportsFolderOptions && n.Settings.IsEnabled);
        await node.ToggleGroupByFolderCommand.ExecuteAsync(null);
        main.SelectedNode = node;
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();
        }

        // The bar above the preview needs a selected message.
        window.FindControl<DataGrid>("MessageGrid")!.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"main-bands-{(tabs ? "tabs" : "tree")}-{theme.ToLowerInvariant()}-{width}x{height}");
        main.SelectedNode = main.Navigation[0];
        await main.ToggleGroupAllByAccountCommand.ExecuteAsync(null);
        await main.ToggleGroupAllByFolderCommand.ExecuteAsync(null);
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();
        }

        // The first messages are listed below an account heading and a folder heading.
        Assert.True(window.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Count(h => h.IsVisible) >= 2);
        ScreenshotTests.Save(window, $"main-all-grouped-{(tabs ? "tabs" : "tree")}-{theme.ToLowerInvariant()}-{width}x{height}");
        window.CloseForExit();
        main.Dispose();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Light")]
    [InlineData("en", "Dark")]
    public async Task Settings_reading_section(string language, string theme)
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
        viewModel.SelectedOpenMode = viewModel.OpenModeOptions.Single(o => o.Value == MessageOpenMode.SingleClickOpensWindow);
        var window = new SettingsWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("ReadingCard")!.BringIntoView();
        ScreenshotTests.Save(window, $"settings-reading-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("cs", "Light")]
    [InlineData("en", "Dark")]
    public async Task Accounts_view_and_folder_cards(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var accounts = environment.Services.GetRequiredService<IAccountService>();
        var imap = await accounts.AddAsync(
            new AccountSettings
            {
                Id = AccountId.New(),
                DisplayName = language == "cs" ? "Pracovní IMAP" : "Work IMAP",
                Protocol = MailProtocol.Imap,
                AccessMode = AccessMode.Manage,
                IsEnabled = false,
                Server = new ServerEndpoint("imap.example.org", 993, TransportSecurity.ImplicitTls),
                Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
                MonitorAllFolders = true,
                AllFolders = new AllFoldersMonitoringOptions { IncludeSent = true },
                View = new AccountViewSettings { FolderDisplay = FolderDisplayMode.Flat, ReadFilter = ReadStateFilter.UnreadOnly, FlaggedOnly = true },
            },
            Ct);
        var viewModel = environment.Services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow { Height = 760 };
        window.Attach(viewModel);
        window.Show();
        await window.SelectAccountAsync(imap.Id);
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("ViewCard")!.BringIntoView();
        ScreenshotTests.Save(window, $"accounts-view-card-{language}-{theme.ToLowerInvariant()}");

        Assert.NotNull(window.FindControl<CheckBox>("MonitorAllFoldersBox"));
        window.FindControl<Border>("FoldersCard")!.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"accounts-folder-card-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark", 1280, 720)]
    [InlineData("cs", "Light", 1280, 720)]
    public async Task Main_window_flat_account_view(string language, string theme, int width, int height)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var services = environment.Services;
        var accounts = services.GetRequiredService<IAccountService>();
        var account = (await accounts.GetAccountsAsync(Ct)).First(a => a.IsEnabled);
        await accounts.UpdateAsync(
            account with
            {
                MonitorAllFolders = true,
                View = new AccountViewSettings { FolderDisplay = FolderDisplayMode.Flat },
            },
            Ct);

        // Move two messages to the archive so the Folder column shows more than one folder.
        var cache = services.GetRequiredService<IMailboxCache>();
        var cached = await cache.QueryAsync(new MessageQuery { Accounts = [account.Id], Limit = 2 }, Ct);
        await services.GetRequiredService<IMessageOperationService>().ExecuteAsync(
            new MessageOperationRequest
            {
                OperationId = Guid.NewGuid(),
                AccountId = account.Id,
                Kind = MessageOperationKind.Archive,
                Messages = [.. cached.Select(m => m.Summary.Key)],
            },
            Ct);
        await services.GetRequiredService<ISyncCoordinator>().RefreshAsync(account.Id, Ct);

        var viewModel = services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = width, Height = height };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var node = viewModel.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == account.Id);
            viewModel.SelectedNode = node;
            for (var attempt = 0; attempt < 60 && !viewModel.Messages.Any(m => m.FolderName.Length > 0 && m.FolderId == "archive"); attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await viewModel.LastReload;
                await Task.Delay(50, Ct);
            }

            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.ShowFolderColumn);
            Assert.True(window.IsFolderColumnAutoShown);
            ScreenshotTests.Save(window, $"main-flat-{language}-{theme.ToLowerInvariant()}-{width}x{height}");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }
}
