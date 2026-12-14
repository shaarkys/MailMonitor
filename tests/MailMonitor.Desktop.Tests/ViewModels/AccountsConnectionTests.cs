using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Connection test, password change, folder selection and access-mode change in the accounts window.</summary>
public sealed class AccountsConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAccountService _accounts = Substitute.For<IAccountService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IConnectionTester _tester = Substitute.For<IConnectionTester>();
    private readonly ISecretStore _secretStore = Substitute.For<ISecretStore>();

    public AccountsConnectionTests()
    {
        _secretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        _accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
    }

    [Fact]
    public async Task Test_connection_uses_the_stored_credentials_and_shows_capabilities_and_folders()
    {
        var account = Imap("Personal") with { MonitoredFolders = ["Archive"] };
        _tester.TestAsync(default!, default, default, Ct).ReturnsForAnyArgs(Task.FromResult(new ConnectionTestOutcome(
            true,
            ProviderCapabilities.Folders | ProviderCapabilities.MoveToTrash,
            null,
            null,
            [new MailFolder("INBOX", "INBOX", FolderRole.Inbox, FolderKind.Folder), new MailFolder("Archive", "Archive", FolderRole.Archive, FolderKind.Folder)])));
        var vm = await CreateAsync(account);
        Assert.True(vm.IsConnectionTestAvailable);

        await vm.TestConnectionCommand.ExecuteAsync(null);

        await _tester.Received(1).TestAsync(Arg.Is<AccountSettings>(a => a.Id == account.Id), null, true, Arg.Any<CancellationToken>());
        var item = vm.SelectedItem!;
        Assert.True(item.TestSucceeded);
        Assert.NotEmpty(item.CapabilityItems);
        Assert.True(item.HasLoadedFolders);
        Assert.False(item.Folders.Single(f => f.Id == "INBOX").IsSelected);
        Assert.True(item.Folders.Single(f => f.Id == "Archive").IsSelected);

        item.Folders.Single(f => f.Id == "INBOX").IsSelected = true;
        await vm.SaveCommand.ExecuteAsync(null);
        await _accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => a.MonitoredFolders.Count == 2 && a.MonitoredFolders.Contains("INBOX") && a.MonitoredFolders.Contains("Archive")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_test_shows_the_category_and_the_rejected_certificate()
    {
        _tester.TestAsync(default!, default, default, Ct).ReturnsForAnyArgs(
            Task.FromResult(ConnectionTestOutcome.Failed(ProviderErrorCategory.TlsFailure, AccountWizardViewModelTests.TlsSample)));
        var vm = await CreateAsync(Imap("Personal"));

        await vm.TestConnectionCommand.ExecuteAsync(null);

        var item = vm.SelectedItem!;
        Assert.True(item.TestFailed);
        Assert.Equal("CN=mail.example.com", item.Certificate!.Subject);
        Assert.Equal(Strings.Wizard_Hint_Tls, item.TestHint);
        Assert.True(vm.IsError);
    }

    [Fact]
    public async Task Saving_without_loaded_folders_keeps_the_stored_folders()
    {
        var account = Imap("Personal") with { MonitoredFolders = ["Archive"] };
        var vm = await CreateAsync(account);
        vm.SelectedItem!.DisplayName = "Renamed";

        await vm.SaveCommand.ExecuteAsync(null);

        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.MonitoredFolders.SequenceEqual(new[] { "Archive" })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Changing_the_password_stores_it_through_the_account_service()
    {
        var account = Imap("Personal");
        byte[]? stored = null;
        _accounts.SetPasswordAsync(default, default, Ct).ReturnsForAnyArgs(call =>
        {
            stored = call.Arg<ReadOnlyMemory<byte>>().ToArray();
            return Task.FromResult(account);
        });
        var vm = await CreateAsync(account);

        vm.BeginChangePasswordCommand.Execute(null);
        Assert.True(vm.SelectedItem!.IsChangingPassword);
        vm.SelectedItem.NewPassword = "new pässword";
        await vm.SavePasswordCommand.ExecuteAsync(null);

        Assert.Equal("new pässword", Encoding.UTF8.GetString(stored!));
        await _accounts.Received(1).SetPasswordAsync(account.Id, Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        Assert.False(vm.IsError);
    }

    [Theory]
    [InlineData(SecretStoreAvailability.Unavailable)]
    [InlineData(SecretStoreAvailability.Locked)]
    public async Task Changing_the_password_fails_closed_without_a_usable_secret_store(SecretStoreAvailability availability)
    {
        _secretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(availability, "os", null)));
        var vm = await CreateAsync(Imap("Personal"));
        vm.BeginChangePasswordCommand.Execute(null);
        vm.SelectedItem!.NewPassword = "secret";

        await vm.SavePasswordCommand.ExecuteAsync(null);

        await _accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        Assert.True(vm.IsError);
        Assert.Equal(availability == SecretStoreAvailability.Locked ? Strings.Accounts_PasswordStoreLocked : Strings.Accounts_PasswordStoreUnavailable, vm.StatusText);
    }

    [Fact]
    public async Task An_empty_new_password_is_rejected()
    {
        var vm = await CreateAsync(Imap("Personal"));
        vm.BeginChangePasswordCommand.Execute(null);

        await vm.SavePasswordCommand.ExecuteAsync(null);

        await _accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        Assert.Equal(Strings.Wizard_Error_PasswordRequired, vm.StatusText);
    }

    [Fact]
    public async Task Granting_manage_access_requires_a_confirmation_that_warns_about_pop3()
    {
        var account = Imap("Pop account", AccessMode.ReadOnly) with { Protocol = MailProtocol.Pop3 };
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        var vm = await CreateAsync(account);
        var item = vm.SelectedItem!;

        item.SelectedAccessMode = vm.AccessModeOptions.Single(o => o.Value == AccessMode.Manage);
        await vm.SaveCommand.ExecuteAsync(null);

        await _dialogs.Received(1).ConfirmAsync(
            Strings.Accounts_ManageConfirmTitle,
            Arg.Is<string>(m => m.Contains("Pop account", StringComparison.Ordinal) && m.Contains(Strings.Accounts_ManageConfirmPop3, StringComparison.Ordinal)),
            Strings.Accounts_ManageConfirmButton,
            true);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
        Assert.Equal(AccessMode.ReadOnly, item.SelectedAccessMode.Value);
        Assert.Equal(Strings.Accounts_AccessUnchanged, vm.StatusText);

        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        item.SelectedAccessMode = vm.AccessModeOptions.Single(o => o.Value == AccessMode.Manage);
        await vm.SaveCommand.ExecuteAsync(null);
        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.AccessMode == AccessMode.Manage), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Lowering_access_to_read_only_needs_no_confirmation()
    {
        var vm = await CreateAsync(Imap("Personal", AccessMode.Manage));
        vm.SelectedItem!.SelectedAccessMode = vm.AccessModeOptions.Single(o => o.Value == AccessMode.ReadOnly);

        await vm.SaveCommand.ExecuteAsync(null);

        await _dialogs.DidNotReceiveWithAnyArgs().ConfirmAsync(default!, default!, default!, default);
        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.AccessMode == AccessMode.ReadOnly), Arg.Any<CancellationToken>());
    }

    private async Task<AccountsViewModel> CreateAsync(params AccountSettings[] accounts)
    {
        _accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>(accounts));
        var vm = new AccountsViewModel(_accounts, _dialogs, Substitute.For<IAccountWizardLauncher>(), _tester, _secretStore, NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        return vm;
    }

    private static AccountSettings Imap(string name, AccessMode mode = AccessMode.Manage) => MainViewModelFixture.Account(name, mode) with
    {
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@example.com",
        UserName = "user@example.com",
        Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
    };
}
