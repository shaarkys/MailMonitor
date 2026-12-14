using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Pages of the account wizard in their order.</summary>
internal enum WizardPage
{
    Address = 0,
    Results = 1,
    Settings = 2,
    Test = 3,
    Folders = 4,
    Finish = 5,

    /// <summary>OAuth sign-in (Microsoft, Google advanced); replaces the settings page of the password route.</summary>
    SignIn = 6,
}

/// <summary>
/// The "add account" wizard (IMAP and POP3 with password or app password). Nothing is persisted before the user
/// presses Finish: discovery only proposes settings, the connection test runs on a throw-away provider with the
/// password held in memory (<see cref="IConnectionTester"/>), and Finish adds the account (disabled), stores the
/// password through <see cref="IAccountService.SetPasswordAsync"/> and only then enables it. If storing the password
/// fails, the account is removed again.
/// <para>
/// OAuth route (Microsoft; Google IMAP/POP only in advanced mode, ADR 0007): the sign-in page shows the registration in
/// use and the hosts that receive the sign-in request and the tokens, runs the interactive sign-in through
/// <see cref="IOAuthSignInService"/>, binds the returned provider identity (refusing one already bound to another
/// account), tests the connection with a token and saves the account on Finish. Without a client ID the wizard says so
/// and links to the advanced OAuth registrations instead.
/// </para>
/// </summary>
internal sealed partial class AccountWizardViewModel : ObservableObject, IDisposable
{
    public const int MaxPollMinutes = 24 * 60;
    public const int DefaultPollMinutes = 5;
    public const int MaxNameLength = 100;
    public const int MaxPasswordLength = 1024;

    private readonly IAccountService _accounts;
    private readonly IAccountDiscoveryService _discovery;
    private readonly IProviderPresetCatalog _presets;
    private bool _applyingCandidate;
    private readonly IOAuthProviderRegistry _oauthRegistry;
    private readonly IConnectionTester _tester;
    private readonly ISecretStore _secretStore;
    private readonly IExternalLauncher _launcher;
    private readonly IDialogService _dialogs;
    private readonly IOAuthSignInService? _oauth;
    private readonly IOAuthRegistrationsLauncher? _oauthSettings;
    private readonly ILogger _logger;
    private OAuthProviderFamily? _oauthFamily;
    private bool _isOAuthFlow;
    private bool _applyingOAuthProtocol;
    private OAuthSignInState? _signIn;

    private CancellationTokenSource? _work;
    private AccountDiscoveryResult? _discoveryResult;
    private string? _presetId;
    private string? _helpUrl;
    private ConnectionTestOutcome? _lastTest;
    private AccountSettings? _testedSettings;
    private bool _disposed;

    public AccountWizardViewModel(
        IAccountService accounts,
        IAccountDiscoveryService discovery,
        IProviderPresetCatalog presets,
        IOAuthProviderRegistry oauthRegistry,
        IConnectionTester tester,
        ISecretStore secretStore,
        IExternalLauncher launcher,
        IDialogService dialogs,
        ILogger<AccountWizardViewModel> logger,
        IOAuthSignInService? oauth = null,
        IOAuthRegistrationsLauncher? oauthSettings = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(presets);
        ArgumentNullException.ThrowIfNull(oauthRegistry);
        ArgumentNullException.ThrowIfNull(tester);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(logger);
        _accounts = accounts;
        _discovery = discovery;
        _presets = presets;
        _oauthRegistry = oauthRegistry;
        _tester = tester;
        _secretStore = secretStore;
        _launcher = launcher;
        _dialogs = dialogs;
        _oauth = oauth;
        _oauthSettings = oauthSettings;
        _logger = logger;

        ProtocolOptions =
        [
            new Option<MailProtocol>(MailProtocol.Imap, DisplayFormat.Protocol(MailProtocol.Imap)),
            new Option<MailProtocol>(MailProtocol.Pop3, DisplayFormat.Protocol(MailProtocol.Pop3)),
        ];
        SecurityOptions =
        [
            new Option<TransportSecurity>(TransportSecurity.ImplicitTls, Strings.Security_ImplicitTls),
            new Option<TransportSecurity>(TransportSecurity.StartTlsRequired, Strings.Security_StartTls),
        ];
        AuthenticationOptions =
        [
            new Option<AuthenticationKind>(AuthenticationKind.Password, DisplayFormat.AuthenticationKind(AuthenticationKind.Password)),
            new Option<AuthenticationKind>(AuthenticationKind.AppPassword, DisplayFormat.AuthenticationKind(AuthenticationKind.AppPassword)),
        ];
        AccessModeOptions =
        [
            new Option<AccessMode>(AccessMode.ReadOnly, Strings.AccessMode_ReadOnly),
            new Option<AccessMode>(AccessMode.Manage, Strings.AccessMode_Manage),
        ];

        EmailAddress = string.Empty;
        DisplayName = string.Empty;
        Host = string.Empty;
        UserName = string.Empty;
        Password = string.Empty;
        AccountName = string.Empty;
        ErrorText = string.Empty;
        BusyText = string.Empty;
        SelectedProtocol = ProtocolOptions[0];
        SelectedSecurity = SecurityOptions[0];
        SelectedAuthentication = AuthenticationOptions[0];
        SelectedAccessMode = AccessModeOptions[0];
        Port = PortFor(MailProtocol.Imap, TransportSecurity.ImplicitTls);
        PollIntervalMinutes = DefaultPollMinutes;
        // No colour yet: before the Finish page the wizard picks the first palette colour no other account uses.
        SelectedColor = null;
        NotificationsEnabled = true;
        Page = WizardPage.Address;
    }

    /// <summary>Raised when the wizard is finished (true: the account was saved) or cancelled (false).</summary>
    public event EventHandler<bool>? CloseRequested;

    /// <summary>The account that was saved by <see cref="FinishCommand"/>; null until then.</summary>
    public AccountSettings? SavedAccount { get; private set; }

    public IReadOnlyList<Option<MailProtocol>> ProtocolOptions { get; }

    public IReadOnlyList<Option<TransportSecurity>> SecurityOptions { get; }

    public IReadOnlyList<Option<AuthenticationKind>> AuthenticationOptions { get; }

    public IReadOnlyList<Option<AccessMode>> AccessModeOptions { get; }

    public IReadOnlyList<ColorOption> Colors { get; } = AccountsViewModel.Palette;

