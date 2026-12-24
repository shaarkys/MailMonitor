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
using MailMonitor.Core.AccountSetup;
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

/// <summary>A selectable account colour. Two options are equal when they name the same colour (case-insensitive).</summary>
internal sealed record ColorOption(string Hex)
{
    public IBrush Brush { get; } = new ImmutableSolidColorBrush(Color.Parse(Hex));

    /// <summary>Screen-reader name and tooltip ("Colour #2E7D32").</summary>
    public string AccessibleName => UiCulture.Format(Strings.Common_ColorSwatch, Hex);

    public bool Equals(ColorOption? other) => other is not null && string.Equals(Hex, other.Hex, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Hex);

    public override string ToString() => Hex;
}

/// <summary>
/// Account management (master-detail): rename, connection details (IMAP, POP3), access mode, poll interval, colour, monitored folders, enable/disable,
/// duplicate, remove, connection test and password change. "Add account" delegates to <see cref="IAccountWizardLauncher"/>
/// (the account wizard). Switching an account from read-only to manage needs an explicit confirmation.
/// <para>
/// Unsaved edits are never dropped silently: selecting another account (<see cref="ListSelectedItem"/>), closing the
/// window, adding or duplicating an account and opening another account from the main window first ask "Save
/// changes?" (<see cref="ConfirmLeaveAsync"/>). Actions that only reload the list (enable/disable, password, sign-in)
/// keep the edits (<see cref="AccountEditorViewModel.CopyEditsFrom"/>).
/// </para>
/// </summary>
internal sealed partial class AccountsViewModel : ObservableObject
{
    /// <summary>The account colours (<see cref="AccountColorPalette"/>, shared with the wizard).</summary>
    public static IReadOnlyList<ColorOption> Palette { get; } = [.. AccountColorPalette.Colors.Select(c => new ColorOption(c))];

    private readonly IAccountService _accounts;
    private readonly IDialogService _dialogs;
    private readonly IAccountWizardLauncher _wizard;
    private readonly IConnectionTester _tester;
    private readonly ISecretStore _secretStore;
    private readonly IOAuthSignInService? _oauth;
    private readonly IProviderPresetCatalog? _presets;
    private readonly ILogger _logger;
    private bool _navigating;

    /// <summary>The account whose edits were just stored: the following reload starts it from the saved settings.</summary>
    private AccountId? _savedAccountId;

    public AccountsViewModel(
        IAccountService accounts,
        IDialogService dialogs,
        IAccountWizardLauncher wizard,
        IConnectionTester tester,
        ISecretStore secretStore,
        ILogger<AccountsViewModel> logger,
        IOAuthSignInService? oauth = null,
        IProviderPresetCatalog? presets = null)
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
        _presets = presets;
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

    /// <summary>
    /// The account list's selection. Choosing another account while the shown one has unsaved edits asks first; on
    /// Cancel (or a failed save) the list returns to the edited account. Programmatic changes use <see cref="SelectedItem"/>.
    /// </summary>
    public AccountEditorViewModel? ListSelectedItem
    {
        get => SelectedItem;
        set
        {
            if (ReferenceEquals(value, SelectedItem))
            {
                return;
            }

            if (_navigating)
            {
                // A prompt is open: keep the list on the edited account until it is answered.
                OnPropertyChanged(nameof(ListSelectedItem));
                return;
            }

            if (SelectedItem is not { IsDirty: true } || !Items.Contains(SelectedItem))
            {
                SelectedItem = value;
                return;
            }

            PendingNavigation = SwitchSelectionAsync(value);
        }
    }

    /// <summary>The last "save changes?" navigation started from the list (for tests).</summary>
    public Task PendingNavigation { get; private set; } = Task.CompletedTask;

    /// <summary>The shown account has edits that are not saved yet.</summary>
    public bool HasUnsavedChanges => SelectedItem?.IsDirty == true;

    public bool HasItems => Items.Count > 0;

    /// <summary>No account exists: the list shows its empty state.</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>Accounts exist but none is selected: the detail pane asks for a selection.</summary>
    public bool ShowSelectionPrompt => Items.Count > 0 && SelectedItem is null;

    /// <summary>The selected account can be tested (IMAP, POP3 and demo accounts).</summary>
    public bool IsConnectionTestAvailable => SelectedItem?.CanTestConnection == true;

    partial void OnSelectedItemChanged(AccountEditorViewModel? oldValue, AccountEditorViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnEditorPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnEditorPropertyChanged;
        }

