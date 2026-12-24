using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace MailMonitor.Desktop.Composition;

/// <summary>Everything <c>Main</c> prepared before Avalonia started.</summary>
internal sealed record AppStartupContext(
    StartupOptions Options,
    Infrastructure.Paths.AppPaths Paths,
    Serilog.ILogger FileLogger,
    ILoggerFactory LoggerFactory,
    SingleInstanceGuard InstanceGuard);

/// <summary>
/// Composition root and application lifecycle: builds the host, loads the configuration, initializes
/// the cache, starts background monitoring, owns the windows and the tray icon, and shuts everything
/// down in order (layout saved, host stopped with a timeout, providers disposed).
/// </summary>
internal sealed partial class DesktopShell : IWindowNavigator, INewMailPopupActions, IDisposable
{
    internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

    private readonly Avalonia.Application _application;
    private readonly IClassicDesktopStyleApplicationLifetime _lifetime;
    private readonly AppStartupContext _context;
    private readonly ThemeManager _theme;
    private readonly Microsoft.Extensions.Logging.ILogger _logger;

    private IHost? _host;
    private bool _hostStarted;
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainViewModel;
    private NewMailPopupController? _newMailPopup;
    private TrayIcon? _trayIcon;
    private readonly TrayClickToggle _trayClick = new(TimeProvider.System);
    private (string Text, TrayBadgeKind Kind, bool Paused)? _trayIconState;
    private NativeMenuItem? _trayPauseItem;
    private NativeMenuItem? _trayDeleteMarkedItem;
    private SettingsWindow? _settingsWindow;
    private AccountsWindow? _accountsWindow;
    private RulesWindow? _rulesWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private AboutWindow? _aboutWindow;
    private readonly List<MessageWindow> _messageWindows = [];
    private GeneralSettings _general = new();
    private bool _shuttingDown;

    public DesktopShell(Avalonia.Application application, IClassicDesktopStyleApplicationLifetime lifetime, AppStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(context);
        _application = application;
        _lifetime = lifetime;
        _context = context;
        _theme = new ThemeManager(application);
        _logger = context.LoggerFactory.CreateLogger<DesktopShell>();
    }

    /// <summary>Runs the startup sequence on the UI thread. Never throws; failures end in an error window.</summary>
    public async Task StartAsync()
    {
        try
        {
            await StartCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogStartupFailed(_logger, ex);
            await ShowFatalErrorAsync(Strings.Startup_FailedTitle, Strings.Startup_FailedMessage, exitCode: 1).ConfigureAwait(true);
        }
    }