    // ----- Page state -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddressPage), nameof(IsResultsPage), nameof(IsSettingsPage), nameof(IsTestPage),
        nameof(IsFoldersPage), nameof(IsFinishPage), nameof(IsSignInPage), nameof(PageTitle), nameof(PageSubtitle), nameof(StepText), nameof(NextText),
        nameof(CanGoBack), nameof(ShowPop3Warning))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    public partial WizardPage Page { get; set; }

    public bool IsAddressPage => Page == WizardPage.Address;

    public bool IsResultsPage => Page == WizardPage.Results;

    public bool IsSettingsPage => Page == WizardPage.Settings;

    public bool IsTestPage => Page == WizardPage.Test;

    public bool IsFoldersPage => Page == WizardPage.Folders;

    public bool IsFinishPage => Page == WizardPage.Finish;

    public bool IsSignInPage => Page == WizardPage.SignIn;

    /// <summary>The account signs in with OAuth (the sign-in page replaced the settings page).</summary>
    public bool IsOAuthFlow => _isOAuthFlow;

    public string PageTitle => Page switch
    {
        WizardPage.Address => Strings.Wizard_Address_Title,
        WizardPage.Results => Strings.Wizard_Results_Title,
        WizardPage.Settings => Strings.Wizard_Settings_Title,
        WizardPage.Test => Strings.Wizard_Test_Title,
        WizardPage.Folders => Strings.Wizard_Folders_Title,
        WizardPage.SignIn => Strings.Wizard_SignIn_Title,
        _ => Strings.Wizard_Finish_Title,
    };

    public string PageSubtitle => Page switch
    {
        WizardPage.Address => Strings.Wizard_Address_Subtitle,
        WizardPage.Results => Strings.Wizard_Results_Subtitle,
        WizardPage.Settings => Strings.Wizard_Settings_Subtitle,
        WizardPage.Test => Strings.Wizard_Test_Subtitle,
        WizardPage.Folders => Strings.Wizard_Folders_Subtitle,
        WizardPage.SignIn => Strings.Wizard_SignIn_Subtitle,
        _ => Strings.Wizard_Finish_Subtitle,
    };

    /// <summary>"Step 3 of 6" (the folder page is skipped for POP3, which then has five steps).</summary>
    public string StepText
    {
        get
        {
            var hasFolders = SelectedProtocol.Value == MailProtocol.Imap;
            var total = hasFolders ? 6 : 5;
            var index = Page == WizardPage.SignIn ? 3 : (int)Page + 1;
            if (!hasFolders && Page == WizardPage.Finish)
            {
                index = 5;
            }

            return UiCulture.Format(Strings.Wizard_Step, index, total);
        }
    }

    public string NextText => Page switch
    {
        WizardPage.Address => Strings.Wizard_FindSettings,
        WizardPage.Settings => Strings.Wizard_TestConnection,
        WizardPage.SignIn => _signIn is null ? Strings.Wizard_SignIn_Button : Strings.Wizard_TestConnection,
        WizardPage.Finish => Strings.Wizard_Finish,
        _ => Strings.Wizard_Next,
    };

    public bool CanGoBack => Page != WizardPage.Address && !IsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanEditAddress))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(CancelWorkCommand), nameof(ConfigureManuallyCommand),
        nameof(RetryTestCommand), nameof(FinishCommand), nameof(StartOAuthCommand), nameof(StartAdvancedOAuthCommand), nameof(OpenOAuthSettingsCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string BusyText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; }

    public bool HasError => ErrorText.Length > 0;

    // ----- Page 1: address ----------------------------------------------------------------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial string EmailAddress { get; set; }

    [ObservableProperty]
    public partial string DisplayName { get; set; }

    /// <summary>Opt-in: also ask the Mozilla ISPDB (sends the domain to a third party).</summary>
    [ObservableProperty]
    public partial bool AllowIspdb { get; set; }

    public bool CanEditAddress => !IsBusy;

    // ----- Page 2: results ----------------------------------------------------------------------

    public ObservableCollection<CandidateViewModel> Candidates { get; } = [];

    public ObservableCollection<string> DiscoveryLog { get; } = [];

    public ObservableCollection<string> Notes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHelpLink))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial CandidateViewModel? SelectedCandidate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecognizedProvider))]
    public partial string? RecognizedProviderName { get; set; }

    public bool HasRecognizedProvider => RecognizedProviderName is not null;

    [ObservableProperty]
    public partial string RecognizedMethodText { get; set; } = string.Empty;

    /// <summary>OAuth sign-in offered by the registry for this address ("Sign in with Microsoft").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOAuthOption))]
    public partial string? OAuthButtonText { get; set; }

    public bool HasOAuthOption => OAuthButtonText is not null;

    [ObservableProperty]
    public partial string OAuthExplanation { get; set; } = string.Empty;

    /// <summary>The standard sign-in can start: a registration with a client ID exists and sign-in is implemented.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOAuthCommand))]
    public partial bool CanStartOAuth { get; set; }

    /// <summary>"The sign-in page opens at login.microsoftonline.com." (authentication amendment: name the receiving host).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOAuthHostText))]
    public partial string OAuthHostText { get; set; } = string.Empty;

    public bool HasOAuthHostText => OAuthHostText.Length > 0;

    /// <summary>Gmail IMAP/POP with the user's own registration (advanced mode, full mailbox access).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAdvancedOAuth))]
    [NotifyCanExecuteChangedFor(nameof(StartAdvancedOAuthCommand))]
    public partial string? AdvancedOAuthButtonText { get; set; }

    public bool HasAdvancedOAuth => AdvancedOAuthButtonText is not null;

    /// <summary>No usable registration: link to "Advanced: use your own registration".</summary>
    [ObservableProperty]
    public partial bool ShowOAuthSettingsLink { get; set; }

    // ----- OAuth sign-in page -------------------------------------------------------------------

    public ObservableCollection<Option<MailProtocol>> OAuthProtocolOptions { get; } = [];

    [ObservableProperty]
    public partial Option<MailProtocol>? SelectedOAuthProtocol { get; set; }

    public ObservableCollection<OAuthChoice> RegistrationChoices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignInHostText), nameof(TokenHostsText), nameof(RegistrationText), nameof(ShowBroadScopeWarning), nameof(SignInModeText))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial OAuthChoice? SelectedRegistrationChoice { get; set; }

    public bool HasSeveralRegistrations => RegistrationChoices.Count > 1;

    [ObservableProperty]
    public partial string SignInProviderName { get; set; } = string.Empty;

    public string RegistrationText => SelectedRegistrationChoice?.Label ?? string.Empty;

    public string SignInModeText => SelectedRegistrationChoice?.Mode == OAuthConfigurationMode.Advanced
        ? Strings.Wizard_SignIn_ModeAdvanced
        : Strings.Wizard_SignIn_ModeStandard;

    /// <summary>Host that receives the sign-in request.</summary>
    public string SignInHostText => SelectedRegistrationChoice?.AuthorizationHost ?? Strings.Accounts_NotSet;

    /// <summary>Hosts that receive the access tokens.</summary>
    public string TokenHostsText => SelectedRegistrationChoice is { } choice ? string.Join(", ", choice.TokenRecipientHosts) : string.Empty;

    /// <summary>Gmail IMAP/POP needs https://mail.google.com/ (ADR 0007): the warning must be confirmed first.</summary>
    public bool ShowBroadScopeWarning => SelectedRegistrationChoice?.RequiresBroadScope == true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial bool BroadScopeAcknowledged { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn))]
    public partial string SignedInText { get; set; } = string.Empty;

    public bool IsSignedIn => SignedInText.Length > 0;

    public bool HasCandidates => Candidates.Count > 0;

    public bool HasNoUsableCandidate => Candidates.All(c => !c.IsUsable);

    public bool HasNotes => Notes.Count > 0;

    public bool HasHelpLink => (SelectedCandidate?.HelpUrl ?? _helpUrl) is not null;

    // ----- Page 3: settings ---------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPop3), nameof(ShowPop3Warning), nameof(StepText))]
    public partial Option<MailProtocol> SelectedProtocol { get; set; }

    public bool IsPop3 => SelectedProtocol.Value == MailProtocol.Pop3;

    /// <summary>POP3 warning on the settings (or sign-in), test and finish pages.</summary>
    public bool ShowPop3Warning => IsPop3 && Page is WizardPage.Settings or WizardPage.SignIn or WizardPage.Test or WizardPage.Finish;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostProtocolHint), nameof(HasHostProtocolHint))]
    public partial string Host { get; set; }

    /// <summary>
    /// Warning when the server name looks like it belongs to the other protocol (for example <c>imap.</c> with POP3),
    /// typically after the protocol was switched without a discovered server for the new protocol.
    /// </summary>
    public string? HostProtocolHint
    {
        get
        {
            var label = (NormalizeHost(Host) ?? string.Empty).Split('.')[0];
            var looksImap = label is "imap" or "imap4" or "imaps";
            var looksPop = label is "pop" or "pop3" or "pops";
            return SelectedProtocol?.Value switch
            {
                MailProtocol.Pop3 when looksImap => Strings.Wizard_Hint_HostLooksImap,
                MailProtocol.Imap when looksPop => Strings.Wizard_Hint_HostLooksPop3,
                _ => null,
            };
        }
    }

    public bool HasHostProtocolHint => HostProtocolHint is not null;

    [ObservableProperty]
    public partial decimal? Port { get; set; }

    [ObservableProperty]
    public partial Option<TransportSecurity> SelectedSecurity { get; set; }

    [ObservableProperty]
    public partial string UserName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordLabel), nameof(IsAppPassword))]
    public partial Option<AuthenticationKind> SelectedAuthentication { get; set; }

    public bool IsAppPassword => SelectedAuthentication.Value == AuthenticationKind.AppPassword;

    public string PasswordLabel => IsAppPassword ? Strings.Wizard_AppPassword : Strings.Wizard_Password;

    /// <summary>The typed password. Held only in memory; never logged, never part of the configuration.</summary>
    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    public partial bool IsPasswordRevealed { get; set; }

    [ObservableProperty]
    public partial Option<AccessMode> SelectedAccessMode { get; set; }

    [ObservableProperty]
    public partial decimal? PollIntervalMinutes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMinimumPollNote))]
    public partial string? MinimumPollNote { get; set; }

    public bool HasMinimumPollNote => MinimumPollNote is not null;

    // ----- Page 4: connection test --------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestFailed))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial bool TestSucceeded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestFailed))]
    public partial bool HasTestResult { get; set; }

    public bool TestFailed => HasTestResult && !TestSucceeded;

    [ObservableProperty]
    public partial string TestTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TestMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestHint))]
    public partial string TestHint { get; set; } = string.Empty;

    public bool HasTestHint => TestHint.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestDetail))]
    public partial string TestDetail { get; set; } = string.Empty;

    public bool HasTestDetail => TestDetail.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCertificate))]
    public partial TlsFailureDetails? Certificate { get; set; }

    public bool HasCertificate => Certificate is not null;

    [ObservableProperty]
    public partial bool ShowAppPasswordHelp { get; set; }

    public ObservableCollection<CapabilityItem> CapabilityItems { get; } = [];

    // ----- Page 5: folders ----------------------------------------------------------------------

    public ObservableCollection<FolderChoiceViewModel> Folders { get; } = [];

    [ObservableProperty]
    public partial string FolderNotice { get; set; } = string.Empty;

    // ----- Page 6: finish -----------------------------------------------------------------------

    [ObservableProperty]
    public partial string AccountName { get; set; }

    [ObservableProperty]
    public partial ColorOption? SelectedColor { get; set; }

    [ObservableProperty]
    public partial bool NotificationsEnabled { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    // ----- Navigation ---------------------------------------------------------------------------

    private bool CanGoNext() => !IsBusy && Page switch
    {
        WizardPage.Address => EmailAddress.Trim().Length > 0,
        WizardPage.Results => SelectedCandidate is { IsUsable: true },
        WizardPage.Test => TestSucceeded,
        WizardPage.SignIn => SelectedRegistrationChoice is { CanSignIn: true } choice && (!choice.RequiresBroadScope || BroadScopeAcknowledged),
        _ => true,
    };

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        ErrorText = string.Empty;
        switch (Page)
        {
            case WizardPage.Address:
                await DiscoverAsync().ConfigureAwait(true);
                break;
            case WizardPage.Results:
                if (SelectedCandidate is { IsUsable: true } candidate)
                {
                    LeaveOAuthFlow();
                    ApplyCandidate(candidate);
                    Page = WizardPage.Settings;
                }

                break;
            case WizardPage.Settings:
                await TestAsync().ConfigureAwait(true);
                break;
            case WizardPage.SignIn:
                if (_signIn is not null || await SignInAsync().ConfigureAwait(true))
                {
                    await TestAsync().ConfigureAwait(true);
                }

                break;
            case WizardPage.Test:
                await EnsureDefaultColorAsync().ConfigureAwait(true);
                PrepareAfterTest();
                break;
            case WizardPage.Folders:
                await EnsureDefaultColorAsync().ConfigureAwait(true);
                PrepareFinish();
                Page = WizardPage.Finish;
                break;
            case WizardPage.Finish:
                await FinishAsync().ConfigureAwait(true);
                break;
        }
    }

    private bool CanBack() => CanGoBack;

    [RelayCommand(CanExecute = nameof(CanBack))]
    private void Back()
    {
        ErrorText = string.Empty;
        Page = Page switch
        {
            WizardPage.Results => WizardPage.Address,
            WizardPage.Settings => _discoveryResult is null ? WizardPage.Address : WizardPage.Results,
            WizardPage.SignIn => WizardPage.Results,
            WizardPage.Test => _isOAuthFlow ? WizardPage.SignIn : WizardPage.Settings,
            WizardPage.Folders => WizardPage.Test,
            WizardPage.Finish => SelectedProtocol.Value == MailProtocol.Imap && Folders.Count > 0 ? WizardPage.Folders : WizardPage.Test,
            _ => WizardPage.Address,
        };
    }

    private bool CanCancelWork() => IsBusy;

    /// <summary>Cancels a running discovery or connection test.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelWork))]
    private void CancelWork() => _work?.Cancel();

    /// <summary>Closes the wizard without saving anything.</summary>
    [RelayCommand]
    private void Cancel()
    {
        _work?.Cancel();
        Password = string.Empty;
        CloseRequested?.Invoke(this, false);
    }

    private bool CanConfigureManually() => !IsBusy;

    /// <summary>Skips (or leaves) the proposals and opens the settings page with the current values.</summary>
    [RelayCommand(CanExecute = nameof(CanConfigureManually))]
    private void ConfigureManually()
    {
        ErrorText = string.Empty;
        LeaveOAuthFlow();
        if (Host.Length == 0 && EmailAddressNormalizer.TryNormalize(EmailAddress, out var address))
        {
            UserName = address.Address;
        }

        Page = WizardPage.Settings;
    }

    // ----- Discovery ----------------------------------------------------------------------------

    private async Task DiscoverAsync()
    {
        if (!EmailAddressNormalizer.TryNormalize(EmailAddress, out var address))
        {
            ErrorText = Strings.Wizard_Error_InvalidAddress;
            return;
        }

        var options = AccountDiscoveryOptions.Default with { AllowIspdbLookup = AllowIspdb };
        using var work = BeginWork(Strings.Wizard_Discovering);
        try
        {
            var result = await _discovery.DiscoverAsync(address.Address, options, work.Token).ConfigureAwait(true);
            WizardLog.DiscoveryFinished(_logger, result.Candidates.Count, result.RecognizedProviderId);
            ShowDiscoveryResult(result);
            Page = WizardPage.Results;
        }
        catch (OperationCanceledException)
        {
            ErrorText = Strings.Wizard_DiscoveryCancelled;
        }
        catch (ArgumentException)
        {
            ErrorText = Strings.Wizard_Error_InvalidAddress;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.DiscoveryFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Wizard_DiscoveryFailed;
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>Maps a discovery result to the results page (also used by tests).</summary>
    internal void ShowDiscoveryResult(AccountDiscoveryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _discoveryResult = result;
        Candidates.Clear();
        foreach (var candidate in result.Candidates)
        {
            Candidates.Add(new CandidateViewModel(candidate));
        }

        DiscoveryLog.Clear();
        foreach (var step in result.Steps)
        {
            DiscoveryLog.Add(DisplayFormat.DiscoveryStep(step));
        }

        var recommended = Candidates.FirstOrDefault(c => c.IsRecommended && c.IsUsable) ?? Candidates.FirstOrDefault(c => c.IsUsable);
        SelectedCandidate = recommended;

        var preset = result.Candidates.FirstOrDefault(c => c.PresetId is not null && c.PresetId == result.RecognizedProviderId);
        RecognizedProviderName = result.RecognizedProviderId is null
            ? null
            : DisplayTextSanitizer.CleanSingleLine(_presets.Find(result.RecognizedProviderId)?.DisplayName ?? result.RecognizedProviderId, 100);
        RecognizedMethodText = recommended is not null
            ? UiCulture.Format(
                recommended.PreferredPasswordKind == AuthenticationKind.AppPassword ? Strings.Wizard_RecommendedMethod_AppPassword : Strings.Wizard_RecommendedMethod_Password,
                recommended.ProtocolText)
            : Strings.Wizard_NoPasswordMethod;
        _helpUrl = preset?.HelpUrl ?? result.Candidates.Select(c => c.HelpUrl).FirstOrDefault(u => u is not null);

        RefreshOAuthOptions();
        UpdateNotes();
        OnPropertyChanged(nameof(HasCandidates));
        OnPropertyChanged(nameof(HasNoUsableCandidate));
        OnPropertyChanged(nameof(HasHelpLink));
    }

    partial void OnSelectedCandidateChanged(CandidateViewModel? value) => UpdateNotes();

    private void UpdateNotes()
    {
        Notes.Clear();
        var keys = SelectedCandidate?.Notes ?? (IReadOnlyList<string>)[];
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            // Unknown keys are ignored, never shown raw (DiscoveryNoteKeys contract).
            if (Strings.ResourceManager.GetString(key, Strings.Culture) is { Length: > 0 } text)
            {
                Notes.Add(text);
            }
        }

        OnPropertyChanged(nameof(HasNotes));
    }

    // ----- OAuth ----------------------------------------------------------------------------------

    /// <summary>
    /// Updates the OAuth card of the results page from the registry: an enabled "Sign in with ..." button when a
    /// registration with a client ID exists, otherwise the "no registration in this build" explanation and the link to
    /// the advanced OAuth registrations. Gmail has no standard-mode sign-in yet (the Gmail API provider is not
    /// implemented); IMAP/POP with the full-mailbox scope is offered only with the user's own registration.
    /// </summary>
    internal void RefreshOAuthOptions()
    {
        CanStartOAuth = false;
        OAuthHostText = string.Empty;
        AdvancedOAuthButtonText = null;
        ShowOAuthSettingsLink = false;
        _oauthFamily = null;

        var id = _discoveryResult?.OAuthRegistrationId;
        if (id is null)
        {
            OAuthButtonText = null;
            OAuthExplanation = string.Empty;
            return;
        }

        var registration = _oauthRegistry.Find(id);
        var providerName = ProviderName(registration, id);
        OAuthButtonText = UiCulture.Format(Strings.Wizard_OAuth_SignIn, providerName);
        if (_oauth is null || !_oauth.IsSignInSupported)
        {
            OAuthExplanation = Strings.Wizard_OAuth_Unavailable;
            return;
        }

        var family = registration is null ? OAuthProviderFamily.Other : OAuthSignInService.FamilyOf(registration);
        _oauthFamily = family;
        var choices = UsableChoices(family);
        switch (family)
        {
            case OAuthProviderFamily.Google:
                // Standard Gmail sign-in needs the Gmail API provider, which this build does not have.
                OAuthExplanation = Strings.Wizard_OAuth_GoogleStandardUnavailable;
                if (choices.Count > 0)
                {
                    AdvancedOAuthButtonText = Strings.Wizard_OAuth_GoogleAdvanced;
                    OAuthHostText = UiCulture.Format(Strings.Wizard_OAuth_Host, choices[0].AuthorizationHost ?? Strings.Accounts_NotSet);
                }
                else
                {
                    ShowOAuthSettingsLink = true;
                }

                break;

            case OAuthProviderFamily.Microsoft when choices.Count > 0:
                CanStartOAuth = true;
                OAuthExplanation = Strings.Wizard_OAuth_MicrosoftReady;
                OAuthHostText = UiCulture.Format(Strings.Wizard_OAuth_Host, choices[0].AuthorizationHost ?? Strings.Accounts_NotSet);
                break;

            case OAuthProviderFamily.Microsoft:
                OAuthExplanation = UiCulture.Format(Strings.Wizard_OAuth_NoRegistration, providerName);
                ShowOAuthSettingsLink = true;
                break;

            default:
                OAuthExplanation = UiCulture.Format(Strings.Wizard_OAuth_NoImplementation, providerName);
                break;
        }
    }

    private static string ProviderName(OAuthProviderRegistration? registration, string id) =>
        DisplayTextSanitizer.CleanSingleLine(registration?.DisplayName ?? id, 60);

    /// <summary>Registrations of the family that can sign in for IMAP or POP3 now.</summary>
    private List<OAuthChoice> UsableChoices(OAuthProviderFamily family) =>
        _oauth is null
            ? []
            : [.. _oauth.GetChoices(family, MailProtocol.Imap).Concat(_oauth.GetChoices(family, MailProtocol.Pop3)).Where(c => c.CanSignIn)];

    private bool CanStartOAuthFlow() => CanStartOAuth && !IsBusy;

    /// <summary>"Sign in with Microsoft": opens the sign-in page.</summary>
    [RelayCommand(CanExecute = nameof(CanStartOAuthFlow))]
    private void StartOAuth() => BeginOAuthFlow();

    private bool CanStartAdvancedOAuthFlow() => HasAdvancedOAuth && !IsBusy;

    /// <summary>Gmail IMAP/POP with the user's own registration (advanced mode).</summary>
    [RelayCommand(CanExecute = nameof(CanStartAdvancedOAuthFlow))]
    private void StartAdvancedOAuth() => BeginOAuthFlow();

    private bool CanOpenOAuthSettings() => _oauthSettings is not null && !IsBusy;

    /// <summary>Opens "Advanced: OAuth registrations"; the registry is reloaded there, so the card is refreshed afterwards.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenOAuthSettings))]
    private async Task OpenOAuthSettingsAsync()
    {
        if (_oauthSettings is null)
        {
            return;
        }

        try
        {
            await _oauthSettings.ShowAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.OAuthSettingsFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Notify_WindowFailed;
        }

        RefreshOAuthOptions();
    }

    private void BeginOAuthFlow()
    {
        if (_oauthFamily is not { } family || _oauth is null)
        {
            return;
        }

        ErrorText = string.Empty;
        _isOAuthFlow = true;
        ResetSignIn();
        BroadScopeAcknowledged = false;
        var registration = _discoveryResult?.OAuthRegistrationId is { } id ? _oauthRegistry.Find(id) : null;
        SignInProviderName = ProviderName(registration, _discoveryResult?.OAuthRegistrationId ?? string.Empty);

        OAuthProtocolOptions.Clear();
        foreach (var protocol in new[] { MailProtocol.Imap, MailProtocol.Pop3 })
        {
            if (_oauth.GetChoices(family, protocol).Any(c => c.CanSignIn))
            {
                var label = protocol == MailProtocol.Imap
                    ? UiCulture.Format(Strings.Wizard_SignIn_ProtocolRecommended, DisplayFormat.Protocol(protocol))
                    : DisplayFormat.Protocol(protocol);
                OAuthProtocolOptions.Add(new Option<MailProtocol>(protocol, label));
            }
        }

        SelectedOAuthProtocol = OAuthProtocolOptions.FirstOrDefault();
        UpdateRegistrationChoices();
        OnPropertyChanged(nameof(IsOAuthFlow));
        Page = WizardPage.SignIn;
    }

    private void LeaveOAuthFlow()
    {
        if (!_isOAuthFlow)
        {
            return;
        }

        _isOAuthFlow = false;
        ResetSignIn();
        OnPropertyChanged(nameof(IsOAuthFlow));
    }

    partial void OnSelectedOAuthProtocolChanged(Option<MailProtocol>? value)
    {
        if (value is null || !_isOAuthFlow)
        {
            return;
        }

        // The protocol decides the token audience and scopes: a different protocol needs a new sign-in.
        _applyingOAuthProtocol = true;
        try
        {
            SelectedProtocol = ProtocolOptions.First(o => o.Value == value.Value);
        }
        finally
        {
            _applyingOAuthProtocol = false;
        }

        UpdateRegistrationChoices();
    }

    partial void OnSelectedRegistrationChoiceChanged(OAuthChoice? value)
    {
        ResetSignIn();
        BroadScopeAcknowledged = false;
    }

    partial void OnSelectedAccessModeChanged(Option<AccessMode> value)
    {
        // Scopes follow the access mode.
        if (_signIn is not null && _signIn.AccessMode != value.Value)
        {
            ResetSignIn();
        }
    }

    private void UpdateRegistrationChoices()
    {
        RegistrationChoices.Clear();
        if (_oauth is not null && _oauthFamily is { } family && SelectedOAuthProtocol is { } protocol)
        {
            foreach (var choice in _oauth.GetChoices(family, protocol.Value).Where(c => c.CanSignIn))
            {
                RegistrationChoices.Add(choice);
            }
        }

        SelectedRegistrationChoice = RegistrationChoices.FirstOrDefault();
        OnPropertyChanged(nameof(HasSeveralRegistrations));
    }

    private void ResetSignIn()
    {
        _signIn = null;
        SignedInText = string.Empty;
        OnPropertyChanged(nameof(NextText));
    }

    /// <summary>Runs the interactive sign-in for the selected registration and protocol; true when an identity was bound.</summary>
    private async Task<bool> SignInAsync()
    {
        if (_oauth is null || SelectedRegistrationChoice is not { CanSignIn: true } choice || SelectedOAuthProtocol is null)
        {
            return false;
        }

        if (choice.RequiresBroadScope && !BroadScopeAcknowledged)
        {
            ErrorText = Strings.Wizard_SignIn_ConfirmBroadScope;
            return false;
        }

        var accessMode = SelectedAccessMode.Value;
        var loginHint = EmailAddressNormalizer.TryNormalize(EmailAddress, out var address) ? address.Address : null;
        using var work = BeginWork(Strings.Wizard_SignIn_Busy);
        try
        {
            var result = await _oauth.SignInAsync(choice, accessMode, loginHint, expectedProviderAccountId: null, work.Token).ConfigureAwait(true);
            var accounts = await _accounts.GetAccountsAsync(work.Token).ConfigureAwait(true);
            if (OAuthSignInService.IsBoundToOtherAccount(accounts, choice.Registration.Id, result.ProviderAccountId, except: null))
            {
                // The same mailbox is already monitored; a second account would share (and on removal revoke) its sign-in.
                WizardLog.SignInIdentityInUse(_logger, choice.Registration.Id);
                ErrorText = Strings.Wizard_SignIn_AlreadyAdded;
                return false;
            }

            _signIn = new OAuthSignInState(choice, result, accessMode);
            var email = DisplayTextSanitizer.CleanSingleLine(result.EmailAddress, 320);
            SignedInText = UiCulture.Format(Strings.Wizard_SignIn_SignedInAs, email.Length > 0 ? email : Strings.Accounts_NotSet);
            OnPropertyChanged(nameof(NextText));
            WizardLog.SignedIn(_logger, choice.Registration.Id, choice.Protocol);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.SignInFailed(_logger, ex is TokenAcquisitionException token ? token.Kind.ToString() : ex.GetType().Name);
            ErrorText = OAuthTexts.Failure(ex, choice.DisplayName);
            return false;
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// The server of an OAuth account: the discovered OAuth-capable server of the protocol when it is an allowed recipient
    /// of the resource's tokens, otherwise the resource's host for the protocol with implicit TLS.
    /// </summary>
    private ServerEndpoint OAuthServer(OAuthChoice choice)
    {
        var allowed = choice.Resource.AllowedHosts;
        var discovered = _discoveryResult?.Candidates.FirstOrDefault(c =>
            c.Protocol == choice.Protocol && c.Server is { } server
            && c.SupportedAuthentication.Contains(AuthenticationKind.OAuth2)
            && allowed.Contains(server.Host, StringComparer.OrdinalIgnoreCase))?.Server;
        if (discovered is not null)
        {
            return discovered;
        }

        var prefix = choice.Protocol == MailProtocol.Pop3 ? "pop" : "imap";
        var host = allowed.FirstOrDefault(h => h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ?? (allowed.Count > 0 ? allowed[0] : null) ?? string.Empty;
        return new ServerEndpoint(host.ToLowerInvariant(), PortFor(choice.Protocol, TransportSecurity.ImplicitTls), TransportSecurity.ImplicitTls);
    }

    private void ApplyCandidate(CandidateViewModel candidate)
    {
        var configuration = candidate.Configuration;
        if (configuration.Server is not { } server)
        {
            return;
        }

        _applyingCandidate = true;
        try
        {
            SelectedProtocol = ProtocolOptions.First(o => o.Value == configuration.Protocol);
        }
        finally
        {
            _applyingCandidate = false;
        }

        Host = server.Host;
        Port = server.Port;
        SelectedSecurity = SecurityOptions.First(o => o.Value == server.Security);
        UserName = configuration.UserName
            ?? (EmailAddressNormalizer.TryNormalize(EmailAddress, out var address) ? address.Address : EmailAddress.Trim());
        SelectedAuthentication = AuthenticationOptions.First(o => o.Value == CandidateViewModel.PreferredPasswordKindOf(configuration));
        _presetId = configuration.PresetId;
        _helpUrl = configuration.HelpUrl ?? _helpUrl;
        if (configuration.MinimumPollInterval is { } minimum && minimum > TimeSpan.Zero)
        {
            var minutes = (decimal)Math.Ceiling(minimum.TotalMinutes);
            if ((PollIntervalMinutes ?? 0) < minutes)
            {
                PollIntervalMinutes = Math.Min(minutes, MaxPollMinutes);
            }

            MinimumPollNote = UiCulture.Format(Strings.Wizard_MinimumPoll, minutes);
        }
        else
        {
            MinimumPollNote = null;
        }
    }

    // ----- Settings -----------------------------------------------------------------------------

    partial void OnSelectedProtocolChanged(Option<MailProtocol> oldValue, Option<MailProtocol> newValue)
    {
        AdjustDefaultPort(oldValue?.Value ?? newValue.Value, SelectedSecurity?.Value ?? TransportSecurity.ImplicitTls);
        if (!_applyingCandidate && !_applyingOAuthProtocol && oldValue is not null && newValue is not null && oldValue.Value != newValue.Value)
        {
            AdjustHostForProtocol(oldValue.Value, newValue.Value);
        }

        OnPropertyChanged(nameof(HostProtocolHint));
        OnPropertyChanged(nameof(HasHostProtocolHint));
    }

    /// <summary>
    /// After a protocol switch, replaces a server that discovery proposed for the previous protocol with the one it
    /// proposed for the new protocol (for example imap.example.com:993 becomes pop.example.com:995). A server the user
    /// typed is never replaced; <see cref="HostProtocolHint"/> warns when its name looks wrong instead.
    /// </summary>
    private void AdjustHostForProtocol(MailProtocol previous, MailProtocol current)
    {
        if (_discoveryResult is null || NormalizeHost(Host) is not { } host)
        {
            return;
        }

        var cameFromDiscovery = _discoveryResult.Candidates.Any(c =>
            c.Protocol == previous && c.Server is { } s && string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase));
        var replacement = _discoveryResult.Candidates.FirstOrDefault(c =>
            c.Protocol == current && c.Server is not null
            && c.SupportedAuthentication.Any(a => a is AuthenticationKind.Password or AuthenticationKind.AppPassword));
        if (!cameFromDiscovery || replacement?.Server is not { } server)
        {
            return;
        }

        Host = server.Host;
        Port = server.Port;
        SelectedSecurity = SecurityOptions.First(o => o.Value == server.Security);
    }

    partial void OnSelectedSecurityChanged(Option<TransportSecurity> oldValue, Option<TransportSecurity> newValue) =>
        AdjustDefaultPort(SelectedProtocol?.Value ?? MailProtocol.Imap, oldValue?.Value ?? newValue.Value);

    /// <summary>Replaces the port only when it still has the default of the previous protocol/security combination.</summary>
    private void AdjustDefaultPort(MailProtocol previousProtocol, TransportSecurity previousSecurity)
    {
        if (SelectedProtocol is null || SelectedSecurity is null)
        {
            return;
        }

        if (Port is null || Port == PortFor(previousProtocol, previousSecurity))
        {
            Port = PortFor(SelectedProtocol.Value, SelectedSecurity.Value);
        }
    }

    internal static int PortFor(MailProtocol protocol, TransportSecurity security) => (protocol, security) switch
    {
        (MailProtocol.Pop3, TransportSecurity.ImplicitTls) => 995,
        (MailProtocol.Pop3, _) => 110,
        (_, TransportSecurity.ImplicitTls) => 993,
        _ => 143,
    };

    [RelayCommand]
    private void TogglePasswordReveal() => IsPasswordRevealed = !IsPasswordRevealed;

    /// <summary>Validates the settings page; returns the localized problem or null. Never inspects the password content beyond emptiness/length.</summary>
    internal string? ValidateSettings()
    {
        if (_isOAuthFlow)
        {
            return ValidateOAuthSettings();
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            return DisplayFormat.ValidationError(AccountValidationError.HostRequired);
        }

        if (NormalizeHost(Host) is not { } host)
        {
            return Strings.Wizard_Error_InvalidHost;
        }

        if (_presets.IsOAuthOnlyHost(host))
        {
            // Microsoft-hosted mailboxes accept only modern sign-in; their password is never collected (auth overview §2.1).
            return Strings.Wizard_Error_OAuthOnlyHost;
        }

        if (Port is not { } port || port != decimal.Truncate(port) || port < ServerEndpoint.MinPort || port > ServerEndpoint.MaxPort)
        {
            return DisplayFormat.ValidationError(AccountValidationError.PortOutOfRange);
        }

        if (string.IsNullOrWhiteSpace(UserName) || UserName.Trim().Any(c => char.IsControl(c)))
        {
            return Strings.Wizard_Error_UserNameRequired;
        }

        if (Password.Length == 0)
        {
            return Strings.Wizard_Error_PasswordRequired;
        }

        if (Password.Length > MaxPasswordLength)
        {
            return Strings.Wizard_Error_PasswordTooLong;
        }

        if (PollIntervalMinutes is not { } minutes || minutes != decimal.Truncate(minutes) || minutes < 1 || minutes > MaxPollMinutes)
        {
            return UiCulture.Format(Strings.Accounts_Error_PollInterval, 1, MaxPollMinutes);
        }

        var codes = AccountValidator.ValidateCodes(BuildAccount());
        return codes.Count > 0 ? DisplayFormat.ValidationError(codes[0]) : null;
    }

    private string? ValidateOAuthSettings()
    {
        if (_signIn is null)
        {
            return Strings.Wizard_SignIn_Required;
        }

        if (PollIntervalMinutes is not { } minutes || minutes != decimal.Truncate(minutes) || minutes < 1 || minutes > MaxPollMinutes)
        {
            return UiCulture.Format(Strings.Accounts_Error_PollInterval, 1, MaxPollMinutes);
        }

        var codes = AccountValidator.ValidateCodes(BuildAccount());
        return codes.Count > 0 ? DisplayFormat.ValidationError(codes[0]) : null;
    }

    /// <summary>The account as configured so far (no password reference; the secret is stored only on Finish).</summary>
    internal AccountSettings BuildAccount()
    {
        if (_isOAuthFlow && _signIn is { } signIn)
        {
            return BuildOAuthAccount(signIn);
        }

        var asciiHost = NormalizeHost(Host);
        var address = EmailAddressNormalizer.TryNormalize(EmailAddress, out var normalized) ? normalized.Address : null;
        var name = AccountName.Trim().Length > 0 ? AccountName.Trim()
            : DisplayName.Trim().Length > 0 ? DisplayName.Trim()
            : address ?? Host.Trim();
        return new AccountSettings
        {
            Id = default,
            DisplayName = name.Length > MaxNameLength ? name[..MaxNameLength] : name,
            Protocol = SelectedProtocol.Value,
            PresetId = _presetId,
            EmailAddress = address,
            UserName = UserName.Trim(),
            Server = new ServerEndpoint(asciiHost ?? Host.Trim(), (int)(Port ?? 0), SelectedSecurity.Value),
            Authentication = new AuthenticationSettings { Kind = SelectedAuthentication.Value },
            AccessMode = SelectedAccessMode.Value,
            PollInterval = TimeSpan.FromMinutes((double)(PollIntervalMinutes ?? DefaultPollMinutes)),
            MonitoredFolders = [.. Folders.Where(f => f.IsSelected).Select(f => f.Id)],
            Notifications = new AccountNotificationSettings { Enabled = NotificationsEnabled },
            Color = SelectedColor?.Hex,
        };
    }

    private AccountSettings BuildOAuthAccount(OAuthSignInState signIn)
    {
        var email = EmailAddressNormalizer.TryNormalize(signIn.Result.EmailAddress, out var signedIn) ? signedIn.Address
            : EmailAddressNormalizer.TryNormalize(EmailAddress, out var typed) ? typed.Address
            : null;
        var name = AccountName.Trim().Length > 0 ? AccountName.Trim()
            : DisplayName.Trim().Length > 0 ? DisplayName.Trim()
            : email ?? signIn.Choice.DisplayName;
        return new AccountSettings
        {
            Id = default,
            DisplayName = name.Length > MaxNameLength ? name[..MaxNameLength] : name,
            Protocol = signIn.Choice.Protocol,
            PresetId = _discoveryResult?.Candidates.FirstOrDefault(c => c.Protocol == signIn.Choice.Protocol && c.PresetId is not null)?.PresetId,
            EmailAddress = email,
            UserName = email,
            Server = OAuthServer(signIn.Choice),
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings
                {
                    RegistrationId = signIn.Choice.Registration.Id,
                    Mode = signIn.Choice.Mode,
                    ProviderAccountId = signIn.Result.ProviderAccountId,
                },
            },
            AccessMode = signIn.AccessMode,
            PollInterval = TimeSpan.FromMinutes((double)(PollIntervalMinutes ?? DefaultPollMinutes)),
            MonitoredFolders = [.. Folders.Where(f => f.IsSelected).Select(f => f.Id)],
            Notifications = new AccountNotificationSettings { Enabled = NotificationsEnabled },
            Color = SelectedColor?.Hex,
        };
    }

    /// <summary>
    /// The host as it is stored: a DNS name in lower-case ASCII (IDN converted), or, because a manual configuration is an
    /// explicit user choice, an IPv4 address or a single-label intranet name such as "mailserver". Null when invalid.
    /// The server certificate must still match the name, so this does not weaken TLS validation.
    /// </summary>
    internal static string? NormalizeHost(string? input)
    {
        var host = input?.Trim() ?? string.Empty;
        if (EmailAddressNormalizer.TryNormalizeHostName(host, out var ascii))
        {
            return ascii;
        }

        if (System.Net.IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && host.Count(c => c == '.') == 3)
        {
            return ip.ToString();
        }

        var label = host.ToLowerInvariant();
        return label.Length is > 0 and <= 63
            && label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
            && label[0] != '-' && label[^1] != '-'
            && !label.All(char.IsAsciiDigit)
            ? label
            : null;
    }

    // ----- Connection test ----------------------------------------------------------------------

    private bool CanRetryTest() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRetryTest))]
    private Task RetryTestAsync() => TestAsync();

    private async Task TestAsync()
    {
        if (ValidateSettings() is { } problem)
        {
            ErrorText = problem;
            Page = WizardPage.Settings;
            return;
        }

        var account = BuildAccount() with { Id = AccountId.New() };
        ResetTestResult();
        Page = WizardPage.Test;
        using var work = BeginWork(Strings.Wizard_Testing);

        // OAuth: the provider obtains a token silently from the sign-in that just completed; no password is involved.
        var password = _isOAuthFlow ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(Password);
        try
        {
            var outcome = await _tester.TestAsync(account, _isOAuthFlow ? (ReadOnlyMemory<byte>?)null : password, listFolders: account.Protocol == MailProtocol.Imap, work.Token)
                .ConfigureAwait(true);
            ShowTestOutcome(account, outcome);
        }
        catch (OperationCanceledException)
        {
            HasTestResult = true;
            TestSucceeded = false;
            TestTitle = Strings.Wizard_Test_CancelledTitle;
            TestMessage = Strings.Wizard_Test_Cancelled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.TestFailed(_logger, ex.GetType().Name);
            ShowTestOutcome(account, ConnectionTestOutcome.Failed(ProviderErrorCategory.Unknown, null));
        }
        finally
        {
            Array.Clear(password);
            EndWork();
        }
    }

    private void ResetTestResult()
    {
        HasTestResult = false;
        TestSucceeded = false;
        TestTitle = TestMessage = TestHint = TestDetail = string.Empty;
        Certificate = null;
        ShowAppPasswordHelp = false;
        CapabilityItems.Clear();
        _lastTest = null;
        _testedSettings = null;
    }

    /// <summary>Shows a test outcome (also used by tests).</summary>
    internal void ShowTestOutcome(AccountSettings account, ConnectionTestOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(outcome);
        _lastTest = outcome;
        _testedSettings = outcome.Success ? account : null;
        HasTestResult = true;
        TestSucceeded = outcome.Success;
        CapabilityItems.Clear();
        if (outcome.Success)
        {
            TestTitle = Strings.Wizard_Test_SuccessTitle;
            TestMessage = UiCulture.Format(Strings.Wizard_Test_SuccessText, DisplayTextSanitizer.CleanSingleLine(account.Server?.Host, 255));
            foreach (var item in CapabilityItem.Describe(account.Protocol, outcome.Capabilities))
            {
                CapabilityItems.Add(item);
            }

            return;
        }

        var category = outcome.ErrorCategory ?? ProviderErrorCategory.Unknown;
        TestTitle = Strings.Wizard_Test_FailedTitle;
        TestMessage = DisplayFormat.ErrorCategory(category);
        TestHint = _isOAuthFlow && category is ProviderErrorCategory.AuthenticationFailed or ProviderErrorCategory.PolicyBlocked
            ? Strings.Wizard_Hint_OAuth
            : ConnectionTestTexts.Hint(category, HasHelpLink);
        ShowAppPasswordHelp = !_isOAuthFlow && category is ProviderErrorCategory.AuthenticationFailed or ProviderErrorCategory.PolicyBlocked && HasHelpLink;
        Certificate = category == ProviderErrorCategory.TlsFailure && TlsFailureDetails.TryParse(outcome.Detail, out var details) ? details : null;
        TestDetail = Certificate is null && outcome.Detail is { Length: > 0 } detail
            ? DisplayTextSanitizer.CleanSingleLine(detail, 400)
            : string.Empty;
    }

    private void PrepareAfterTest()
    {
        if (_lastTest is not { Success: true } test)
        {
            return;
        }

        if (SelectedProtocol.Value == MailProtocol.Imap && test.Capabilities.HasFlag(ProviderCapabilities.Folders))
        {
            var previouslySelected = Folders.Where(f => f.IsSelected).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            Folders.Clear();
            foreach (var folder in test.Folders.OrderBy(f => f.Role == FolderRole.Inbox ? 0 : 1).ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                var selected = previouslySelected.Count > 0 ? previouslySelected.Contains(folder.Id) : folder.Role == FolderRole.Inbox;
                Folders.Add(new FolderChoiceViewModel(folder, selected));
            }

            FolderNotice = test.FolderListFailed ? Strings.Wizard_Folders_ListFailed
                : Folders.Count == 0 ? Strings.Wizard_Folders_None
                : string.Empty;
            Page = WizardPage.Folders;
            return;
        }

        Folders.Clear();
        PrepareFinish();
        Page = WizardPage.Finish;
    }

    private void PrepareFinish()
    {
        if (AccountName.Trim().Length == 0)
        {
            AccountName = BuildAccount().DisplayName;
        }

        var account = BuildAccount();
        var folders = account.MonitoredFolders.Count == 0
            ? Strings.Wizard_Summary_Inbox
            : string.Join(", ", Folders.Where(f => f.IsSelected).Select(f => f.Name));
        SummaryText = string.Join(
            Environment.NewLine,
            UiCulture.Format(Strings.Wizard_Summary_Server, DisplayFormat.Protocol(account.Protocol),
                DisplayTextSanitizer.CleanSingleLine(account.Server?.Host, 255), account.Server?.Port,
                DisplayFormat.TransportSecurity(account.Server?.Security ?? TransportSecurity.ImplicitTls)),
            UiCulture.Format(Strings.Wizard_Summary_User, DisplayTextSanitizer.CleanSingleLine(account.UserName, 320),
                DisplayFormat.AuthenticationKind(account.Authentication.Kind)),
            UiCulture.Format(Strings.Wizard_Summary_Access, DisplayFormat.AccessMode(account.AccessMode),
                account.PollInterval.TotalMinutes.ToString("0", CultureInfo.CurrentCulture)),
            account.Protocol == MailProtocol.Imap ? UiCulture.Format(Strings.Wizard_Summary_Folders, folders) : Strings.Wizard_Summary_Pop3Inbox);
        if (_isOAuthFlow && _signIn is { } signIn)
        {
            SummaryText += Environment.NewLine + UiCulture.Format(Strings.Wizard_Summary_OAuth, signIn.Choice.Label, signIn.Choice.AuthorizationHost ?? Strings.Accounts_NotSet);
        }
    }

    // ----- Finish -------------------------------------------------------------------------------

    private bool CanFinish() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanFinish))]
    private Task FinishAsync()
    {
        return FinishCoreAsync();
    }

    /// <summary>
    /// Chooses a default colour when the user has not picked one: the first palette colour that no existing account uses
    /// (cycling when the palette is exhausted). A failure to read the accounts falls back to the first palette colour.
    /// </summary>
    internal async Task EnsureDefaultColorAsync()
    {
        if (SelectedColor is not null)
        {
            return;
        }

        string hex;
        try
        {
            var accounts = await _accounts.GetAccountsAsync(CancellationToken.None).ConfigureAwait(true);
            hex = AccountColorPalette.NextColor(accounts.Select(a => a.Color));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.DefaultColorFailed(_logger, ex.GetType().Name);
            hex = AccountColorPalette.Colors[0];
        }

        // The user may have picked a colour while the accounts were read.
        SelectedColor ??= Colors.FirstOrDefault(c => string.Equals(c.Hex, hex, StringComparison.OrdinalIgnoreCase)) ?? Colors[0];
    }

    private async Task FinishCoreAsync()
    {
        ErrorText = string.Empty;
        await EnsureDefaultColorAsync().ConfigureAwait(true);
        if (AccountName.Trim().Length == 0)
        {
            ErrorText = Strings.Accounts_Error_NameRequired;
            return;
        }

        if (AccountName.Trim().Length > MaxNameLength)
        {
            ErrorText = Strings.Accounts_Error_NameTooLong;
            return;
        }

        if (ValidateSettings() is { } problem)
        {
            ErrorText = problem;
            return;
        }

        var account = BuildAccount();
        if (_testedSettings is null || !SameConnection(_testedSettings, account))
        {
            // The connection settings changed after the successful test (Back + edit): test again first.
            ErrorText = Strings.Wizard_Error_TestAgain;
            return;
        }

        if (_isOAuthFlow)
        {
            await FinishOAuthAsync(account).ConfigureAwait(true);
            return;
        }

        using var work = BeginWork(Strings.Wizard_Saving);
        var password = Encoding.UTF8.GetBytes(Password);
        AccountSettings? added = null;
        try
        {
            // Fail closed: without a working secret store nothing is saved (no account without its password, never plaintext).
            var status = await _secretStore.GetStatusAsync(work.Token).ConfigureAwait(true);
            if (status.Availability != SecretStoreAvailability.Available)
            {
                WizardLog.SecretStoreUnavailable(_logger, status.Availability);
                ErrorText = status.Availability == SecretStoreAvailability.Locked ? Strings.Wizard_SecretStoreLocked : Strings.Wizard_SecretStoreUnavailable;
                return;
            }

            // Added disabled so background monitoring does not try it before the password is linked.
            added = await _accounts.AddAsync(account with { IsEnabled = false }, work.Token).ConfigureAwait(true);
            added = await _accounts.SetPasswordAsync(added.Id, password, work.Token).ConfigureAwait(true);
            await _accounts.SetEnabledAsync(added.Id, true, work.Token).ConfigureAwait(true);
            SavedAccount = added with { IsEnabled = true };
            WizardLog.AccountSaved(_logger, added.Id, added.Protocol);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.SaveFailed(_logger, ex.GetType().Name);
            var rolledBack = added is null || await RollBackAsync(added.Id).ConfigureAwait(true);
            ErrorText = DescribeSaveFailure(ex, rolledBack);
            return;
        }
        finally
        {
            Array.Clear(password);
            EndWork();
        }

        Password = string.Empty;
        CloseRequested?.Invoke(this, true);
    }

    /// <summary>
    /// Saves an OAuth account. No password and no secret-store check are involved: the sign-in already stored its
    /// tokens (MSAL cache or the Google refresh token in the secret store). The provider identity is checked once more
    /// against the accounts that exist now.
    /// </summary>
    private async Task FinishOAuthAsync(AccountSettings account)
    {
        using var work = BeginWork(Strings.Wizard_Saving);
        try
        {
            var oauth = account.Authentication.OAuth!;
            var accounts = await _accounts.GetAccountsAsync(work.Token).ConfigureAwait(true);
            if (OAuthSignInService.IsBoundToOtherAccount(accounts, oauth.RegistrationId, oauth.ProviderAccountId!, except: null))
            {
                ErrorText = Strings.Wizard_SignIn_AlreadyAdded;
                return;
            }

            var added = await _accounts.AddAsync(account with { IsEnabled = true }, work.Token).ConfigureAwait(true);
            SavedAccount = added;
            WizardLog.AccountSaved(_logger, added.Id, added.Protocol);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = DescribeSaveFailure(ex, rolledBack: true);
            return;
        }
        finally
        {
            EndWork();
        }

        CloseRequested?.Invoke(this, true);
    }

    private static bool SameConnection(AccountSettings tested, AccountSettings current) =>
        tested.Protocol == current.Protocol
        && tested.Server == current.Server
        && string.Equals(tested.UserName, current.UserName, StringComparison.Ordinal)
        && tested.Authentication.Kind == current.Authentication.Kind
        && string.Equals(tested.Authentication.OAuth?.RegistrationId, current.Authentication.OAuth?.RegistrationId, StringComparison.Ordinal)
        && string.Equals(tested.Authentication.OAuth?.ProviderAccountId, current.Authentication.OAuth?.ProviderAccountId, StringComparison.Ordinal);

    private async Task<bool> RollBackAsync(AccountId accountId)
    {
        try
        {
            await _accounts.RemoveAsync(accountId, CancellationToken.None).ConfigureAwait(true);
            WizardLog.RolledBack(_logger, accountId);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WizardLog.RollbackFailed(_logger, accountId, ex.GetType().Name);
            return false;
        }
    }

    private static string DescribeSaveFailure(Exception exception, bool rolledBack)
    {
        var reason = exception switch
        {
            SecretStoreException => Strings.Wizard_SecretStoreUnavailable,
            AccountValidationException validation => string.Join(" ", validation.Codes.Select(DisplayFormat.ValidationError)),
            OperationCanceledException => Strings.Wizard_SaveCancelled,
            _ => Strings.Wizard_SaveFailed,
        };
        return rolledBack ? reason : reason + " " + Strings.Wizard_RollbackFailed;
    }

    // ----- Help link ----------------------------------------------------------------------------

    /// <summary>Opens the provider's official help page after an explicit confirmation that shows the address.</summary>
    [RelayCommand]
    private async Task OpenHelpAsync()
    {
        var url = SelectedCandidate?.HelpUrl ?? _helpUrl;
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
                Strings.Wizard_OpenHelpTitle,
                UiCulture.Format(Strings.Wizard_OpenHelpMessage, uri.Host, uri.AbsoluteUri),
                Strings.Link_OpenButton,
                isDestructive: false)
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        if (!await _launcher.OpenUrlAsync(uri, CancellationToken.None).ConfigureAwait(true))
        {
            ErrorText = Strings.Wizard_OpenHelpFailed;
        }
    }

    // ----- Busy state ---------------------------------------------------------------------------

    private CancellationTokenSource BeginWork(string text)
    {
        _work?.Dispose();
        _work = new CancellationTokenSource();
        BusyText = text;
        IsBusy = true;
        return _work;
    }

    private void EndWork()
    {
        IsBusy = false;
        BusyText = string.Empty;
        _work = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _work?.Cancel();
        Password = string.Empty;
    }
}