        OnPropertyChanged(nameof(IsConnectionTestAvailable));
        OnPropertyChanged(nameof(ListSelectedItem));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountEditorViewModel.IsDirty))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SaveCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(AccountEditorViewModel.HasTestResult)
            && sender is AccountEditorViewModel { HasTestResult: false }
            && (StatusText == Strings.Wizard_Test_SuccessTitle || StatusText == Strings.Wizard_Test_FailedTitle))
        {
            // The connection was edited after the test: its result no longer applies.
            Report(string.Empty, isError: false);
        }
    }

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

        // Edits that are not saved survive a reload (enable/disable, password, sign-in reload the list).
        var edited = Items.Where(i => i.IsDirty && i.Id != _savedAccountId).ToDictionary(i => i.Id);
        _savedAccountId = null;
        var colors = AccountColorPalette.ResolveAccounts(accounts);
        Items.Clear();
        foreach (var account in accounts)
        {
            var choice = account.Authentication is { Kind: AuthenticationKind.OAuth2, OAuth: { } oauth } && _oauth is not null
                ? _oauth.Describe(oauth.RegistrationId, account.Protocol)
                : null;
            var editor = new AccountEditorViewModel(account, AccessModeOptions, choice, colors.GetValueOrDefault(account.Id));
            if (edited.TryGetValue(account.Id, out var previous))
            {
                editor.CopyEditsFrom(previous);
            }

            Items.Add(editor);
        }

        SelectedItem = Items.FirstOrDefault(i => i.Id == selectedId) ?? Items.FirstOrDefault();
    }

    /// <summary>
    /// Selects the account (navigation context menu "Account settings") after asking about unsaved edits of the shown
    /// account. Returns false when it does not exist or the user stayed on the edited account.
    /// </summary>
    public async Task<bool> SelectAccountAsync(AccountId accountId)
    {
        if (Items.FirstOrDefault(i => i.Id == accountId) is null)
        {
            return false;
        }

        if (SelectedItem?.Id != accountId && !await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return false;
        }

        // A save reloads the list: look the account up again.
        if (Items.FirstOrDefault(i => i.Id == accountId) is not { } item)
        {
            return false;
        }

        SelectedItem = item;
        return true;
    }

    /// <summary>
    /// Asks what happens to unsaved edits of the shown account before it is left (another account, closing the window,
    /// the wizard). Save runs the same validation and confirmations as the Save button; Don't save reverts the editor;
    /// Cancel stays. Returns true when the caller may continue. Nothing is asked when there are no edits.
    /// </summary>
    public async Task<bool> ConfirmLeaveAsync()
    {
        if (SelectedItem is not { IsDirty: true } item || !Items.Contains(item))
        {
            return true;
        }

        if (_navigating)
        {
            return false;
        }

        _navigating = true;
        try
        {
            var choice = await _dialogs.AskUnsavedChangesAsync(
                    Strings.Unsaved_Title,
                    UiCulture.Format(Strings.Accounts_UnsavedMessage, item.OriginalName))
                .ConfigureAwait(true);
            switch (choice)
            {
                case UnsavedChangesChoice.Save:
                    return await SaveEditorAsync(item).ConfigureAwait(true);
                case UnsavedChangesChoice.Discard:
                    item.RevertEdits();
                    return true;
                default:
                    return false;
            }
        }
        finally
        {
            _navigating = false;
        }
    }

    private async Task SwitchSelectionAsync(AccountEditorViewModel? target)
    {
        var leave = await ConfirmLeaveAsync().ConfigureAwait(true);

        // Let the list finish the selection change it is processing before it is moved again.
        await Task.Yield();
        if (leave)
        {
            // A save reloads the list, which replaces the editors.
            SelectedItem = target is null ? null : Items.FirstOrDefault(i => i.Id == target.Id) ?? SelectedItem;
        }

        // Moves the list back to the edited account (Cancel, failed save), or confirms the new selection.
        OnPropertyChanged(nameof(ListSelectedItem));
    }

    private bool CanEdit() => SelectedItem is not null;

    private bool CanSave() => SelectedItem is { IsDirty: true };

    /// <summary>Saves the shown account's edits, including a new password typed but not saved yet. Enabled only with unsaved edits.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (SelectedItem is { } item)
        {
            await SaveEditorAsync(item).ConfigureAwait(true);
        }
    }

    /// <summary>Validates and saves one editor; true when everything pending was saved.</summary>
    private async Task<bool> SaveEditorAsync(AccountEditorViewModel item)
    {
        if ((item.Validate() ?? item.ValidateConnection(_presets)) is { } error)
        {
            Report(error, isError: true);
            return false;
        }

        if (item is { IsPasswordRequired: true, HasPendingPassword: false })
        {
            Report(DisplayFormat.ValidationError(AccountValidationError.PasswordRequiredForHostChange), isError: true);
            return false;
        }

        if (item.HasPendingPassword && ValidatePassword(item) is { } passwordError)
        {
            Report(passwordError, isError: true);
            return false;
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
                return false;
            }
        }

        // Another host or user name may be another mailbox: its local message state is dropped, so the user is told first.
        if (item.ResetsMailbox
            && !await _dialogs.ConfirmAsync(
                    Strings.Accounts_ResetConfirm_Title,
                    UiCulture.Format(Strings.Accounts_ResetConfirm_Message, item.OriginalName),
                    Strings.Accounts_ResetConfirm_Button,
                    isDestructive: true)
                .ConfigureAwait(true))
        {
            Report(Strings.Accounts_NotSaved, isError: false);
            return false;
        }

        var accountId = item.Id;
        if (item.HasSettingsChanges && item.HasPendingPassword)
        {
            return await SaveWithPasswordAsync(item).ConfigureAwait(true);
        }

        if (item.HasSettingsChanges)
        {
            var saved = await RunAsync(
                async () =>
                {
                    var updated = await _accounts.UpdateAsync(item.BuildSettings(), CancellationToken.None).ConfigureAwait(true);
                    _savedAccountId = updated.Id;
                    AccountsLog.Updated(_logger, updated.Id);
                    Report(item.SavedText, isError: false);
                }).ConfigureAwait(true);
            if (!saved)
            {
                return false;
            }
        }

        if (item.HasPendingPassword)
        {
            return await SavePasswordCoreAsync(item).ConfigureAwait(true);
        }

        // The reload replaced the editor; the new one starts from the saved settings.
        return Items.FirstOrDefault(i => i.Id == accountId) is not { IsDirty: true };
    }

    /// <summary>
    /// Saves changed settings and the typed password in one step (<see cref="IAccountService.UpdateWithPasswordAsync"/>):
    /// when the password cannot be stored, the settings are not changed either and all edits stay in the editor.
    /// </summary>
    private async Task<bool> SaveWithPasswordAsync(AccountEditorViewModel item)
    {
        if (!await CheckSecretStoreAsync().ConfigureAwait(true))
        {
            return false;
        }

        var password = Encoding.UTF8.GetBytes(item.NewPassword);
        var savedText = item.SavedText; // before the password is cleared, which voids the test result
        var stored = false;
        try
        {
            await RunAsync(async () =>
            {
                try
                {
                    var updated = await _accounts.UpdateWithPasswordAsync(item.BuildSettings(), password, CancellationToken.None).ConfigureAwait(true);
                    _savedAccountId = updated.Id;
                    item.NewPassword = string.Empty;
                    AccountsLog.Updated(_logger, updated.Id);
                    AccountsLog.PasswordChanged(_logger, updated.Id);
                    Report(savedText, isError: false);
                    stored = true;
                }
                catch (AccountCleanupException ex)
                {
                    // Settings and password are saved and active; only the previous password is still in the store.
                    _savedAccountId = ex.AccountId;
                    item.NewPassword = string.Empty;
                    AccountsLog.CleanupIncompleteAfterUpdate(_logger, ex.AccountId, ex.FailedSteps.Count);
                    Report(
                        savedText + " " + UiCulture.Format(Strings.Accounts_SavedIncomplete, string.Join("; ", ex.Steps.Select(DisplayFormat.CleanupStep))),
                        isError: true);
                    stored = true;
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
        }

        return stored;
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

        // The copy is made from the stored settings and selected afterwards: unsaved edits are saved or dropped first.
        if (!await ConfirmLeaveAsync().ConfigureAwait(true))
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
        // The new account is selected afterwards: unsaved edits are saved or dropped first.
        if (!await ConfirmLeaveAsync().ConfigureAwait(true))
        {
            return;
        }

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
    /// Tests the shown (possibly edited) connection details on a separate, short-lived connection; nothing is saved. A typed
    /// password is used for the test only, otherwise the stored credentials are, unless the host changed: then a typed
    /// password is required. For IMAP the folder list is loaded as well, so the monitored folders can be edited.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        if (SelectedItem is not { } item)
        {
            return;
        }

        var problem = item.ValidateConnection(_presets)
            ?? (item.HasPendingPassword ? ValidatePassword(item)
                : item.IsPasswordRequired ? DisplayFormat.ValidationError(AccountValidationError.PasswordRequiredForHostChange)
                : null);
        if (problem is not null)
        {
            Report(problem, isError: true);
            return;
        }

        var settings = item.BuildConnection();
        var password = item.HasPendingPassword ? Encoding.UTF8.GetBytes(item.NewPassword) : null;
        item.BeginTest();
        ConnectionTestOutcome outcome;
        try
        {
            // Explicit: a null array would convert to an empty password instead of "use the stored one".
            var typed = password is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(password);
            outcome = await _tester.TestAsync(settings, typed, listFolders: item.IsImap, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AccountsLog.Failed(_logger, ex.GetType().Name);
            outcome = ConnectionTestOutcome.Failed(ProviderErrorCategory.Unknown, null);
        }
        finally
        {
            Array.Clear(password ?? []);
        }

        if (!item.ApplyTest(outcome, settings))
        {
            // Edited while the test ran: the result is not about the settings shown now.
            Report(Strings.Accounts_ConnectionNotTested, isError: false);
            return;
        }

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

        if (item.HasConnectionChanges)
        {
            // The typed password is meant for the edited connection: storing it alone would send it to the old server.
            await SaveEditorAsync(item).ConfigureAwait(true);
            return;
        }

        if (ValidatePassword(item) is { } error)
        {
            Report(error, isError: true);
            return;
        }

        await SavePasswordCoreAsync(item).ConfigureAwait(true);
    }

    private static string? ValidatePassword(AccountEditorViewModel item) =>
        item.NewPassword.Length == 0 ? Strings.Wizard_Error_PasswordRequired
        : item.NewPassword.Length > AccountWizardViewModel.MaxPasswordLength ? Strings.Wizard_Error_PasswordTooLong
        : null;

    /// <summary>Reports a missing or locked secret store; true when a password can be stored.</summary>
    private async Task<bool> CheckSecretStoreAsync()
    {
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

        if (status.Availability == SecretStoreAvailability.Available)
        {
            return true;
        }

        Report(status.Availability == SecretStoreAvailability.Locked ? Strings.Accounts_PasswordStoreLocked : Strings.Accounts_PasswordStoreUnavailable, isError: true);
        return false;
    }

    /// <summary>
    /// Stores the typed password; true when it was saved. When the store is unavailable the typed text is kept (nothing
    /// was attempted); otherwise it is cleared, whatever the outcome.
    /// </summary>
    private async Task<bool> SavePasswordCoreAsync(AccountEditorViewModel item)
    {
        if (!await CheckSecretStoreAsync().ConfigureAwait(true))
        {
            return false;
        }

        var password = Encoding.UTF8.GetBytes(item.NewPassword);
        var accountId = item.Id;

        // Cleared before the list reloads, so the typed password is not carried into the new editor.
        item.NewPassword = string.Empty;
        item.IsChangingPassword = false;
        var stored = false;
        try
        {
            await RunAsync(async () =>
            {
                try
                {
                    await _accounts.SetPasswordAsync(accountId, password, CancellationToken.None).ConfigureAwait(true);
                    AccountsLog.PasswordChanged(_logger, accountId);
                    Report(UiCulture.Format(Strings.Accounts_PasswordSaved, item.OriginalName), isError: false);
                    stored = true;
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
        }

        return stored;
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

    /// <summary>Runs an account action, reports failures and reloads the list; true when the action did not throw.</summary>
    private async Task<bool> RunAsync(Func<Task> action, bool reload = true)
    {
        var succeeded = false;
        try
        {
            await action().ConfigureAwait(true);
            succeeded = true;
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

        return succeeded;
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
    /// <summary>Editable properties whose change can make the editor dirty.</summary>
    private static readonly HashSet<string> TrackedProperties =
    [
        nameof(DisplayName), nameof(SelectedAccessMode), nameof(PollIntervalMinutes), nameof(SelectedColor), nameof(SelectedSound),
        nameof(SelectedFolderDisplay), nameof(SelectedReadFilter), nameof(FlaggedOnly), nameof(GroupByFolder), nameof(MonitorAllFolders),
        nameof(IncludeTrash), nameof(IncludeJunk), nameof(IncludeDrafts), nameof(IncludeSent),
        nameof(NewPassword), nameof(IsChangingPassword), nameof(HasLoadedFolders),
        nameof(Host), nameof(Port), nameof(SelectedSecurity), nameof(UserName), nameof(EmailAddress),
    ];

    /// <summary>Properties that decide what a connection test tests.</summary>
    private static readonly HashSet<string> ConnectionProperties =
    [
        nameof(Host), nameof(Port), nameof(SelectedSecurity), nameof(UserName), nameof(EmailAddress), nameof(NewPassword), nameof(IsChangingPassword),
    ];

    private readonly AccountSettings _settings;
    private readonly IReadOnlyList<Option<AccessMode>> _accessModes;
    private readonly IBrush? _fallbackBrush;
    private readonly Dictionary<string, bool> _loadedFolderSelection = new(StringComparer.Ordinal);
    private bool _tracking;

    /// <summary>The connection the shown folder list was loaded from; null without a list.</summary>
    private AccountSettings? _foldersSource;
    private int _connectionRevision;
    private int _testedRevision;

    /// <param name="settings">The stored account.</param>
    /// <param name="accessModes">The access mode options of the window (shared instances).</param>
    /// <param name="oauthChoice">The sign-in registration of an OAuth account.</param>
    /// <param name="fallbackColor">
    /// Colour shown for an account without a stored colour (<see cref="AccountColorPalette.Resolve"/>); display only, it
    /// is neither selected in the colour box nor saved.
    /// </param>
    public AccountEditorViewModel(
        AccountSettings settings,
        IReadOnlyList<Option<AccessMode>> accessModes,
        OAuthChoice? oauthChoice = null,
        string? fallbackColor = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(accessModes);
        _settings = settings;
        _accessModes = accessModes;
        _fallbackBrush = AccountColorPalette.Normalize(fallbackColor) is { } fallback ? new ImmutableSolidColorBrush(Color.Parse(fallback)) : null;
        OAuthChoice = oauthChoice;
        OriginalName = DisplayTextSanitizer.CleanSingleLine(settings.DisplayName, 100);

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
        SecurityOptions =
        [
            new Option<TransportSecurity>(TransportSecurity.ImplicitTls, Strings.Security_ImplicitTls),
            new Option<TransportSecurity>(TransportSecurity.StartTlsRequired, Strings.Security_StartTls),
        ];
        NotificationSoundOptions = SoundOptions.Account();
        SelectedSound = NotificationSoundOptions[0];
        SelectedSecurity = SecurityOptions[0];
        DisplayName = settings.DisplayName;
        SelectedAccessMode = accessModes.First(o => o.Value == settings.AccessMode);
        SelectedFolderDisplay = FolderDisplayOptions[0];
        SelectedReadFilter = ReadFilterOptions[0];
        ResetEditableFields();
        _tracking = true;
    }

    // ----- Unsaved changes ------------------------------------------------------------------------

    /// <summary>The editor differs from the stored settings, or a new password was typed but not saved.</summary>
    [ObservableProperty]
    public partial bool IsDirty { get; private set; }

    /// <summary>A setting (not the password) differs from the stored account.</summary>
    public bool HasSettingsChanges =>
        !string.Equals(DisplayName, _settings.DisplayName, StringComparison.Ordinal)
        || SelectedAccessMode.Value != _settings.AccessMode
        || HasConnectionEdits
        || PollIntervalMinutes != InitialPollMinutes
        || !Equals(SelectedColor, InitialColor())
        || SelectedSound != InitialSound
        || SelectedFolderDisplay.Value != StoredView.FolderDisplay
        || SelectedReadFilter.Value != StoredView.ReadFilter
        || FlaggedOnly != StoredView.FlaggedOnly
        || GroupByFolder != StoredView.GroupByFolder
        || !CurrentExclusions().ToHashSet(StringComparer.Ordinal).SetEquals(StoredExclusions)
        || MonitorAllFolders != _settings.MonitorAllFolders
        || IncludeTrash != _settings.AllFolders.IncludeTrash
        || IncludeJunk != _settings.AllFolders.IncludeJunk
        || IncludeDrafts != _settings.AllFolders.IncludeDrafts
        || IncludeSent != _settings.AllFolders.IncludeSent
        || Folders.Any(f => _loadedFolderSelection.TryGetValue(f.Id, out var loaded) && loaded != f.IsSelected);

    /// <summary>A new password was typed in the password box but not saved yet.</summary>
    public bool HasPendingPassword => ShowPasswordEditor && NewPassword.Length > 0;

    private AccountViewSettings StoredView => AccountNodeViewModel.Normalize(_settings.View);

    private decimal InitialPollMinutes => (decimal)Math.Round(_settings.PollInterval.TotalMinutes);

    private Option<string?> InitialSound => SoundOptions.Find(NotificationSoundOptions, _settings.Notifications.SoundName);

    private ColorOption? InitialColor() =>
        AccountsViewModel.Palette.FirstOrDefault(c => string.Equals(c.Hex, _settings.Color, StringComparison.OrdinalIgnoreCase))
        ?? (AccountColorPalette.Normalize(_settings.Color) is { } stored ? new ColorOption(stored) : null);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);
        if (!_tracking || e.PropertyName is not { } name)
        {
            return;
        }

        if (ConnectionProperties.Contains(name))
        {
            OnConnectionEdited();
        }

        if (TrackedProperties.Contains(name))
        {
            UpdateDirty();
        }
    }

    private void UpdateDirty() => IsDirty = HasSettingsChanges || HasPendingPassword;

    private void OnFolderChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_tracking && e.PropertyName == nameof(FolderChoiceViewModel.IsSelected))
        {
            UpdateDirty();
        }
    }

    /// <summary>Puts every editable field back to the stored settings ("Don't save").</summary>
    internal void RevertEdits()
    {
        _tracking = false;
        try
        {
            DisplayName = _settings.DisplayName;
            SelectedAccessMode = _accessModes.First(o => o.Value == _settings.AccessMode);
            NewPassword = string.Empty;
            IsChangingPassword = false;
            foreach (var folder in Folders)
            {
                if (_loadedFolderSelection.TryGetValue(folder.Id, out var loaded))
                {
                    folder.IsSelected = loaded;
                }
            }

            ResetEditableFields();
        }
        finally
        {
            _tracking = true;
            OnConnectionEdited();
            UpdateDirty();
        }
    }

    /// <summary>
    /// Takes over the unsaved edits of the editor this one replaces after the list was reloaded for the same account, so
    /// an action that reloads the list (enable/disable, password, sign-in) does not drop them.
    /// </summary>
    internal void CopyEditsFrom(AccountEditorViewModel previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (previous.Id != Id)
        {
            return;
        }

        DisplayName = previous.DisplayName;
        if (previous.HasConnectionEdits)
        {
            // Security before port: a security change may adjust the port.
            Host = previous.Host;
            SelectedSecurity = SecurityOptions.FirstOrDefault(o => o.Value == previous.SelectedSecurity?.Value) ?? SelectedSecurity;
            Port = previous.Port;
            UserName = previous.UserName;
            EmailAddress = previous.EmailAddress;
        }

        SelectedAccessMode = _accessModes.FirstOrDefault(o => o.Value == previous.SelectedAccessMode.Value) ?? SelectedAccessMode;
        PollIntervalMinutes = previous.PollIntervalMinutes;
        SelectedColor = previous.SelectedColor;
        SelectedSound = SoundOptions.Find(NotificationSoundOptions, previous.SelectedSound.Value);
        SelectedFolderDisplay = FolderDisplayOptions.First(o => o.Value == previous.SelectedFolderDisplay.Value);
        SelectedReadFilter = ReadFilterOptions.First(o => o.Value == previous.SelectedReadFilter.Value);
        FlaggedOnly = previous.FlaggedOnly;
        GroupByFolder = previous.GroupByFolder;
        MonitorAllFolders = previous.MonitorAllFolders;
        IncludeTrash = previous.IncludeTrash;
        IncludeJunk = previous.IncludeJunk;
        IncludeDrafts = previous.IncludeDrafts;
        IncludeSent = previous.IncludeSent;
        if (previous is { HasLoadedFolders: true, _foldersSource: { } source } && !AccountConnectionPolicy.IsDifferentMailbox(source, BuildConnection()))
        {
            ReplaceFolders(previous.Folders.Select(f => (f.Folder, f.IsSelected)), source);
        }

        RebuildExcludeChoices(previous.CurrentExclusions());

        IsChangingPassword = previous.IsChangingPassword;
        NewPassword = previous.NewPassword;
    }

    private void ResetEditableFields()
    {
        Host = InitialHost;
        SelectedSecurity = SecurityOptions.First(o => o.Value == InitialSecurity);
        Port = InitialPort;
        UserName = InitialUserName;
        EmailAddress = _settings.EmailAddress ?? string.Empty;
        PollIntervalMinutes = InitialPollMinutes;
        SelectedColor = InitialColor();
        SelectedSound = InitialSound;
        var view = StoredView;
        SelectedFolderDisplay = FolderDisplayOptions.First(o => o.Value == view.FolderDisplay);
        SelectedReadFilter = ReadFilterOptions.First(o => o.Value == view.ReadFilter);
        FlaggedOnly = view.FlaggedOnly;
        GroupByFolder = view.GroupByFolder;
        MonitorAllFolders = _settings.MonitorAllFolders;
        IncludeTrash = _settings.AllFolders.IncludeTrash;
        IncludeJunk = _settings.AllFolders.IncludeJunk;
        IncludeDrafts = _settings.AllFolders.IncludeDrafts;
        IncludeSent = _settings.AllFolders.IncludeSent;
        RebuildExcludeChoices(StoredExclusions);
    }

    // ----- Connection details (IMAP, POP3) ----------------------------------------------------------

    public IReadOnlyList<Option<TransportSecurity>> SecurityOptions { get; }

    /// <summary>User name and e-mail address can be edited (accounts with a mail server; not API and demo accounts).</summary>
    public bool CanEditSignInDetails => IsImap || IsPop3;

    /// <summary>Host, port and security can be edited. The server of an OAuth account is bound to its provider.</summary>
    public bool CanEditServer => CanEditSignInDetails && !IsOAuthAccount;

    public bool IsServerBoundToProvider => CanEditSignInDetails && IsOAuthAccount;

    [ObservableProperty]
    public partial string Host { get; set; } = string.Empty;

    [ObservableProperty]
    public partial decimal? Port { get; set; }

    [ObservableProperty]
    public partial Option<TransportSecurity> SelectedSecurity { get; set; }

    [ObservableProperty]
    public partial string UserName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EmailAddress { get; set; } = string.Empty;

    private string InitialHost => _settings.Server?.Host ?? string.Empty;

    private TransportSecurity InitialSecurity => _settings.Server?.Security ?? TransportSecurity.ImplicitTls;

    private decimal InitialPort => _settings.Server?.Port ?? AccountWizardViewModel.PortFor(_settings.Protocol, InitialSecurity);

    private string InitialUserName => AccountConnectionPolicy.LoginName(_settings);

    private bool HasServerEdits => CanEditServer
        && (!string.Equals(Host, InitialHost, StringComparison.Ordinal) || Port != InitialPort || (SelectedSecurity?.Value ?? InitialSecurity) != InitialSecurity);

    private bool HasSignInEdits => CanEditSignInDetails
        && (!string.Equals(UserName, InitialUserName, StringComparison.Ordinal)
            || !string.Equals(EmailAddress, _settings.EmailAddress ?? string.Empty, StringComparison.Ordinal));

    /// <summary>Any connection field differs from the stored account.</summary>
    private bool HasConnectionEdits => HasServerEdits || HasSignInEdits;

    /// <summary>The edited account would connect or sign in differently (not only a changed e-mail address).</summary>
    public bool HasConnectionChanges => HasConnectionEdits && AccountConnectionPolicy.IsDifferentConnection(_settings, BuildConnection());

    /// <summary>The host changed: the stored password must not be sent there, so a new one has to be typed.</summary>
    public bool IsPasswordRequired => HasServerEdits && AccountConnectionPolicy.RequiresNewPassword(_settings, BuildConnection());

    /// <summary>Saving switches the account to what may be another mailbox and resets its local message state.</summary>
    public bool ResetsMailbox => HasConnectionEdits && AccountConnectionPolicy.IsDifferentMailbox(_settings, BuildConnection());

    public bool ShowPasswordEditor => IsPasswordAccount && (IsChangingPassword || IsPasswordRequired);

    /// <summary>"Save password" stores only the password; with a changed connection both are saved together.</summary>
    public bool ShowSavePassword => IsChangingPassword && !HasConnectionChanges;

    public bool ShowCancelPassword => IsChangingPassword && !IsPasswordRequired;

    /// <summary>"Not tested, can be saved anyway"; not while the required password is missing (saving is refused then).</summary>
    public bool ShowConnectionNotTested => HasConnectionChanges && !HasTestResult && !IsTesting && (!IsPasswordRequired || NewPassword.Length > 0);

    public bool ShowConnectionTestFailed => HasConnectionChanges && TestFailed;

    /// <summary>Status after saving; says so when a changed connection was not tested successfully.</summary>
    internal string SavedText => !HasConnectionChanges || (HasTestResult && TestSucceeded) ? Strings.Accounts_Saved
        : HasTestResult ? Strings.Accounts_SavedTestFailed
        : Strings.Accounts_SavedNotTested;

    /// <summary>Suggests the default port of the chosen security unless the user (or the server) uses another port.</summary>
    partial void OnSelectedSecurityChanged(Option<TransportSecurity> oldValue, Option<TransportSecurity> newValue)
    {
        if (_tracking && oldValue is not null && newValue is not null
            && (Port is null || Port == AccountWizardViewModel.PortFor(_settings.Protocol, oldValue.Value)))
        {
            Port = AccountWizardViewModel.PortFor(_settings.Protocol, newValue.Value);
        }
    }

    partial void OnIsTestingChanged(bool value) => OnPropertyChanged(nameof(ShowConnectionNotTested));

    /// <summary>A test result is about exactly the values that were tested; any later edit makes it void.</summary>
    private void OnConnectionEdited()
    {
        if (NewPassword.Length > 0 && !ShowPasswordEditor)
        {
            // Typed for another host that was changed back: it is not a password change of the stored account.
            NewPassword = string.Empty;
        }

        _connectionRevision++;
        if (HasTestResult)
        {
            HasTestResult = false;
            Certificate = null;
            CapabilityItems.Clear();
        }

        if (_foldersSource is { } source && AccountConnectionPolicy.IsDifferentMailbox(source, BuildConnection()))
        {
            // The list belongs to another mailbox: saving it would replace the monitored folders of this one.
            ReplaceFolders([], null);
        }

        OnPropertyChanged(nameof(HasConnectionChanges));
        OnPropertyChanged(nameof(IsPasswordRequired));
        OnPropertyChanged(nameof(ResetsMailbox));
        OnPropertyChanged(nameof(ShowPasswordEditor));
        OnPropertyChanged(nameof(ShowSavePassword));
        OnPropertyChanged(nameof(ShowCancelPassword));
        OnPropertyChanged(nameof(ShowConnectionNotTested));
        OnPropertyChanged(nameof(ShowConnectionTestFailed));
    }

    /// <summary>Checks the edited connection details like the account wizard does; the localized problem or null.</summary>
    internal string? ValidateConnection(IProviderPresetCatalog? presets)
    {
        if (HasServerEdits)
        {
            if (string.IsNullOrWhiteSpace(Host))
            {
                return DisplayFormat.ValidationError(AccountValidationError.HostRequired);
            }

            if (AccountWizardViewModel.NormalizeHost(Host) is not { } host)
            {
                return Strings.Wizard_Error_InvalidHost;
            }

            if (IsPasswordRequired && presets?.IsOAuthOnlyHost(host) == true)
            {
                return Strings.Wizard_Error_OAuthOnlyHost;
            }

            if (Port is not { } port || port != decimal.Truncate(port) || port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort)
            {
                return DisplayFormat.ValidationError(AccountValidationError.PortOutOfRange);
            }
        }

        if (HasConnectionEdits && (string.IsNullOrWhiteSpace(UserName) || UserName.Trim().Any(char.IsControl)))
        {
            return Strings.Wizard_Error_UserNameRequired;
        }

        return HasSignInEdits && !string.IsNullOrWhiteSpace(EmailAddress) && !EmailAddressNormalizer.TryNormalize(EmailAddress, out _)
            ? Strings.Wizard_Error_InvalidAddress
            : null;
    }

    /// <summary>The stored account with the edited connection details; everything else as stored.</summary>
    internal AccountSettings BuildConnection()
    {
        var result = _settings;
        if (HasServerEdits)
        {
            var port = Port is { } value and >= ServerEndpoint.MinPort and <= ServerEndpoint.MaxPort ? (int)value : 0;
            result = result with
            {
                Server = new ServerEndpoint(AccountWizardViewModel.NormalizeHost(Host) ?? Host.Trim(), port, SelectedSecurity?.Value ?? InitialSecurity),
            };
        }

        if (HasSignInEdits)
        {
            // An account without a user name signs in with its address: once edited, the shown name is stored.
            result = result with
            {
                UserName = UserName.Trim(),
                EmailAddress = EmailAddressNormalizer.TryNormalize(EmailAddress, out var address) ? address.Address
                    : string.IsNullOrWhiteSpace(EmailAddress) ? null : EmailAddress.Trim(),
            };
        }

        return result;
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

    /// <summary>The message list is grouped by folder while the whole account is shown.</summary>
    [ObservableProperty]
    public partial bool GroupByFolder { get; set; }

    /// <summary>
    /// "Do not show these folders" of "monitor all folders": every folder that can be excluded once the folder list was loaded,
    /// before that only the excluded ones.
    /// </summary>
    public ObservableCollection<FolderChoiceViewModel> ExcludeChoices { get; } = [];

    public bool HasExcludeChoices => ExcludeChoices.Count > 0;

    private IReadOnlyList<string> StoredExclusions => _settings.ExcludedFolders ?? [];

    private List<string> CurrentExclusions() => [.. ExcludeChoices.Where(f => f.IsSelected).Select(f => f.Id)];

    private void RebuildExcludeChoices(IReadOnlyList<string> excluded)
    {
        var selected = excluded.ToHashSet(StringComparer.Ordinal);
        foreach (var choice in ExcludeChoices)
        {
            choice.PropertyChanged -= OnFolderChoiceChanged;
        }

        ExcludeChoices.Clear();
        var listed = Folders.Select(f => f.Folder)
            .Where(f => f.Role is not (FolderRole.Inbox or FolderRole.All)
                && (MonitoredFolderSelection.EffectiveRole(f) is FolderRole.None or FolderRole.Archive || selected.Contains(f.Id)))
            .ToList();
        var known = listed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in listed.Concat(selected.Where(id => !known.Contains(id)).Select(id => new MailFolder(id, id, FolderRole.None, FolderKind.Folder))))
        {
            var choice = new FolderChoiceViewModel(folder, selected.Contains(folder.Id));
            choice.PropertyChanged += OnFolderChoiceChanged;
            ExcludeChoices.Add(choice);
        }

        OnPropertyChanged(nameof(HasExcludeChoices));
    }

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
    [NotifyPropertyChangedFor(nameof(TestFailed), nameof(ShowConnectionNotTested), nameof(ShowConnectionTestFailed))]
    public partial bool HasTestResult { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestFailed), nameof(ShowConnectionTestFailed))]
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
        _testedRevision = _connectionRevision;
        IsTesting = true;
        HasTestResult = false;
        TestMessage = TestHint = string.Empty;
        Certificate = null;
        CapabilityItems.Clear();
    }

    /// <summary>Shows the result of testing <paramref name="tested"/>; false (nothing shown) when the connection was edited meanwhile.</summary>
    internal bool ApplyTest(ConnectionTestOutcome outcome, AccountSettings tested)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(tested);
        IsTesting = false;
        if (_testedRevision != _connectionRevision)
        {
            return false;
        }

        HasTestResult = true;
        TestSucceeded = outcome.Success;
        CapabilityItems.Clear();
        if (outcome.Success)
        {
            TestMessage = UiCulture.Format(Strings.Wizard_Test_SuccessText, DisplayTextSanitizer.CleanSingleLine(tested.Server?.Host ?? OriginalName, 255));
            TestHint = string.Empty;
            Certificate = null;
            foreach (var item in CapabilityItem.Describe(_settings.Protocol, outcome.Capabilities))
            {
                CapabilityItems.Add(item);
            }

            if (IsImap && outcome.Capabilities.HasFlag(ProviderCapabilities.Folders))
            {
                SetFolders(outcome.Folders, outcome.FolderListFailed, tested);
            }

            return true;
        }

        var category = outcome.ErrorCategory ?? ProviderErrorCategory.Unknown;
        TestMessage = DisplayFormat.ErrorCategory(category);
        TestHint = ConnectionTestTexts.Hint(category, hasHelpLink: false);
        Certificate = category == ProviderErrorCategory.TlsFailure && TlsFailureDetails.TryParse(outcome.Detail, out var details) ? details : null;
        return true;
    }

    private void SetFolders(IReadOnlyList<MailFolder> folders, bool listFailed, AccountSettings source)
    {
        if (listFailed)
        {
            ReplaceFolders([], null);
            return;
        }

        // Folders checked earlier in this editor (before a new connection test) stay checked.
        var current = Folders.ToDictionary(f => f.Id, f => f.IsSelected, StringComparer.Ordinal);
        var monitored = _settings.MonitoredFolders.ToHashSet(StringComparer.Ordinal);
        ReplaceFolders(folders
            .OrderBy(f => f.Role == FolderRole.Inbox ? 0 : 1)
            .ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => (f, current.TryGetValue(f.Id, out var chosen) ? chosen : StoredSelection(f, monitored))), source);
    }

    private static bool StoredSelection(MailFolder folder, HashSet<string> monitored) =>
        monitored.Count == 0 ? folder.Role == FolderRole.Inbox : monitored.Contains(folder.Id);

    /// <summary>Shows the folder list of <paramref name="source"/>; the stored selection is the baseline for <see cref="IsDirty"/>.</summary>
    private void ReplaceFolders(IEnumerable<(MailFolder Folder, bool IsSelected)> folders, AccountSettings? source)
    {
        foreach (var folder in Folders)
        {
            folder.PropertyChanged -= OnFolderChoiceChanged;
        }

        Folders.Clear();
        _loadedFolderSelection.Clear();
        var monitored = _settings.MonitoredFolders.ToHashSet(StringComparer.Ordinal);
        foreach (var (folder, selected) in folders)
        {
            var choice = new FolderChoiceViewModel(folder, selected);
            choice.PropertyChanged += OnFolderChoiceChanged;
            Folders.Add(choice);
            _loadedFolderSelection[folder.Id] = StoredSelection(folder, monitored);
        }

        HasLoadedFolders = Folders.Count > 0;
        _foldersSource = HasLoadedFolders ? source : null;
        RebuildExcludeChoices(CurrentExclusions());
        UpdateDirty();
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

    /// <summary>The chosen colour; an account without one shows its stable fallback colour (not saved).</summary>
    public IBrush MarkerBrush => SelectedColor?.Brush ?? _fallbackBrush ?? Brushes.Gray;

    [ObservableProperty]
    public partial string DisplayName { get; set; }

    [ObservableProperty]
    public partial Option<AccessMode> SelectedAccessMode { get; set; }

    [ObservableProperty]
    public partial decimal? PollIntervalMinutes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkerBrush))]
    public partial ColorOption? SelectedColor { get; set; }

    public IReadOnlyList<Option<string?>> NotificationSoundOptions { get; }

    /// <summary>The sound for new mail of this account; null = as in Settings.</summary>
    [ObservableProperty]
    public partial Option<string?> SelectedSound { get; set; }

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

    internal AccountSettings BuildSettings() => BuildConnection() with
    {
        DisplayName = DisplayName.Trim(),
        AccessMode = SelectedAccessMode.Value,
        PollInterval = TimeSpan.FromMinutes((double)(PollIntervalMinutes ?? (decimal)_settings.PollInterval.TotalMinutes)),
        Color = SelectedColor?.Hex,
        Notifications = SelectedSound == InitialSound ? _settings.Notifications : _settings.Notifications with { SoundName = SelectedSound.Value },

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
        ExcludedFolders = CurrentExclusions(),
        View = (_settings.View ?? new AccountViewSettings()) with
        {
            FolderDisplay = SelectedFolderDisplay.Value,
            ReadFilter = SelectedReadFilter.Value,
            FlaggedOnly = FlaggedOnly,
            GroupByFolder = GroupByFolder,
        },
    };
}

internal static partial class AccountsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} updated from the accounts dialog")]
    public static partial void Updated(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId} removed with {Count} incomplete cleanup step(s)")]
    public static partial void CleanupIncomplete(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId} updated from the accounts dialog with {Count} incomplete cleanup step(s)")]
    public static partial void CleanupIncompleteAfterUpdate(ILogger logger, AccountId accountId, int count);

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
