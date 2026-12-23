using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Editing server, port, security, user name and address of an existing account in the accounts window.</summary>
public sealed class AccountConnectionEditTests
{
    private readonly IAccountService _accounts = Substitute.For<IAccountService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IConnectionTester _tester = Substitute.For<IConnectionTester>();
    private readonly ISecretStore _secretStore = Substitute.For<ISecretStore>();
    private readonly List<(AccountSettings Account, string? Password)> _saved = [];
    private readonly List<(AccountSettings Account, string? Password)> _tested = [];
    private AccountSettings[] _list = [];

    public AccountConnectionEditTests()
    {
        _secretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        _accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(_ => Task.FromResult<IReadOnlyList<AccountSettings>>(_list));
        _accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call => Save(call.Arg<AccountSettings>(), null));
        _accounts.UpdateWithPasswordAsync(default!, default, Ct).ReturnsForAnyArgs(call =>
            Save(call.Arg<AccountSettings>(), Encoding.UTF8.GetString(call.Arg<ReadOnlyMemory<byte>>().Span)));
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        SetTestOutcome(new ConnectionTestOutcome(true, ProviderCapabilities.None, null, null, []));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_stored_connection_is_shown_and_clean()
    {
        var (vm, item) = await CreateAsync(Imap());

        Assert.True(item.CanEditServer);
        Assert.Equal("imap.example.com", item.Host);
        Assert.Equal(993, item.Port);
        Assert.Equal(TransportSecurity.ImplicitTls, item.SelectedSecurity.Value);
        Assert.Equal("user", item.UserName);
        Assert.Equal("user@example.com", item.EmailAddress);
        Assert.False(item.IsDirty);
        Assert.False(item.ShowConnectionNotTested);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Equal([TransportSecurity.ImplicitTls, TransportSecurity.StartTlsRequired], item.SecurityOptions.Select(o => o.Value));
    }

    [Fact]
    public async Task Each_connection_field_is_an_unsaved_change_that_can_be_reverted()
    {
        var (_, item) = await CreateAsync(Imap());
        Action[] edits =
        [
            () => item.Host = "imap.example.net",
            () => item.Port = 1993,
            () => item.SelectedSecurity = item.SecurityOptions[1],
            () => item.UserName = "other",
            () => item.EmailAddress = "other@example.com",
        ];
        foreach (var edit in edits)
        {
            edit();
            Assert.True(item.IsDirty);
            item.RevertEdits();
            Assert.False(item.IsDirty);
            Assert.False(item.ShowConnectionNotTested);
            Assert.False(item.IsPasswordRequired);
        }

        Assert.Equal(993, item.Port);
    }

    [Theory]
    [InlineData(MailProtocol.Imap, 993, 143)]
    [InlineData(MailProtocol.Imap, 1993, 1993)]
    [InlineData(MailProtocol.Pop3, 995, 110)]
    public async Task A_security_change_adjusts_only_a_default_port(MailProtocol protocol, int port, int expected)
    {
        var account = Imap() with { Protocol = protocol, Server = new ServerEndpoint("mail.example.com", port, TransportSecurity.ImplicitTls) };
        var (_, item) = await CreateAsync(account);

        item.SelectedSecurity = item.SecurityOptions[1];

        Assert.Equal(expected, item.Port);
    }