    private async Task StartCoreAsync()
    {
        var options = _context.Options;
        var paths = _context.Paths;
        _host = BuildHost(paths, options);
        var services = _host.Services;

        AppConfiguration configuration;
        try
        {
            configuration = await services.GetRequiredService<IConfigurationStore>().LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (UnsupportedConfigurationVersionException ex)
        {
            // Never overwrite a configuration written by a newer version.
            LogUnsupportedConfiguration(_logger, ex.FoundVersion, ex.SupportedVersion);
            await ShowFatalErrorAsync(
                Strings.Startup_ConfigTooNewTitle,
                UiCulture.Format(Strings.Startup_ConfigTooNewMessage, ex.FoundVersion, ex.SupportedVersion, paths.ConfigFilePath),
                exitCode: 3).ConfigureAwait(true);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogConfigurationUnreadable(_logger, ex.GetType().Name);
            await ShowFatalErrorAsync(
                Strings.Startup_ConfigUnreadableTitle,
                UiCulture.Format(Strings.Startup_ConfigUnreadableMessage, paths.ConfigFilePath),
                exitCode: 3).ConfigureAwait(true);
            return;
        }

        _general = configuration.General;
        UiCulture.Apply(UiCulture.Resolve(_general.Language, CultureInfo.CurrentUICulture));
        _theme.Apply(_general);
        ApplyLocalizedAuthenticationTexts(services);

        // Includes the user's advanced OAuth registrations (with their client secrets from the secret store).
        await services.GetRequiredService<OAuthRegistrationStore>().ReloadRegistryAsync(configuration, CancellationToken.None).ConfigureAwait(true);

        // Microsoft.Data.Sqlite completes its async methods synchronously; the integrity check and any
        // migration (proportional to the database size) must not block the UI thread.
        var cache = services.GetRequiredService<IMailboxCache>();
        await Task.Run(() => cache.InitializeAsync(CancellationToken.None)).ConfigureAwait(true);

        if (options.Demo)
        {
            var created = await DemoAccountSeeder.SeedIfEmptyAsync(services.GetRequiredService<IAccountService>(), CancellationToken.None)
                .ConfigureAwait(true);
            LogDemoSeeded(_logger, created);
            if (created > 0)
            {
                // Example rules only together with freshly created demo accounts, never in an existing configuration.
                var rules = await services.GetRequiredService<ConfigurationUpdater>()
                    .UpdateRulesAsync(c => c.Rules.Count == 0 ? DemoRules.Create() : c.Rules, CancellationToken.None).ConfigureAwait(true);
                LogDemoRulesSeeded(_logger, rules.Count);
            }
        }

        await _host.StartAsync(CancellationToken.None).ConfigureAwait(true);
        _hostStarted = true;
        await LogStartupInfoAsync(cache).ConfigureAwait(true);
        _ = CleanupCacheAsync(cache, _general.CacheRetentionDays);

        var configurationUpdater = services.GetRequiredService<ConfigurationUpdater>();
        configurationUpdater.GeneralSettingsSaved += (_, saved) => Dispatcher.UIThread.Post(() =>
        {
            _general = saved;
            _newMailPopup?.ApplySettings(saved);
        });

        var viewModel = services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(CancellationToken.None).ConfigureAwait(true);
        _mainViewModel = viewModel;

        var window = new MainWindow { Icon = AppIconFactory.CreateIcon() };
        window.Attach(
            viewModel,
            hideOnClose: () => _trayIcon is not null && _general.CloseToTray,
            hideOnMinimize: () => _trayIcon is not null && _general.MinimizeToTray,
            requestExit: RequestExit);
        services.GetRequiredService<InAppNotificationService>().Attach(window.CreateNotificationManager());
        _mainWindow = window;
        _lifetime.MainWindow = window;

        SetupTray(viewModel, services.GetRequiredService<IPlatformInfo>());
        _newMailPopup = services.GetRequiredService<NewMailPopupController>();
        _newMailPopup.Attach(this);
        viewModel.AccountContentRemoved += (_, accountId) => _newMailPopup.RemoveAccount(accountId);
        viewModel.NewMailAcknowledged += (_, _) => _newMailPopup.DropHeld();
        if (_general.StartWithOperatingSystem)
        {
            _ = RepairAutoStartAsync(services.GetRequiredService<IAutoStartService>());
        }

        _context.InstanceGuard.ActivationRequested += (_, _) => Dispatcher.UIThread.Post(ShowMainWindow);
        _lifetime.ShutdownRequested += OnShutdownRequested;

        var startHidden = options.StartMinimized || _general.StartMinimized;
        if (startHidden && _trayIcon is not null)
        {
            LogStartedInTray(_logger);
            return;
        }

        if (startHidden)
        {
            window.WindowState = WindowState.Minimized;
        }

        window.Show();
    }

    private IHost BuildHost(Infrastructure.Paths.AppPaths paths, StartupOptions options)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = paths.ProductName,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(options.LogLevel);

        // The redacting Serilog file sink is the only provider. No Debug/Console provider is added, not
        // even in debug builds: those write unredacted text (OutputDebugString is readable by any
        // process in the session), and every log line must pass through SensitiveDataRedactor.
        builder.Logging.AddSerilog(_context.FileLogger, dispose: false);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = ShutdownTimeout);
        builder.Services.AddMailMonitorDesktop(paths);