/// <summary>One proposed configuration on the results page.</summary>
internal sealed class CandidateViewModel
{
    public CandidateViewModel(DiscoveredConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Configuration = configuration;
        var passwordKinds = configuration.SupportedAuthentication.Where(a => a is AuthenticationKind.Password or AuthenticationKind.AppPassword).ToList();
        IsUsable = configuration.Server is not null
            && configuration.Protocol is MailProtocol.Imap or MailProtocol.Pop3
            && passwordKinds.Count > 0;
        ProtocolText = DisplayFormat.Protocol(configuration.Protocol);
        EndpointText = configuration.Server is { } server
            ? DisplayTextSanitizer.CleanSingleLine(server.Host, 255) + ":" + server.Port.ToString(CultureInfo.InvariantCulture)
            : Strings.Wizard_Candidate_ApiEndpoint;
        SecurityText = configuration.Server is { } s ? DisplayFormat.TransportSecurity(s.Security) : string.Empty;
        SourceText = DisplayFormat.DiscoverySource(configuration.Source);
        AuthenticationText = string.Join(", ", configuration.SupportedAuthentication.Distinct().Select(DisplayFormat.AuthenticationKind));
        IsGuess = configuration.Source == DiscoverySource.Guess || !configuration.IsVerified;
        UnusableReason = IsUsable ? null
            : configuration.SupportedAuthentication.Contains(AuthenticationKind.OAuth2) ? Strings.Wizard_Candidate_OAuthOnly
            : Strings.Wizard_Candidate_NotSupported;
    }

