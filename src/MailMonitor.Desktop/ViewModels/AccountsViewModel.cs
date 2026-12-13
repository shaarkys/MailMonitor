using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Sync;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Themes;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>A selectable account colour.</summary>
internal sealed record ColorOption(string Hex)
{
    public IBrush Brush { get; } = new ImmutableSolidColorBrush(Color.Parse(Hex));

    public override string ToString() => Hex;
}

/// <summary>
/// Account management (master-detail): rename, access mode, poll interval, colour, monitored folders, enable/disable,
/// duplicate, remove, connection test and password change. "Add account" delegates to <see cref="IAccountWizardLauncher"/>
/// (the account wizard). Switching an account from read-only to manage needs an explicit confirmation.
/// </summary>
internal sealed partial class AccountsViewModel : ObservableObject
{
    public static IReadOnlyList<ColorOption> Palette { get; } =
    [
        new("#2E7D32"), new("#1565C0"), new("#C62828"), new("#6A1B9A"), new("#EF6C00"),
        new("#00838F"), new("#AD1457"), new("#4E342E"), new("#455A64"), new("#9E9D24"),
    ];

    private readonly IAccountService _accounts;
    private readonly IDialogService _dialogs;
    private readonly IAccountWizardLauncher _wizard;
    private readonly IConnectionTester _tester;
    private readonly ISecretStore _secretStore;
    private readonly IOAuthSignInService? _oauth;
    private readonly ILogger _logger;