    [Fact]
    public async Task Another_host_requires_the_password_before_testing_or_saving()
    {
        var (vm, item) = await CreateAsync(Imap());

        item.Host = "imap.example.net";
        Assert.True(item.IsPasswordRequired);
        Assert.True(item.ShowPasswordEditor);
        Assert.False(item.ShowSavePassword);

        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(Strings.AccountValidation_PasswordRequiredForHostChange, vm.StatusText);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(Strings.AccountValidation_PasswordRequiredForHostChange, vm.StatusText);

        Assert.Empty(_tested);
        Assert.Empty(_saved);
        await _dialogs.DidNotReceiveWithAnyArgs().ConfirmAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task The_edited_values_and_the_typed_password_are_tested_and_then_saved_together()
    {
        var (vm, item) = await CreateAsync(Imap());
        item.Host = " IMAP.example.net ";
        item.NewPassword = "new pässword";

        await vm.TestConnectionCommand.ExecuteAsync(null);

        var (tested, testPassword) = Assert.Single(_tested);
        Assert.Equal("imap.example.net", tested.Server!.Host);
        Assert.Equal("new pässword", testPassword);
        Assert.Empty(_saved);
        Assert.True(item.TestSucceeded);
        Assert.False(item.ShowConnectionNotTested);
        Assert.Contains("imap.example.net", item.TestMessage, StringComparison.Ordinal);

        // Enter in the password box saves everything, never only the password under the old server.
        await vm.SavePasswordCommand.ExecuteAsync(null);

        var (saved, password) = Assert.Single(_saved);
        Assert.Equal("imap.example.net", saved.Server!.Host);
        Assert.Equal("new pässword", password);
        await _accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        Assert.Equal(Strings.Accounts_Saved, vm.StatusText);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Empty(vm.SelectedItem!.NewPassword);
    }

    [Fact]
    public async Task Port_and_security_changes_use_the_stored_password_and_reset_nothing()
    {
        var (vm, item) = await CreateAsync(Imap());
        item.SelectedSecurity = item.SecurityOptions[1];
        Assert.False(item.IsPasswordRequired);
        Assert.False(item.ResetsMailbox);

        await vm.TestConnectionCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(Assert.Single(_tested).Password);
        var (saved, password) = Assert.Single(_saved);
        Assert.Null(password);
        Assert.Equal(new ServerEndpoint("imap.example.com", 143, TransportSecurity.StartTlsRequired), saved.Server);
        await _dialogs.DidNotReceiveWithAnyArgs().ConfirmAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Another_user_name_warns_about_the_reset_and_cancel_saves_nothing()
    {
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        var (vm, item) = await CreateAsync(Imap());
        item.UserName = "other";
        Assert.True(item.ResetsMailbox);
        Assert.False(item.IsPasswordRequired);

        await vm.SaveCommand.ExecuteAsync(null);

        await _dialogs.Received(1).ConfirmAsync(
            Strings.Accounts_ResetConfirm_Title, Arg.Is<string>(m => m.Contains("Personal", StringComparison.Ordinal)), Strings.Accounts_ResetConfirm_Button, true);
        Assert.Empty(_saved);
        Assert.Equal(Strings.Accounts_NotSaved, vm.StatusText);
        Assert.Equal("other", vm.SelectedItem!.UserName);
        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Saving_an_untested_or_failed_connection_is_allowed_and_said()
    {
        var (vm, item) = await CreateAsync(Imap());
        item.Port = 1993;
        Assert.True(item.ShowConnectionNotTested);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Accounts_SavedNotTested, vm.StatusText);

        SetTestOutcome(ConnectionTestOutcome.Failed(ProviderErrorCategory.Network, null));
        item = vm.SelectedItem!;
        item.Port = 2993;
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(item.ShowConnectionTestFailed);
        Assert.False(item.ShowConnectionNotTested);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Accounts_SavedTestFailed, vm.StatusText);
        Assert.Equal(2, _saved.Count);
    }

    [Fact]
    public async Task An_edit_after_the_test_voids_its_result()
    {
        var (vm, item) = await CreateAsync(Imap());
        item.Port = 1993;
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(item.TestSucceeded);

        item.Port = 2993;

        Assert.False(item.HasTestResult);
        Assert.True(item.ShowConnectionNotTested);
        Assert.Empty(vm.StatusText);
    }

    [Fact]
    public async Task An_edit_during_the_test_discards_its_result()
    {
        var pending = new TaskCompletionSource<ConnectionTestOutcome>();
        _tester.TestAsync(default!, default, default, Ct).ReturnsForAnyArgs(pending.Task);
        var (vm, item) = await CreateAsync(Imap());
        item.Port = 1993;
        var test = vm.TestConnectionCommand.ExecuteAsync(null);

        item.Port = 2993;
        pending.SetResult(new ConnectionTestOutcome(true, ProviderCapabilities.None, null, null, []));
        await test;

        Assert.False(item.IsTesting);
        Assert.False(item.HasTestResult);
        Assert.Equal(Strings.Accounts_ConnectionNotTested, vm.StatusText);
    }

    [Fact]
    public async Task When_the_password_cannot_be_stored_the_edits_and_the_stored_account_stay()
    {
        _accounts.UpdateWithPasswordAsync(default!, default, Ct).ThrowsAsyncForAnyArgs(new SecretStoreException("locked"));
        var (vm, item) = await CreateAsync(Imap());
        item.Host = "imap.example.net";
        item.NewPassword = "secret";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Accounts_PasswordStoreUnavailable, vm.StatusText);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal("imap.example.net", vm.SelectedItem!.Host);
        Assert.Equal("secret", vm.SelectedItem.NewPassword);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task A_save_that_cannot_delete_the_old_password_counts_as_saved_and_says_so()
    {
        _accounts.UpdateWithPasswordAsync(default!, default, Ct).ReturnsForAnyArgs(call => SaveWithoutCleanup(call.Arg<AccountSettings>()));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var (vm, item) = await CreateAsync(Imap());
        item.Host = "imap.example.net";
        item.NewPassword = "secret";

        Assert.True(await vm.ConfirmLeaveAsync()); // the window may close

        Assert.StartsWith(Strings.Accounts_SavedNotTested, vm.StatusText, StringComparison.Ordinal);
        Assert.Contains(Strings.CleanupStep_DeletePreviousPassword, vm.StatusText, StringComparison.Ordinal);
        Assert.True(vm.IsError);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("imap.example.net", vm.SelectedItem!.Host);
        Assert.Empty(vm.SelectedItem.NewPassword);
    }

    // ----- Monitored folders belong to the server they were loaded from ---------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Folders_of_a_tested_server_are_dropped_when_the_edit_is_undone(bool discard)
    {
        var (vm, item) = await CreateWithFoldersAsync();
        item.Host = "imap.example.net";
        item.NewPassword = "secret";
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(item.HasLoadedFolders);

        if (discard)
        {
            item.RevertEdits();
        }
        else
        {
            item.Host = "imap.example.com";
        }

        Assert.False(item.HasLoadedFolders);
        Assert.False(item.IsDirty);
        item.DisplayName = "Renamed";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["INBOX", "Work"], Assert.Single(_saved).Account.MonitoredFolders);
    }