    public DiscoveredConfiguration Configuration { get; }

    public string ProtocolText { get; }

    public string EndpointText { get; }

    public string SecurityText { get; }

    public string SourceText { get; }

    public string AuthenticationText { get; }

    /// <summary>The password kind the wizard preselects for this candidate (the only kind usable before OAuth arrives).</summary>
    public AuthenticationKind PreferredPasswordKind => PreferredPasswordKindOf(Configuration);

    internal static AuthenticationKind PreferredPasswordKindOf(DiscoveredConfiguration configuration) =>
        configuration.RequiresAppPassword
        || (configuration.SupportedAuthentication.Contains(AuthenticationKind.AppPassword)
            && !configuration.SupportedAuthentication.Contains(AuthenticationKind.Password))
            ? AuthenticationKind.AppPassword
            : AuthenticationKind.Password;

    public bool IsRecommended => Configuration.Recommended && IsUsable;

    /// <summary>Guessed or not from a verified preset: must be confirmed by a connection test.</summary>
    public bool IsGuess { get; }

    public bool IsHostOutsideEmailDomain => Configuration.IsHostOutsideEmailDomain;

    public bool IsUsable { get; }

    public string? UnusableReason { get; }

    public bool HasUnusableReason => UnusableReason is not null;

    public string? HelpUrl => Configuration.HelpUrl;