    public AccountsViewModel(
        IAccountService accounts,
        IDialogService dialogs,
        IAccountWizardLauncher wizard,
        IConnectionTester tester,
        ISecretStore secretStore,
        ILogger<AccountsViewModel> logger,
        IOAuthSignInService? oauth = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(wizard);
        ArgumentNullException.ThrowIfNull(tester);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(logger);
        _accounts = accounts;
        _dialogs = dialogs;
        _wizard = wizard;
        _tester = tester;
        _secretStore = secretStore;
        _oauth = oauth;
        _logger = logger;
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowSelectionPrompt));
        };
        AccessModeOptions =
        [
            new Option<AccessMode>(AccessMode.ReadOnly, Strings.AccessMode_ReadOnly),
            new Option<AccessMode>(AccessMode.Manage, Strings.AccessMode_Manage),
        ];
        StatusText = string.Empty;
    }

    public ObservableCollection<AccountEditorViewModel> Items { get; } = [];

    public IReadOnlyList<Option<AccessMode>> AccessModeOptions { get; }

    public IReadOnlyList<ColorOption> Colors { get; } = Palette;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ShowSelectionPrompt))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DuplicateCommand), nameof(RemoveCommand), nameof(ToggleEnabledCommand),
        nameof(TestConnectionCommand), nameof(BeginChangePasswordCommand), nameof(SavePasswordCommand), nameof(SignInAgainCommand), nameof(SignOutCommand))]
    public partial AccountEditorViewModel? SelectedItem { get; set; }

    public bool HasSelection => SelectedItem is not null;

    public bool HasItems => Items.Count > 0;

    /// <summary>No account exists: the list shows its empty state.</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>Accounts exist but none is selected: the detail pane asks for a selection.</summary>
    public bool ShowSelectionPrompt => Items.Count > 0 && SelectedItem is null;

    /// <summary>The selected account can be tested (IMAP, POP3 and demo accounts).</summary>
    public bool IsConnectionTestAvailable => SelectedItem?.CanTestConnection == true;

    partial void OnSelectedItemChanged(AccountEditorViewModel? value) => OnPropertyChanged(nameof(IsConnectionTestAvailable));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial bool IsError { get; set; }

    public bool HasStatus => StatusText.Length > 0;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var selectedId = SelectedItem?.Id;
        var accounts = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(true);
        Items.Clear();
        foreach (var account in accounts)
        {
            var choice = account.Authentication is { Kind: AuthenticationKind.OAuth2, OAuth: { } oauth } && _oauth is not null
                ? _oauth.Describe(oauth.RegistrationId, account.Protocol)
                : null;
            Items.Add(new AccountEditorViewModel(account, AccessModeOptions, choice));
        }

        SelectedItem = Items.FirstOrDefault(i => i.Id == selectedId) ?? Items.FirstOrDefault();
    }

    /// <summary>Selects the account (navigation context menu "Account settings"); returns false when it does not exist.</summary>
    public bool SelectAccount(AccountId accountId)
    {
        if (Items.FirstOrDefault(i => i.Id == accountId) is not { } item)
        {
            return false;
        }

        SelectedItem = item;
        return true;
    }

    private bool CanEdit() => SelectedItem is not null;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        if (item.Validate() is { } error)
        {
            Report(error, isError: true);
            return;
        }

        // Granting write access is a privilege change: it needs an explicit confirmation that names the account.
        if (item.IsReadOnlyAccess && item.SelectedAccessMode.Value == AccessMode.Manage)
        {
            var message = UiCulture.Format(Strings.Accounts_ManageConfirmMessage, item.OriginalName);
            if (item.IsPop3)
            {
                message += Environment.NewLine + Environment.NewLine + Strings.Accounts_ManageConfirmPop3;
            }

            var confirmed = await _dialogs.ConfirmAsync(Strings.Accounts_ManageConfirmTitle, message, Strings.Accounts_ManageConfirmButton, isDestructive: true)
                .ConfigureAwait(true);
            if (!confirmed)
            {
                item.SelectedAccessMode = AccessModeOptions.First(o => o.Value == AccessMode.ReadOnly);
                Report(Strings.Accounts_AccessUnchanged, isError: false);
                return;
            }
        }

        await RunAsync(async () =>
        {
            var updated = await _accounts.UpdateAsync(item.BuildSettings(), CancellationToken.None).ConfigureAwait(true);
            AccountsLog.Updated(_logger, updated.Id);
            Report(Strings.Accounts_Saved, isError: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task ToggleEnabledAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _accounts.SetEnabledAsync(item.Id, !item.IsEnabled, CancellationToken.None).ConfigureAwait(true);
            Report(item.IsEnabled ? Strings.Accounts_Disabled : Strings.Accounts_Enabled, isError: false);
        }).ConfigureAwait(true);
    }

    /// <summary>Credentials are never copied (handled by the account service).</summary>
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task DuplicateAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var copy = await _accounts.DuplicateAsync(item.Id, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            SelectedItem = Items.FirstOrDefault(i => i.Id == copy.Id) ?? SelectedItem;
            Report(Strings.Accounts_Duplicated, isError: false);
        }, reload: false).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task RemoveAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
                Strings.Accounts_RemoveTitle,
                UiCulture.Format(Strings.Accounts_RemoveMessage, item.OriginalName),
                Strings.Accounts_RemoveButton,
                isDestructive: true)
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await RunAsync(async () =>
        {
            try
            {
                await _accounts.RemoveAsync(item.Id, CancellationToken.None).ConfigureAwait(true);
                Report(Strings.Accounts_Removed, isError: false);
            }
            catch (AccountCleanupException ex)
            {
                // The account is gone from the configuration; some cleanup steps failed.
                AccountsLog.CleanupIncomplete(_logger, ex.AccountId, ex.FailedSteps.Count);
                Report(UiCulture.Format(Strings.Accounts_RemoveIncomplete, string.Join("; ", ex.Steps.Select(DisplayFormat.CleanupStep))), isError: true);
            }
        }).ConfigureAwait(true);
    }

    /// <summary>Starts the add-account flow (<see cref="IAccountWizardLauncher"/>) and selects the new account.</summary>
    [RelayCommand]
    private async Task AddAccountAsync()
    {
        await RunAsync(async () =>
        {
            var added = await _wizard.AddAccountAsync(CancellationToken.None).ConfigureAwait(true);
            if (added is null)
            {
                return;
            }

            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            SelectedItem = Items.FirstOrDefault(i => i.Id == added.Id) ?? SelectedItem;
            Report(Strings.Accounts_Added, isError: false);
        }, reload: false).ConfigureAwait(true);
    }

    private bool CanTestConnection() => SelectedItem is { CanTestConnection: true };

    /// <summary>
    /// Tests the selected account with its stored credentials on a separate, short-lived connection. For IMAP the folder
    /// list is loaded as well, so the monitored folders can be edited.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        item.BeginTest();
        ConnectionTestOutcome outcome;
        try
        {
            outcome = await _tester.TestAsync(item.Settings, password: null, listFolders: item.IsImap, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            outcome = ConnectionTestOutcome.Failed(ProviderErrorCategory.Unknown, null);
        }

        item.ApplyTest(outcome);
        Report(outcome.Success ? Strings.Wizard_Test_SuccessTitle : Strings.Wizard_Test_FailedTitle, isError: !outcome.Success);
    }

    private bool CanChangePassword() => SelectedItem is { IsPasswordAccount: true };

    [RelayCommand(CanExecute = nameof(CanChangePassword))]
    private void BeginChangePassword()
    {
        if (SelectedItem is { } item)
        {
            item.NewPassword = string.Empty;
            item.IsChangingPassword = true;
        }
    }

    [RelayCommand]
    private void CancelChangePassword()
    {
        if (SelectedItem is { } item)
        {
            item.NewPassword = string.Empty;
            item.IsChangingPassword = false;
        }
    }

    /// <summary>
    /// Stores the new password in the secret store (<see cref="IAccountService.SetPasswordAsync"/>). Fails closed: when the
    /// store is unavailable or locked nothing is saved and the user is told why.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChangePassword))]
    private async Task SavePasswordAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        if (item.NewPassword.Length == 0)
        {
            Report(Strings.Wizard_Error_PasswordRequired, isError: true);
            return;
        }

        if (item.NewPassword.Length > AccountWizardViewModel.MaxPasswordLength)
        {
            Report(Strings.Wizard_Error_PasswordTooLong, isError: true);
            return;
        }

        SecretStoreStatus status;
        try
        {
            status = await _secretStore.GetStatusAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            status = new SecretStoreStatus(SecretStoreAvailability.Unavailable, string.Empty, null);
        }

        if (status.Availability != SecretStoreAvailability.Available)
        {
            Report(status.Availability == SecretStoreAvailability.Locked ? Strings.Accounts_PasswordStoreLocked : Strings.Accounts_PasswordStoreUnavailable, isError: true);
            return;
        }

        var password = Encoding.UTF8.GetBytes(item.NewPassword);
        var accountId = item.Id;
        try
        {
            await RunAsync(async () =>
            {
                try
                {
                    await _accounts.SetPasswordAsync(accountId, password, CancellationToken.None).ConfigureAwait(true);
                    AccountsLog.PasswordChanged(_logger, accountId);
                    Report(Strings.Accounts_PasswordSaved, isError: false);
                }
                catch (SecretStoreException ex)
                {
                    AccountsLog.Failed(_logger, ex.GetType().Name);
                    Report(Strings.Accounts_PasswordStoreUnavailable, isError: true);
                }
            }).ConfigureAwait(true);
        }
        finally
        {
            Array.Clear(password);
            item.NewPassword = string.Empty;
            item.IsChangingPassword = false;
        }
    }

    private bool CanSignInAgain() => SelectedItem is { CanSignIn: true } && _oauth is { IsSignInSupported: true };

    /// <summary>
    /// Runs the interactive sign-in for the selected OAuth account. An account that was signed in before must sign in
    /// with the same identity (the provider checks it); a first sign-in (imported or signed-out account) binds the
    /// identity, unless another account already uses it, and turns monitoring on.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSignInAgain))]
    private async Task SignInAgainAsync()
    {
        if (SelectedItem is not { OAuthChoice: { } choice } item || _oauth is null)
        {
            return;
        }

        if (choice.RequiresBroadScope
            && !await _dialogs.ConfirmAsync(Strings.Wizard_SignIn_BroadScopeTitle, Strings.Wizard_SignIn_BroadScopeText, Strings.Wizard_SignIn_Button, isDestructive: false).ConfigureAwait(true))
        {
            return;
        }

        var settings = item.Settings;
        var previous = settings.Authentication.OAuth?.ProviderAccountId;
        item.IsSigningIn = true;
        try
        {
            var result = await _oauth.SignInAsync(choice, settings.AccessMode, settings.EmailAddress ?? settings.UserName, previous, CancellationToken.None).ConfigureAwait(true);
            var accounts = await _accounts.GetAccountsAsync(CancellationToken.None).ConfigureAwait(true);
            if (OAuthSignInService.IsBoundToOtherAccount(accounts, choice.Registration.Id, result.ProviderAccountId, settings.Id))
            {
                AccountsLog.SignInIdentityInUse(_logger, settings.Id);
                Report(Strings.Accounts_SignIn_IdentityInUse, isError: true);
                return;
            }

            var updated = settings with
            {
                Authentication = settings.Authentication with
                {
                    OAuth = settings.Authentication.OAuth! with { ProviderAccountId = result.ProviderAccountId },
                },
                IsEnabled = previous is null || settings.IsEnabled,
            };
            await RunAsync(async () =>
            {
                await _accounts.UpdateAsync(updated, CancellationToken.None).ConfigureAwait(true);
                AccountsLog.SignedIn(_logger, settings.Id);
                Report(updated.IsEnabled ? Strings.Accounts_SignedInStatus : Strings.Accounts_SignedInPausedStatus, isError: false);
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is TokenAcquisitionException or SecretStoreException or OperationCanceledException)
        {
            AccountsLog.SignInFailed(_logger, ex is TokenAcquisitionException token ? token.Kind.ToString() : ex.GetType().Name);
            Report(OAuthTexts.Failure(ex, choice.DisplayName), isError: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            Report(Strings.OAuth_Error_Unknown, isError: true);
        }
        finally
        {
            item.IsSigningIn = false;
        }
    }

    private bool CanSignOut() => SelectedItem is { IsSignedIn: true } && _oauth is { IsSignInSupported: true };

    /// <summary>
    /// Signs the selected account out: removes its stored sign-in (and revokes the grant where the provider supports it),
    /// then forgets the bound identity and pauses monitoring. The confirmation explains what the provider does.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private async Task SignOutAsync()
    {
        if (SelectedItem is not { IsSignedIn: true } item || _oauth is null)
        {
            return;
        }

        var settings = item.Settings;
        var oauth = settings.Authentication.OAuth!;
        var family = item.OAuthChoice?.Family ?? OAuthProviderFamily.Other;
        var message = OAuthTexts.SignOutExplanation(family, item.OAuthChoice?.Registration);
        try
        {
            var accounts = await _accounts.GetAccountsAsync(CancellationToken.None).ConfigureAwait(true);
            var shared = accounts.Count(a => a.Id != settings.Id
                && a.Authentication.OAuth is { } other
                && string.Equals(other.RegistrationId, oauth.RegistrationId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.ProviderAccountId, oauth.ProviderAccountId, StringComparison.Ordinal));
            if (shared > 0)
            {
                message += Environment.NewLine + Environment.NewLine + UiCulture.Format(Strings.Accounts_SignOut_Shared, shared);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
        }

        if (!await _dialogs.ConfirmAsync(Strings.Accounts_SignOut_Title, message, Strings.Accounts_SignOut, isDestructive: true).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await _oauth.SignOutAsync(settings, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is TokenAcquisitionException or SecretStoreException)
        {
            // Nothing was changed locally: the stored sign-in may still exist, so the binding is kept.
            AccountsLog.SignOutFailed(_logger, ex.GetType().Name);
            Report(OAuthTexts.Failure(ex, item.OAuthChoice?.DisplayName ?? string.Empty), isError: true);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.SignOutFailed(_logger, ex.GetType().Name);
            Report(Strings.OAuth_Error_Unknown, isError: true);
            return;
        }

        var updated = settings with
        {
            Authentication = settings.Authentication with { OAuth = oauth with { ProviderAccountId = null } },
            IsEnabled = false,
        };
        await RunAsync(async () =>
        {
            await _accounts.UpdateAsync(updated, CancellationToken.None).ConfigureAwait(true);
            AccountsLog.SignedOut(_logger, settings.Id);
            Report(Strings.Accounts_SignedOutStatus, isError: false);
        }).ConfigureAwait(true);
    }

    private async Task RunAsync(Func<Task> action, bool reload = true)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (AccountValidationException ex)
        {
            Report(string.Join(" ", ex.Codes.Select(DisplayFormat.ValidationError)), isError: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            Report(Strings.Accounts_Error, isError: true);
        }

        if (reload)
        {
            try
            {
                await LoadAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AccountsLog.Failed(_logger, ex.GetType().Name);
            }
        }
    }

    private void Report(string text, bool isError)
    {
        StatusText = text;
        IsError = isError;
    }
}

/// <summary>Editable copy of one account's settings, with its connection summary and last connection test.</summary>
internal sealed partial class AccountEditorViewModel : ObservableObject
{
    private readonly AccountSettings _settings;

    public AccountEditorViewModel(AccountSettings settings, IReadOnlyList<Option<AccessMode>> accessModes, OAuthChoice? oauthChoice = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(accessModes);
        _settings = settings;
        OAuthChoice = oauthChoice;
        OriginalName = DisplayTextSanitizer.CleanSingleLine(settings.DisplayName, 100);
        DisplayName = settings.DisplayName;
        SelectedAccessMode = accessModes.First(o => o.Value == settings.AccessMode);
        PollIntervalMinutes = (decimal)Math.Round(settings.PollInterval.TotalMinutes);
        SelectedColor = AccountsViewModel.Palette.FirstOrDefault(c => string.Equals(c.Hex, settings.Color, StringComparison.OrdinalIgnoreCase))
            ?? (settings.Color is not null && Color.TryParse(settings.Color, out _) ? new ColorOption(settings.Color.ToUpperInvariant()) : null);

        FolderDisplayOptions =
        [
            new Option<FolderDisplayMode>(FolderDisplayMode.FolderTree, Strings.View_FolderDisplay_Tree),
            new Option<FolderDisplayMode>(FolderDisplayMode.Flat, Strings.View_FolderDisplay_Flat),
        ];
        ReadFilterOptions =
        [
            new Option<ReadStateFilter>(ReadStateFilter.All, Strings.View_ReadFilter_All),
            new Option<ReadStateFilter>(ReadStateFilter.UnreadOnly, Strings.View_ReadFilter_Unread),
            new Option<ReadStateFilter>(ReadStateFilter.ReadOnly, Strings.View_ReadFilter_Read),
        ];
        var view = AccountNodeViewModel.Normalize(settings.View);
        SelectedFolderDisplay = FolderDisplayOptions.First(o => o.Value == view.FolderDisplay);
        SelectedReadFilter = ReadFilterOptions.First(o => o.Value == view.ReadFilter);
        FlaggedOnly = view.FlaggedOnly;
        MonitorAllFolders = settings.MonitorAllFolders;
        IncludeTrash = settings.AllFolders.IncludeTrash;
        IncludeJunk = settings.AllFolders.IncludeJunk;
        IncludeDrafts = settings.AllFolders.IncludeDrafts;
        IncludeSent = settings.AllFolders.IncludeSent;
    }

    // ----- View (main window) ---------------------------------------------------------------------

    public IReadOnlyList<Option<FolderDisplayMode>> FolderDisplayOptions { get; }

    public IReadOnlyList<Option<ReadStateFilter>> ReadFilterOptions { get; }

    [ObservableProperty]
    public partial Option<FolderDisplayMode> SelectedFolderDisplay { get; set; }

    [ObservableProperty]
    public partial Option<ReadStateFilter> SelectedReadFilter { get; set; }

    [ObservableProperty]
    public partial bool FlaggedOnly { get; set; }

    /// <summary>Folder display, read filter and "flagged only" apply (not POP3: no folders, read state or flags on the server).</summary>
    public bool HasViewOptions => !IsPop3;

    // ----- Monitor all folders (IMAP) ---------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExplicitFolderSelectionEnabled))]
    public partial bool MonitorAllFolders { get; set; }

    [ObservableProperty]
    public partial bool IncludeTrash { get; set; }

    [ObservableProperty]
    public partial bool IncludeJunk { get; set; }

    [ObservableProperty]
    public partial bool IncludeDrafts { get; set; }

    [ObservableProperty]
    public partial bool IncludeSent { get; set; }

    /// <summary>The single-folder checklist is used only while "monitor all folders" is off.</summary>
    public bool IsExplicitFolderSelectionEnabled => !MonitorAllFolders;

    public static string MonitorAllFoldersHelp => UiCulture.Format(Strings.Accounts_MonitorAllHelp, MonitoredFolderSelection.MaxFolders);

    public AccountId Id => _settings.Id;

    /// <summary>The stored settings this editor was created from.</summary>
    public AccountSettings Settings => _settings;

    public bool IsImap => _settings.Protocol == MailProtocol.Imap;

    public bool IsPop3 => _settings.Protocol == MailProtocol.Pop3;

    public bool CanTestConnection => _settings.Protocol is MailProtocol.Imap or MailProtocol.Pop3 or MailProtocol.Mock;

    /// <summary>The account signs in with a password or app password (which can be changed here).</summary>
    public bool IsPasswordAccount => _settings.Authentication.Kind is AuthenticationKind.Password or AuthenticationKind.AppPassword;

    public string PasswordStateText => _settings.Authentication.PasswordReference is not null
        ? Strings.Accounts_PasswordStored
        : Strings.Accounts_PasswordMissing;

    public bool IsPasswordMissing => IsPasswordAccount && _settings.Authentication.PasswordReference is null;

    [ObservableProperty]
    public partial bool IsChangingPassword { get; set; }

    // ----- Modern sign-in (OAuth) --------------------------------------------------------------------

    /// <summary>The registration and resource the account signs in with; null for other accounts or a missing registration.</summary>
    public OAuthChoice? OAuthChoice { get; }

    public bool IsOAuthAccount => _settings.Authentication.Kind == AuthenticationKind.OAuth2;

    /// <summary>The account is bound to a provider identity (it has signed in).</summary>
    public bool IsSignedIn => IsOAuthAccount && !string.IsNullOrEmpty(_settings.Authentication.OAuth?.ProviderAccountId);

    /// <summary>An OAuth account that has never signed in (for example imported) or was signed out.</summary>
    public bool IsSignInMissing => IsOAuthAccount && !IsSignedIn;

    /// <summary>The registration exists, has a client ID and this build implements its sign-in.</summary>
    public bool CanSignIn => IsOAuthAccount && OAuthChoice is { CanSignIn: true };

    public string SignInStateText => !IsOAuthAccount ? string.Empty
        : IsSignedIn ? Strings.Accounts_SignedIn
        : CanSignIn ? Strings.Accounts_NotSignedIn
        : OAuthChoice is null ? UiCulture.Format(Strings.Accounts_RegistrationMissing, DisplayTextSanitizer.CleanSingleLine(_settings.Authentication.OAuth?.RegistrationId, 64))
        : Strings.Accounts_SignInUnavailable;

    public string SignInButtonText => IsSignedIn ? Strings.Accounts_SignInAgain : Strings.Accounts_SignIn;

    public string RegistrationText => OAuthChoice?.Label ?? DisplayTextSanitizer.CleanSingleLine(_settings.Authentication.OAuth?.RegistrationId, 64);

    public string SignInHostText => OAuthChoice?.AuthorizationHost ?? Strings.Accounts_NotApplicable;

    [ObservableProperty]
    public partial bool IsSigningIn { get; set; }

    /// <summary>The account cannot run until the user enters a password or signs in.</summary>
    public bool NeedsAttention => IsPasswordMissing || IsSignInMissing;

    public string AttentionText => IsSignInMissing ? Strings.Accounts_Badge_SignIn : Strings.Accounts_Badge_Password;

    public string AttentionToolTip => IsSignInMissing ? Strings.Accounts_Badge_SignInTip : Strings.Accounts_Badge_PasswordTip;

    /// <summary>New password typed in the detail pane; held only in memory and cleared after saving.</summary>
    [ObservableProperty]
    public partial string NewPassword { get; set; } = string.Empty;

    // ----- Connection test ------------------------------------------------------------------------

    [ObservableProperty]
    public partial bool IsTesting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestFailed))]
    public partial bool HasTestResult { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestFailed))]
    public partial bool TestSucceeded { get; set; }

    public bool TestFailed => HasTestResult && !TestSucceeded;

    [ObservableProperty]
    public partial string TestMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestHint))]
    public partial string TestHint { get; set; } = string.Empty;

    public bool HasTestHint => TestHint.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCertificate))]
    public partial TlsFailureDetails? Certificate { get; set; }

    public bool HasCertificate => Certificate is not null;

    public ObservableCollection<CapabilityItem> CapabilityItems { get; } = [];

    // ----- Monitored folders (IMAP) -----------------------------------------------------------------

    public ObservableCollection<FolderChoiceViewModel> Folders { get; } = [];

    [ObservableProperty]
    public partial bool HasLoadedFolders { get; set; }

    /// <summary>The folders monitored now (identifiers as stored; the inbox when none are configured).</summary>
    public string MonitoredFoldersText => UiCulture.Format(
        Strings.Accounts_FoldersCurrent,
        _settings.MonitoredFolders.Count == 0
            ? Strings.Wizard_Summary_Inbox
            : string.Join(", ", _settings.MonitoredFolders.Select(f => DisplayTextSanitizer.CleanSingleLine(f, 100))));

    internal void BeginTest()
    {
        IsTesting = true;
        HasTestResult = false;
        TestMessage = TestHint = string.Empty;
        Certificate = null;
        CapabilityItems.Clear();
    }

    internal void ApplyTest(ConnectionTestOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        IsTesting = false;
        HasTestResult = true;
        TestSucceeded = outcome.Success;
        CapabilityItems.Clear();
        if (outcome.Success)
        {
            TestMessage = UiCulture.Format(Strings.Wizard_Test_SuccessText, DisplayTextSanitizer.CleanSingleLine(_settings.Server?.Host ?? OriginalName, 255));
            TestHint = string.Empty;
            Certificate = null;
            foreach (var item in CapabilityItem.Describe(_settings.Protocol, outcome.Capabilities))
            {
                CapabilityItems.Add(item);
            }

            if (IsImap && outcome.Capabilities.HasFlag(ProviderCapabilities.Folders))
            {
                SetFolders(outcome.Folders, outcome.FolderListFailed);
            }

            return;
        }

        var category = outcome.ErrorCategory ?? ProviderErrorCategory.Unknown;
        TestMessage = DisplayFormat.ErrorCategory(category);
        TestHint = ConnectionTestTexts.Hint(category, hasHelpLink: false);
        Certificate = category == ProviderErrorCategory.TlsFailure && TlsFailureDetails.TryParse(outcome.Detail, out var details) ? details : null;
    }

    private void SetFolders(IReadOnlyList<MailFolder> folders, bool listFailed)
    {
        Folders.Clear();
        if (listFailed)
        {
            HasLoadedFolders = false;
            return;
        }

        var monitored = _settings.MonitoredFolders.ToHashSet(StringComparer.Ordinal);
        foreach (var folder in folders.OrderBy(f => f.Role == FolderRole.Inbox ? 0 : 1).ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var selected = monitored.Count == 0 ? folder.Role == FolderRole.Inbox : monitored.Contains(folder.Id);
            Folders.Add(new FolderChoiceViewModel(folder, selected));
        }

        HasLoadedFolders = Folders.Count > 0;
    }

    public string OriginalName { get; }

    public bool IsEnabled => _settings.IsEnabled;

    public string ProtocolText => DisplayFormat.Protocol(_settings.Protocol);

    public bool IsReadOnlyAccess => _settings.AccessMode == AccessMode.ReadOnly;

    /// <summary>Second line of the list item: account type and stored access mode.</summary>
    public string CaptionText => ProtocolText + " · "
        + (_settings.AccessMode == AccessMode.ReadOnly ? Strings.AccessMode_ReadOnly : Strings.Accounts_AccessManageShort);

    /// <summary>Caption under the name in the account list: account type, plus the state when monitoring is off.</summary>
    public string ListCaptionText => IsEnabled ? ProtocolText : ProtocolText + " · " + Strings.Accounts_StateDisabled;

    /// <summary>List status icon: paused for a disabled account, a lock for a read-only one, otherwise none.</summary>
    public string? StatusIconKey => !IsEnabled ? IconKeys.Pause : IsReadOnlyAccess ? IconKeys.LockClosed : null;

    public bool HasStatusIcon => StatusIconKey is not null;

    public string StatusToolTip => !IsEnabled ? Strings.Accounts_StateDisabledLong
        : IsReadOnlyAccess ? Strings.AccessMode_ReadOnly : Strings.Accounts_StateEnabledLong;

    public string AutomationName => NeedsAttention
        ? $"{OriginalName}, {CaptionText}, {EnabledText}, {AttentionText}"
        : $"{OriginalName}, {CaptionText}, {EnabledText}";

    public string ServerText => _settings.Server is { } server
        ? DisplayTextSanitizer.CleanSingleLine(server.Host, 255) + ":" + server.Port.ToString(CultureInfo.InvariantCulture)
        : Strings.Accounts_NotApplicable;

    public string SecurityText => _settings.Server is { } server ? DisplayFormat.TransportSecurity(server.Security) : Strings.Accounts_NotApplicable;

    public string UserNameText
    {
        get
        {
            var user = DisplayTextSanitizer.CleanSingleLine(_settings.UserName ?? _settings.EmailAddress, 320);
            return user.Length > 0 ? user : Strings.Accounts_NotSet;
        }
    }

    public string AuthenticationText => DisplayFormat.AuthenticationKind(_settings.Authentication.Kind);

    public string EnabledText => IsEnabled ? Strings.Accounts_StateEnabled : Strings.Accounts_StateDisabled;

    public string EnabledLongText => IsEnabled ? Strings.Accounts_StateEnabledLong : Strings.Accounts_StateDisabledLong;

    public string ToggleEnabledText => IsEnabled ? Strings.Accounts_Disable : Strings.Accounts_Enable;

    public IBrush MarkerBrush => SelectedColor?.Brush ?? Brushes.Gray;

    [ObservableProperty]
    public partial string DisplayName { get; set; }

    [ObservableProperty]
    public partial Option<AccessMode> SelectedAccessMode { get; set; }

    [ObservableProperty]
    public partial decimal? PollIntervalMinutes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkerBrush))]
    public partial ColorOption? SelectedColor { get; set; }

    internal string? Validate()
    {
        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            return Strings.Accounts_Error_NameRequired;
        }

        if (DisplayName.Trim().Length > 100)
        {
            return Strings.Accounts_Error_NameTooLong;
        }

        var minimum = (decimal)AccountSettings.MinimumPollInterval.TotalMinutes;
        if (PollIntervalMinutes is not { } minutes || minutes != decimal.Truncate(minutes) || minutes < minimum || minutes > 24 * 60)
        {
            return UiCulture.Format(Strings.Accounts_Error_PollInterval, minimum, 24 * 60);
        }

        return null;
    }

    internal AccountSettings BuildSettings() => _settings with
    {
        DisplayName = DisplayName.Trim(),
        AccessMode = SelectedAccessMode.Value,
        PollInterval = TimeSpan.FromMinutes((double)(PollIntervalMinutes ?? (decimal)_settings.PollInterval.TotalMinutes)),
        Color = SelectedColor?.Hex,

        // Folders are edited only after they were loaded from the server; otherwise the stored selection is kept.
        MonitoredFolders = HasLoadedFolders ? [.. Folders.Where(f => f.IsSelected).Select(f => f.Id)] : _settings.MonitoredFolders,
        MonitorAllFolders = IsImap && MonitorAllFolders,
        AllFolders = new AllFoldersMonitoringOptions
        {
            IncludeTrash = IncludeTrash,
            IncludeJunk = IncludeJunk,
            IncludeDrafts = IncludeDrafts,
            IncludeSent = IncludeSent,
        },
        View = (_settings.View ?? new AccountViewSettings()) with
        {
            FolderDisplay = SelectedFolderDisplay.Value,
            ReadFilter = SelectedReadFilter.Value,
            FlaggedOnly = FlaggedOnly,
        },
    };
}

internal static partial class AccountsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} updated from the accounts dialog")]
    public static partial void Updated(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId} removed with {Count} incomplete cleanup step(s)")]
    public static partial void CleanupIncomplete(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account action failed ({ErrorType})")]
    public static partial void Failed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password of account {AccountId} changed from the accounts dialog")]
    public static partial void PasswordChanged(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} signed in from the accounts dialog")]
    public static partial void SignedIn(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in from the accounts dialog failed ({Reason})")]
    public static partial void SignInFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in for account {AccountId} returned an identity that another account already uses")]
    public static partial void SignInIdentityInUse(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} signed out from the accounts dialog; monitoring paused")]
    public static partial void SignedOut(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-out from the accounts dialog failed ({ErrorType})")]
    public static partial void SignOutFailed(ILogger logger, string errorType);
}