    [Fact]
    public async Task Folders_of_one_tested_server_are_not_saved_for_another()
    {
        var (vm, item) = await CreateWithFoldersAsync();
        item.Host = "imap.example.net";
        item.NewPassword = "secret";
        await vm.TestConnectionCommand.ExecuteAsync(null);

        item.Host = "imap.example.org";
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(_saved).Account;
        Assert.Equal("imap.example.org", saved.Server!.Host);
        Assert.Equal(["INBOX", "Work"], saved.MonitoredFolders);
    }

    [Fact]
    public async Task Folders_of_the_saved_server_are_saved_and_a_port_change_keeps_the_list()
    {
        var (vm, item) = await CreateWithFoldersAsync();
        item.Host = "imap.example.net";
        item.NewPassword = "secret";
        await vm.TestConnectionCommand.ExecuteAsync(null);
        item.Folders.Single(f => f.Id == "Other").IsSelected = true;

        item.Port = 1993;
        Assert.True(item.HasLoadedFolders);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["INBOX", "Other"], Assert.Single(_saved).Account.MonitoredFolders);
    }

    [Fact]
    public async Task A_reload_keeps_the_folder_choice_of_the_edited_server()
    {
        var (vm, item) = await CreateWithFoldersAsync();
        item.Host = "imap.example.net";
        item.NewPassword = "secret";
        await vm.TestConnectionCommand.ExecuteAsync(null);
        item.Folders.Single(f => f.Id == "Other").IsSelected = true;

        await vm.LoadAsync(Ct);

        Assert.NotSame(item, vm.SelectedItem);
        Assert.True(vm.SelectedItem!.Folders.Single(f => f.Id == "Other").IsSelected);
        vm.SelectedItem.RevertEdits();
        Assert.False(vm.SelectedItem.HasLoadedFolders);
    }

    [Fact]
    public async Task A_password_typed_for_another_host_is_dropped_when_the_host_is_changed_back()
    {
        var (_, item) = await CreateAsync(Imap());
        item.Host = "imap.example.net";
        item.NewPassword = "secret";

        item.Host = "imap.example.com";

        Assert.Empty(item.NewPassword);
        Assert.False(item.IsDirty);
        Assert.False(item.ShowPasswordEditor);
    }

    [Fact]
    public async Task Invalid_details_are_rejected_like_in_the_wizard()
    {
        var (vm, item) = await CreateAsync(Imap());
        (Action Edit, string Error)[] cases =
        [
            (() => item.Host = " ", DisplayFormat.ValidationError(AccountValidationError.HostRequired)),
            (() => item.Host = "https://imap.example.com/", Strings.Wizard_Error_InvalidHost),
            (() => item.Host = "outlook.office365.com", Strings.Wizard_Error_OAuthOnlyHost),
            (() => item.Port = null, DisplayFormat.ValidationError(AccountValidationError.PortOutOfRange)),
            (() => item.UserName = " ", Strings.Wizard_Error_UserNameRequired),
            (() => item.EmailAddress = "nobody", Strings.Wizard_Error_InvalidAddress),
        ];
        foreach (var (edit, error) in cases)
        {
            item.RevertEdits();
            edit();
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(error, vm.StatusText);
            await vm.TestConnectionCommand.ExecuteAsync(null);
            Assert.Equal(error, vm.StatusText);
        }

        Assert.Empty(_saved);
        Assert.Empty(_tested);
    }

    [Fact]
    public async Task An_account_without_a_user_name_keeps_its_login_when_only_the_address_changes()
    {
        var (vm, item) = await CreateAsync(Imap() with { UserName = null });
        Assert.Equal("user@example.com", item.UserName);

        item.EmailAddress = "alias@example.com";
        Assert.False(item.ResetsMailbox);
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(_saved).Account;
        Assert.Equal("user@example.com", saved.UserName);
        Assert.Equal("alias@example.com", saved.EmailAddress);
        Assert.Equal(Strings.Accounts_Saved, vm.StatusText);
    }

    [Fact]
    public async Task The_server_of_an_oauth_account_is_read_only()
    {
        var account = Imap() with
        {
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.OAuth2, OAuth = new OAuthAccountSettings { RegistrationId = "example" } },
        };
        var (_, item) = await CreateAsync(account);
        Assert.False(item.CanEditServer);
        Assert.True(item.IsServerBoundToProvider);
        Assert.True(item.CanEditSignInDetails);

        // Even a value that reached the view model otherwise is not applied.
        item.Host = "imap.example.net";

        Assert.Equal(account.Server, item.BuildSettings().Server);
        Assert.False(item.IsDirty);
    }

    [Fact]
    public async Task Unsaved_connection_edits_take_part_in_the_leave_prompt()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var (vm, item) = await CreateAsync(Imap());
        item.Host = "imap.example.net";

        Assert.False(await vm.ConfirmLeaveAsync()); // no password: stays on the account
        Assert.Empty(_saved);

        item.NewPassword = "secret";
        Assert.True(await vm.ConfirmLeaveAsync());
        Assert.Equal("secret", Assert.Single(_saved).Password);
    }

    [Fact]
    public async Task Switching_an_account_to_another_mailbox_closes_its_message_windows()
    {
        var (personal, work) = (Imap(), Imap() with { Id = AccountId.New(), DisplayName = "Work" });
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(work, "B");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        foreach (var row in vm.Messages.ToList())
        {
            vm.SetSelection([row]);
            vm.ActivateMessage(row, MessageActivation.DoubleClick);
        }

        var gone = new List<AccountId>();
        vm.AccountContentRemoved += (_, id) => gone.Add(id);
        Assert.Equal(2, vm.MessageWindows.Count);
        fixture.AccountList = [personal with { UserName = "other" }, work with { DisplayName = "Renamed" }];
        fixture.Accounts.AccountsChanged += Raise.Event();
        for (var i = 0; i < 500 && vm.MessageWindows.Count > 1; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.Equal(work.Id, Assert.Single(vm.MessageWindows).Key.AccountId);
        Assert.Equal([personal.Id], gone);

        fixture.AccountList = [personal with { UserName = "other" }];
        fixture.Accounts.AccountsChanged += Raise.Event();
        for (var i = 0; i < 500 && gone.Count < 2; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.Equal([personal.Id, work.Id], gone);
    }

    /// <summary>An account that monitors INBOX and Work; every tested server lists INBOX and Other.</summary>
    private Task<(AccountsViewModel Vm, AccountEditorViewModel Item)> CreateWithFoldersAsync()
    {
        SetTestOutcome(new ConnectionTestOutcome(true, ProviderCapabilities.Folders, null, null,
        [
            new MailFolder("INBOX", "INBOX", FolderRole.Inbox, FolderKind.Folder),
            new MailFolder("Other", "Other", FolderRole.None, FolderKind.Folder),
        ]));
        return CreateAsync(Imap() with { MonitoredFolders = ["INBOX", "Work"] });
    }

    private Task<AccountSettings> Save(AccountSettings account, string? password)
    {
        _saved.Add((account, password));
        _list = [.. _list.Select(a => a.Id == account.Id ? account : a)];
        return Task.FromResult(account);
    }

    /// <summary>The account service saved everything but could not delete the previous password.</summary>
    private async Task<AccountSettings> SaveWithoutCleanup(AccountSettings account)
    {
        await Save(account, null);
        throw new AccountCleanupException(account.Id, [AccountCleanupStep.DeletePreviousPassword], [new IOException()]);
    }

    private void SetTestOutcome(ConnectionTestOutcome outcome) =>
        _tester.TestAsync(default!, default, default, Ct).ReturnsForAnyArgs(call =>
        {
            _tested.Add((call.Arg<AccountSettings>(), call.ArgAt<ReadOnlyMemory<byte>?>(1) is { } bytes ? Encoding.UTF8.GetString(bytes.Span) : null));
            return Task.FromResult(outcome);
        });

    private async Task<(AccountsViewModel Vm, AccountEditorViewModel Item)> CreateAsync(AccountSettings account)
    {
        _list = [account];
        var presets = Substitute.For<IProviderPresetCatalog>();
        var vm = new AccountsViewModel(
            _accounts, _dialogs, Substitute.For<IAccountWizardLauncher>(), _tester, _secretStore, NullLogger<AccountsViewModel>.Instance, presets: presets);
        await vm.LoadAsync(Ct);
        return (vm, vm.SelectedItem!);
    }

    private static AccountSettings Imap() => MainViewModelFixture.Account("Personal", AccessMode.Manage) with
    {
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@example.com",
        UserName = "user",
        Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
    };
}