    public IReadOnlyList<string> Notes => Configuration.Notes;

    public string Caption => string.Join(" · ", new[] { SecurityText, SourceText }.Where(t => t.Length > 0));

    public string AutomationName => string.Join(", ", new[] { ProtocolText, EndpointText, SecurityText, SourceText,
        IsRecommended ? Strings.Wizard_Recommended : string.Empty, IsGuess ? Strings.Wizard_Unverified : string.Empty,
        UnusableReason ?? string.Empty }.Where(t => t.Length > 0));
}

/// <summary>A selectable folder on the folders page.</summary>
internal sealed partial class FolderChoiceViewModel : ObservableObject
{
    public FolderChoiceViewModel(MailFolder folder, bool isSelected)
    {
        ArgumentNullException.ThrowIfNull(folder);
        Folder = folder;
        Id = folder.Id;
        Name = FolderNodeViewModel.LabelFor(folder);
        IconKey = FolderNodeViewModel.IconFor(folder.Role);
        IsSelected = isSelected;
    }

    /// <summary>The folder as the server listed it.</summary>
    public MailFolder Folder { get; }

    public string Id { get; }

    public string Name { get; }

    public string IconKey { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>One line of the capability summary after a successful connection test.</summary>
internal sealed record CapabilityItem(string Text, bool IsSupported, bool IsLimitation)
{
    public string IconKey => IsSupported ? Themes.IconKeys.Confirmed : IsLimitation ? Themes.IconKeys.Ambiguous : Themes.IconKeys.Failed;

    /// <summary>Server features and the resulting limitations, in user terms.</summary>
    public static IReadOnlyList<CapabilityItem> Describe(MailProtocol protocol, ProviderCapabilities capabilities)
    {
        bool Has(ProviderCapabilities flag) => capabilities.HasFlag(flag);
        var items = new List<CapabilityItem>();
        if (protocol == MailProtocol.Imap)
        {
            items.Add(new(Has(ProviderCapabilities.PushNotifications) ? Strings.Capability_Idle : Strings.Capability_NoIdle, Has(ProviderCapabilities.PushNotifications), false));
            items.Add(new(Has(ProviderCapabilities.MoveToTrash) ? Strings.Capability_Move
                : Has(ProviderCapabilities.MoveToFolder) ? Strings.Capability_MoveNoTrash : Strings.Capability_NoMove, Has(ProviderCapabilities.MoveToTrash), !Has(ProviderCapabilities.MoveToTrash)));
            items.Add(new(Has(ProviderCapabilities.PermanentDelete) ? Strings.Capability_UidPlus : Strings.Capability_NoUidPlus, Has(ProviderCapabilities.PermanentDelete), false));
            items.Add(new(Has(ProviderCapabilities.ReportsDeletions) ? Strings.Capability_QResync
                : Has(ProviderCapabilities.IncrementalSync) ? Strings.Capability_CondStore : Strings.Capability_NoCondStore, Has(ProviderCapabilities.IncrementalSync), false));
        }
        else if (protocol == MailProtocol.Pop3)
        {
            items.Add(new(Has(ProviderCapabilities.HeadersOnlyRetrieval) ? Strings.Capability_Top : Strings.Capability_NoTop, Has(ProviderCapabilities.HeadersOnlyRetrieval), !Has(ProviderCapabilities.HeadersOnlyRetrieval)));
            items.Add(new(Has(ProviderCapabilities.PermanentDelete) ? Strings.Capability_Uidl : Strings.Capability_NoUidl, Has(ProviderCapabilities.PermanentDelete), !Has(ProviderCapabilities.PermanentDelete)));
            if (!Has(ProviderCapabilities.RawMime))
            {
                items.Add(new(Strings.Capability_ExpireOnRetrieve, false, true));
            }

            items.Add(new(Strings.Capability_Pop3Limits, false, true));
        }

        return items;
    }
}

internal static partial class WizardLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Account discovery finished: {Count} proposal(s), recognized provider {ProviderId}")]
    public static partial void DiscoveryFinished(ILogger logger, int count, string? providerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account discovery failed ({ErrorType})")]
    public static partial void DiscoveryFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard connection test failed unexpectedly ({ErrorType})")]
    public static partial void TestFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: the secret store is {Availability}; the account was not saved")]
    public static partial void SecretStoreUnavailable(ILogger logger, SecretStoreAvailability availability);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wizard: account {AccountId} ({Protocol}) saved")]
    public static partial void AccountSaved(ILogger logger, AccountId accountId, MailProtocol protocol);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: saving the account failed ({ErrorType})")]
    public static partial void SaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wizard: account {AccountId} removed again after a failed save")]
    public static partial void RolledBack(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Wizard: removing account {AccountId} after a failed save failed ({ErrorType})")]
    public static partial void RollbackFailed(ILogger logger, AccountId accountId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wizard: signed in with registration {RegistrationId} ({Protocol})")]
    public static partial void SignedIn(ILogger logger, string registrationId, MailProtocol protocol);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: sign-in failed ({Reason})")]
    public static partial void SignInFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: the signed-in identity of registration {RegistrationId} is already used by another account")]
    public static partial void SignInIdentityInUse(ILogger logger, string registrationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: opening the OAuth registrations failed ({ErrorType})")]
    public static partial void OAuthSettingsFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Wizard: reading the accounts for a default colour failed ({ErrorType})")]
    public static partial void DefaultColorFailed(ILogger logger, string errorType);
}

/// <summary>A completed interactive sign-in of the wizard: what was used and the identity it returned.</summary>
internal sealed record OAuthSignInState(OAuthChoice Choice, OAuthSignInResult Result, AccessMode AccessMode);

/// <summary>Localized advice for a failed connection test (wizard and accounts window).</summary>
internal static class ConnectionTestTexts
{
    public static string Hint(ProviderErrorCategory category, bool hasHelpLink) => category switch
    {
        ProviderErrorCategory.TlsFailure => Strings.Wizard_Hint_Tls,
        ProviderErrorCategory.AuthenticationFailed => hasHelpLink ? Strings.Wizard_Hint_AuthWithHelp : Strings.Wizard_Hint_Auth,
        ProviderErrorCategory.PolicyBlocked => Strings.Wizard_Hint_Policy,
        ProviderErrorCategory.Network => Strings.Wizard_Hint_Network,
        ProviderErrorCategory.CredentialStoreUnavailable => Strings.Wizard_Hint_SecretStore,
        ProviderErrorCategory.Throttled => Strings.Wizard_Hint_Throttled,
        _ => string.Empty,
    };
}

/// <summary>Value converters of the wizard window.</summary>
internal static class WizardConverters
{
    /// <summary>Dims proposals that cannot be used with a password (OAuth-only, API-based).</summary>
    public static Avalonia.Data.Converters.FuncValueConverter<bool, double> UsableOpacity { get; } = new(usable => usable ? 1.0 : 0.6);
}