        var dialogs = new AvaloniaDialogService(ActiveOwnerWindow);
        builder.Services.AddSingleton<IDialogService>(dialogs);
        builder.Services.AddSingleton<IClipboardService>(dialogs);
        builder.Services.AddSingleton<IWindowNavigator>(this);
        builder.Services.AddSingleton(_theme);
        return builder.Build();
    }

    /// <summary>
    /// The Google sign-in's static "you can close this tab" page is shown in the user's language. The options object is a
    /// singleton read at sign-in time, so setting it after the language is known is enough.
    /// </summary>
    private static void ApplyLocalizedAuthenticationTexts(IServiceProvider services)
    {
        if (services.GetService<Authentication.Google.GoogleOAuthOptions>() is { } googleOptions)
        {
            googleOptions.CallbackPageTitle = Strings.OAuth_CallbackPage_Title;
            googleOptions.CallbackPageMessage = Strings.OAuth_CallbackPage_Message;
        }
    }

    private Window? ActiveOwnerWindow()
    {
        // Any active window first (the account wizard, the import and OAuth registration windows are modal dialogs). The
        // new-mail popup closes itself, so it never owns a dialog.
        if (_lifetime.Windows.FirstOrDefault(w => w is { IsActive: true, IsVisible: true } and not NewMailPopupWindow) is { } active)
        {
            return active;
        }

        Window?[] candidates = [_settingsWindow, _accountsWindow, _rulesWindow, _diagnosticsWindow, _aboutWindow, .. _messageWindows];
        return candidates.FirstOrDefault(w => w is { IsActive: true, IsVisible: true })
            ?? (_mainWindow is { IsVisible: true } ? _mainWindow : candidates.FirstOrDefault(w => w is { IsVisible: true }));
    }

    private async Task LogStartupInfoAsync(IMailboxCache cache)
    {
        var sqlite = "?";
        try
        {
            sqlite = (await Task.Run(() => cache.GetStatisticsAsync(CancellationToken.None)).ConfigureAwait(true)).SqliteVersion;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogStatisticsFailed(_logger, ex.GetType().Name);
        }

        LogStartupInfo(
            _logger,
            _context.Paths.ProductName,
            ProductInfo.Version,
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture,
            RuntimeInformation.FrameworkDescription,
            ProductInfo.AvaloniaVersion,
            sqlite,
            _context.Paths.IsPortable,
            _context.Options.LogLevel,
            CultureInfo.CurrentUICulture.Name);
        if (_context.Options.IgnoredArgumentCount > 0)
        {
            LogIgnoredArguments(_logger, _context.Options.IgnoredArgumentCount);
        }
    }

    private async Task CleanupCacheAsync(IMailboxCache cache, int retentionDays)
    {
        try
        {
            var removed = await Task.Run(() => cache.CleanupAsync(TimeSpan.FromDays(Math.Max(1, retentionDays)), CancellationToken.None))
                .ConfigureAwait(false);
            LogCacheCleanup(_logger, removed, retentionDays);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCacheCleanupFailed(_logger, ex.GetType().Name);
        }
    }

    /// <summary>Repairs an autostart entry whose executable is gone (application moved). A failure only costs the repair.</summary>
    private async Task RepairAutoStartAsync(IAutoStartService autoStart)
    {
        try
        {
            await autoStart.RepairAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAutoStartRepairFailed(_logger, ex.GetType().Name);
        }
    }

    // ----- INewMailPopupActions ----------------------------------------------------------------

    async Task INewMailPopupActions.ShowMessageAsync(Core.Messages.MessageKey key, IReadOnlyList<Core.Messages.MessageKey> announced)
    {
        // First, while Windows still allows the click on the popup to bring the application to the front.
        ShowMainWindow();
        if (_mainViewModel is not { } viewModel)
        {
            return;
        }

        try
        {
            // False when it was deleted or moved meanwhile: the list shows what is there now.
            await viewModel.RevealMessageAsync(key, announced, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogWindowFailed(_logger, ex.GetType().Name);
        }
    }

    void INewMailPopupActions.OpenMainWindow() => ShowMainWindow();

    Task INewMailPopupActions.MarkAllSeenAsync() => _mainViewModel?.MarkAllSeenCommand.ExecuteAsync(null) ?? Task.CompletedTask;

    Task<IReadOnlyCollection<Core.Messages.MessageKey>> INewMailPopupActions.GetHandledAsync(IReadOnlyList<Core.Messages.MessageKey> keys) =>
        _mainViewModel?.GetHandledAsync(keys, CancellationToken.None) ?? Task.FromResult<IReadOnlyCollection<Core.Messages.MessageKey>>([]);

    // ----- Tray ------------------------------------------------------------------------------

    private void SetupTray(MainWindowViewModel viewModel, IPlatformInfo platform)
    {
        if (!platform.SupportsTrayIcon)
        {
            LogTrayUnsupported(_logger);
            return;
        }

        try
        {
            var open = new NativeMenuItem(Strings.Tray_Open);
            open.Click += (_, _) => ShowMainWindow();
            var refresh = new NativeMenuItem(Strings.Tray_RefreshAll) { Command = viewModel.RefreshAllCommand };
            var markSeen = new NativeMenuItem(Strings.Tray_MarkAllSeen) { Command = viewModel.MarkAllSeenCommand };

            // Enabled while messages are marked for deletion; the text carries the count.
            _trayDeleteMarkedItem = new NativeMenuItem(viewModel.DeleteMarkedText) { Command = viewModel.DeleteMarkedCommand };
            _trayPauseItem = new NativeMenuItem(viewModel.PauseMenuText) { Command = viewModel.TogglePauseCommand };
            var exit = new NativeMenuItem(Strings.Tray_Exit);
            exit.Click += (_, _) => RequestExit();

            var menu = new NativeMenu();
            menu.Items.Add(open);
            menu.Items.Add(refresh);
            menu.Items.Add(markSeen);
            menu.Items.Add(_trayDeleteMarkedItem);
            menu.Items.Add(_trayPauseItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);

            _trayIcon = new TrayIcon
            {
                Icon = TrayIconImage(viewModel),
                Menu = menu,
                ToolTipText = TrayToolTip(viewModel),
                IsVisible = true,
            };
            _trayIcon.Clicked += (_, _) => OnTrayIconClicked();
            TrayIcon.SetIcons(_application, [_trayIcon]);
            viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Without a tray icon, closing the window exits instead of hiding it.
            LogTrayFailed(_logger, ex.GetType().Name);
            _trayIcon = null;
        }
    }

    /// <summary>A click shows the main window; when it is already in view, a click puts it back into the tray.</summary>
    private void OnTrayIconClicked()
    {
        if (_mainWindow is not { } window || _shuttingDown)
        {
            return;
        }

        var action = _trayClick.OnClick(
            isOpen: window.IsVisible && window.WindowState != WindowState.Minimized,
            hasOwnedWindows: window.OwnedWindows.Any(w => w.IsVisible),
            isCovered: () => OperatingSystem.IsWindows()
                ? WindowCoverage.IsCoveredByAnotherProgram(window.TryGetPlatformHandle()?.Handle ?? 0)
                : !window.IsActive);
        switch (action)
        {
            case TrayClickAction.Show:
                ShowMainWindow();
                break;
            case TrayClickAction.Hide:
                window.HideToTray();
                break;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_trayIcon is null || sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        // The counts are applied together and AccountCounts is replaced last, so one update per refresh suffices.
        if (e.PropertyName is nameof(MainWindowViewModel.AccountCounts) or nameof(MainWindowViewModel.IsPaused)
            or nameof(MainWindowViewModel.TrayCountMode))
        {
            _trayIcon.ToolTipText = TrayToolTip(viewModel);
            UpdateTrayIcon(viewModel);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.DeleteMarkedText) && _trayDeleteMarkedItem is not null)
        {
            _trayDeleteMarkedItem.Header = viewModel.DeleteMarkedText;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsPaused))
        {
            if (_trayPauseItem is not null)
            {
                _trayPauseItem.Header = viewModel.PauseMenuText;
            }
        }
    }

    /// <summary>
    /// Tray icon variant: paused badge and the number badge chosen by Settings > Notifications (new, unread or none). The
    /// icon is rendered again only when the shown number, its colour or the paused state changed.
    /// </summary>
    private WindowIcon TrayIconImage(MainWindowViewModel viewModel)
    {
        var badge = TrayIndicator.Badge(viewModel.TrayCountMode, viewModel.TotalNew, viewModel.TotalUnread);
        _trayIconState = (badge.Text, badge.Kind, viewModel.IsPaused);
        return AppIconFactory.CreateTrayIcon(viewModel.IsPaused, badge);
    }

    private void UpdateTrayIcon(MainWindowViewModel viewModel)
    {
        var badge = TrayIndicator.Badge(viewModel.TrayCountMode, viewModel.TotalNew, viewModel.TotalUnread);
        if (_trayIcon is null || _trayIconState == (badge.Text, badge.Kind, viewModel.IsPaused))
        {
            return;
        }

        _trayIcon.Icon = TrayIconImage(viewModel);
    }

    private string TrayToolTip(MainWindowViewModel viewModel) =>
        TrayIndicator.ToolTip(_context.Paths.ProductName, viewModel.TotalNew, viewModel.TotalUnread, viewModel.AccountCounts, viewModel.IsPaused);

    // ----- IWindowNavigator ------------------------------------------------------------------

    public void ShowMainWindow() => _mainWindow?.ShowAndActivate();

    public async Task ShowSettingsAsync()
    {
        if (_settingsWindow is { } open)
        {
            ShowOwned(open);
            return;
        }

        var services = RequireServices();
        var oauthRegistrations = services.GetRequiredService<IOAuthRegistrationsLauncher>();
        var updater = services.GetRequiredService<ConfigurationUpdater>();
        var viewModel = new SettingsViewModel(
            updater,
            services.GetRequiredService<ISyncCoordinator>(),
            _theme.Apply,
            services.GetRequiredService<ILogger<SettingsViewModel>>(),
            () => oauthRegistrations.ShowAsync(CancellationToken.None),
            services.GetRequiredService<IDialogService>(),
            () => ShowRulesAsync(),
            services.GetRequiredService<IAutoStartService>(),
            services.GetRequiredService<INotificationTester>(),
            services.GetRequiredService<ISystemDoNotDisturb>());
        await RunWindowActionAsync(async () =>
        {
            await viewModel.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            var window = new SettingsWindow { Icon = _mainWindow?.Icon };
            window.Attach(viewModel);

            // View > Account tabs saves the layout while this non-modal window may be open; keep the window in step so its
            // Save does not write a stale layout back.
            EventHandler<GeneralSettings> onSaved = (_, saved) => Dispatcher.UIThread.Post(() => viewModel.OnGeneralSettingsSavedElsewhere(saved));
            updater.GeneralSettingsSaved += onSaved;
            window.Closed += (_, _) =>
            {
                updater.GeneralSettingsSaved -= onSaved;
                _settingsWindow = null;
            };
            _settingsWindow = window;
            ShowOwned(window);
        }).ConfigureAwait(true);
    }

    public async Task ShowAccountsAsync()
    {
        if (_accountsWindow is { } open)
        {
            ShowOwned(open);
            return;
        }

        var viewModel = RequireServices().GetRequiredService<AccountsViewModel>();
        await RunWindowActionAsync(async () =>
        {
            await viewModel.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            var window = new AccountsWindow { Icon = _mainWindow?.Icon };
            window.Attach(viewModel);
            window.Closed += (_, _) => _accountsWindow = null;
            _accountsWindow = window;
            ShowOwned(window);
        }).ConfigureAwait(true);
    }

    public async Task ShowRulesAsync(RuleSeed? seed = null)
    {
        if (_rulesWindow is { } open)
        {
            ShowOwned(open);
            if (seed is not null && open.DataContext is RulesViewModel existing)
            {
                await existing.StartNewRuleAsync(seed).ConfigureAwait(true);
            }

            return;
        }

        var viewModel = RequireServices().GetRequiredService<RulesViewModel>();
        await RunWindowActionAsync(async () =>
        {
            await viewModel.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            if (seed is not null)
            {
                await viewModel.StartNewRuleAsync(seed).ConfigureAwait(true);
            }

            var window = new RulesWindow { Icon = _mainWindow?.Icon };
            window.Attach(viewModel);
            window.Closed += (_, _) => _rulesWindow = null;
            _rulesWindow = window;
            ShowOwned(window);
        }).ConfigureAwait(true);
    }

    public async Task ShowDiagnosticsAsync()
    {
        if (_diagnosticsWindow is { } open)
        {
            ShowOwned(open);
            return;
        }

        var viewModel = RequireServices().GetRequiredService<DiagnosticsViewModel>();
        await RunWindowActionAsync(async () =>
        {
            await viewModel.RefreshAsync().ConfigureAwait(true);
            var window = new DiagnosticsWindow { Icon = _mainWindow?.Icon };
            window.Attach(viewModel);
            window.Closed += (_, _) => _diagnosticsWindow = null;
            _diagnosticsWindow = window;
            ShowOwned(window);
        }).ConfigureAwait(true);
    }

    public async Task ShowAboutAsync()
    {
        if (_aboutWindow is { } open)
        {
            ShowOwned(open);
            return;
        }

        var viewModel = RequireServices().GetRequiredService<AboutViewModel>();
        await RunWindowActionAsync(() =>
        {
            var window = new AboutWindow { Icon = _mainWindow?.Icon };
            window.Attach(viewModel);
            window.Closed += (_, _) => _aboutWindow = null;
            _aboutWindow = window;
            ShowOwned(window);
            return Task.CompletedTask;
        }).ConfigureAwait(true);
    }

    public async Task ShowAccountSettingsAsync(Core.Accounts.AccountId accountId)
    {
        await ShowAccountsAsync().ConfigureAwait(true);
        if (_accountsWindow is { } window)
        {
            await window.SelectAccountAsync(accountId).ConfigureAwait(true);
        }
    }

    public void ShowMessageWindow(MessageWindowViewModel viewModel, bool activate)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var window = new MessageWindow { Icon = _mainWindow?.Icon, ShowActivated = activate };
        window.Attach(viewModel, _mainViewModel?.MessageWindowPlacement, _messageWindows.Count);
        window.Closed += (_, _) => _messageWindows.Remove(window);
        _messageWindows.Add(window);

        // Not owned by the main window: a message window stays usable (and is not minimized with the main window or
        // hidden with it in the tray).
        if (window.WindowStartupLocation == WindowStartupLocation.CenterOwner)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        window.Show();
    }

    public void RequestExit()
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        _ = ShutdownAsync();
    }

    /// <summary>Releases the tray icon if the process exits without the orderly shutdown.</summary>
    public void Dispose() => DisposeTrayIcon();

    private void DisposeTrayIcon()
    {
        if (_trayIcon is { } trayIcon)
        {
            _trayIcon = null;
            trayIcon.IsVisible = false;
            trayIcon.Dispose();
        }
    }

    private IServiceProvider RequireServices() =>
        _host?.Services ?? throw new InvalidOperationException("The application has not been started.");

    private void ShowOwned(Window window)
    {
        // Also brings back a window that was hidden with the main window.
        if (_mainWindow is { } owner)
        {
            owner.ShowOwned(window);
            return;
        }

        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
    }

    private async Task RunWindowActionAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogWindowFailed(_logger, ex.GetType().Name);
            _host?.Services.GetService<IUserNotifier>()?.ShowError(Strings.Notify_ErrorTitle, Strings.Notify_WindowFailed);
        }
    }

    // ----- Shutdown --------------------------------------------------------------------------

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_shuttingDown)
        {
            return;
        }

        // OS logoff or Cmd+Q: run the orderly shutdown, which calls Shutdown itself at the end.
        e.Cancel = true;
        RequestExit();
    }

    private async Task ShutdownAsync()
    {
        LogShutdownStarted(_logger);
        try
        {
            _newMailPopup?.Shutdown();

            // Message windows first: closing them records their placement, which the layout save below includes.
            foreach (var messageWindow in _messageWindows.ToList())
            {
                messageWindow.Close();
            }

            if (_mainWindow is { ViewModel: { } viewModel } window)
            {
                try
                {
                    await viewModel.SaveUiPreferencesAsync(window.CaptureUiPreferences(viewModel.InitialUiPreferences), CancellationToken.None)
                        .ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogLayoutSaveFailed(_logger, ex.GetType().Name);
                }
            }

            _settingsWindow?.Close();
            _accountsWindow?.Close();
            _rulesWindow?.Close();
            _diagnosticsWindow?.Close();
            _aboutWindow?.Close();
            _mainWindow?.CloseForExit();
            DisposeTrayIcon();

            await StopHostAsync().ConfigureAwait(true);
            LogShutdownCompleted(_logger);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdownFailed(_logger, ex);
        }
        finally
        {
            _lifetime.Shutdown(0);
        }
    }

    private async Task StopHostAsync()
    {
        _mainViewModel?.Dispose();
        _mainViewModel = null;
        if (_host is not { } host)
        {
            return;
        }

        if (_hostStarted)
        {
            using var timeout = new CancellationTokenSource(ShutdownTimeout);
            try
            {
                await host.StopAsync(timeout.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                LogStopTimedOut(_logger, ShutdownTimeout.TotalSeconds);
            }
        }

        // Disposing the container disposes the provider registry (and with it every provider),
        // the SQLite cache and the secret store.
        if (host is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(true);
        }
        else
        {
            host.Dispose();
        }

        _host = null;
    }

    private async Task ShowFatalErrorAsync(string title, string message, int exitCode)
    {
        _shuttingDown = true;
        try
        {
            await StopHostAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdownFailed(_logger, ex);
        }

        ShowFatalErrorDialog(_lifetime, title, message, exitCode);
    }

    /// <summary>Shows a stand-alone error window; closing it shuts the application down with <paramref name="exitCode"/>.</summary>
    internal static void ShowFatalErrorDialog(IClassicDesktopStyleApplicationLifetime lifetime, string title, string message, int exitCode)
    {
        var dialog = MessageDialog.CreateInformation(title, message, Strings.Common_Close);
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowInTaskbar = true;
        dialog.Icon = AppIconFactory.CreateIcon();
        dialog.Closed += (_, _) => lifetime.Shutdown(exitCode);
        dialog.Show();
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Started {Product} {Version} on {OperatingSystem} ({Architecture}); runtime {Runtime}; Avalonia {Avalonia}; SQLite {Sqlite}; portable {Portable}; log level {LogLevel}; UI culture {Culture}")]
    private static partial void LogStartupInfo(
        Microsoft.Extensions.Logging.ILogger logger,
        string product,
        string version,
        string operatingSystem,
        Architecture architecture,
        string runtime,
        string avalonia,
        string sqlite,
        bool portable,
        LogLevel logLevel,
        string culture);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} unknown command-line argument(s) were ignored")]
    private static partial void LogIgnoredArguments(Microsoft.Extensions.Logging.ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Startup failed")]
    private static partial void LogStartupFailed(Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The configuration has schema version {Found}, newer than the supported {Supported}; it was left unchanged")]
    private static partial void LogUnsupportedConfiguration(Microsoft.Extensions.Logging.ILogger logger, int found, int supported);

    [LoggerMessage(Level = LogLevel.Error, Message = "The configuration could not be loaded ({ErrorType}); it was left unchanged")]
    private static partial void LogConfigurationUnreadable(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo mode: {Count} demo account(s) created")]
    private static partial void LogDemoSeeded(Microsoft.Extensions.Logging.ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo mode: the configuration has {Count} rule(s) after seeding the example rules")]
    private static partial void LogDemoRulesSeeded(Microsoft.Extensions.Logging.ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading cache statistics at startup failed ({ErrorType})")]
    private static partial void LogStatisticsFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cache cleanup removed {Count} message(s) older than {Days} day(s)")]
    private static partial void LogCacheCleanup(Microsoft.Extensions.Logging.ILogger logger, int count, int days);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache cleanup failed ({ErrorType})")]
    private static partial void LogCacheCleanupFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tray icon not supported on this platform; closing the window exits the application")]
    private static partial void LogTrayUnsupported(Microsoft.Extensions.Logging.ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Creating the tray icon failed ({ErrorType}); continuing without it")]
    private static partial void LogTrayFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started minimized to the tray")]
    private static partial void LogStartedInTray(Microsoft.Extensions.Logging.ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening a window failed ({ErrorType})")]
    private static partial void LogWindowFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Repairing the autostart entry failed ({ErrorType})")]
    private static partial void LogAutoStartRepairFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown started")]
    private static partial void LogShutdownStarted(Microsoft.Extensions.Logging.ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown completed")]
    private static partial void LogShutdownCompleted(Microsoft.Extensions.Logging.ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Shutdown did not complete cleanly")]
    private static partial void LogShutdownFailed(Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving the window layout failed ({ErrorType})")]
    private static partial void LogLayoutSaveFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background services did not stop within {Seconds} s")]
    private static partial void LogStopTimedOut(Microsoft.Extensions.Logging.ILogger logger, double seconds);
}
