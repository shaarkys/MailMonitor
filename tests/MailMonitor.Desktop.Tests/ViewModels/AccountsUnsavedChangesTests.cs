using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Dirty tracking of the account editor and the "save changes?" prompt of the accounts window.</summary>
public sealed class AccountsUnsavedChangesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAccountService _accounts = Substitute.For<IAccountService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IAccountWizardLauncher _wizard = Substitute.For<IAccountWizardLauncher>();
    private readonly ISecretStore _secretStore = Substitute.For<ISecretStore>();

    public AccountsUnsavedChangesTests()
    {
        _secretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        _accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
    }

    [Fact]
    public async Task A_loaded_account_is_clean_and_save_is_enabled_only_with_edits()
    {
        var vm = await CreateAsync(Account("Personal"));
        var item = vm.SelectedItem!;
        Assert.False(item.IsDirty);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));

        item.DisplayName = "Renamed";
        Assert.True(item.IsDirty);
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.SaveCommand.CanExecute(null));

        // Typing the stored value again is not an edit.
        item.DisplayName = "Personal";
        Assert.False(item.IsDirty);
        Assert.False(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Excluded_folders_and_grouping_are_tracked_reverted_and_saved()
    {
        var vm = await CreateAsync(Account("Personal") with { MonitorAllFolders = true, ExcludedFolders = ["Lists"] });
        var item = vm.SelectedItem!;
        var lists = Assert.Single(item.ExcludeChoices);
        Assert.True(lists.IsSelected);

        lists.IsSelected = false;
        Assert.True(item.IsDirty);
        item.RevertEdits();
        Assert.True(Assert.Single(item.ExcludeChoices).IsSelected);
        Assert.False(item.IsDirty);

        item.GroupByFolder = true;
        Assert.True(item.IsDirty);
        Assert.Single(item.ExcludeChoices).IsSelected = false;
        await vm.SaveCommand.ExecuteAsync(null);

        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.View.GroupByFolder && a.ExcludedFolders.Count == 0), Arg.Any<CancellationToken>());
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Each_tracked_field_marks_the_editor_dirty()
    {
        var vm = await CreateAsync(Account("Personal"));
        var item = vm.SelectedItem!;

        item.PollIntervalMinutes += 5;
        Assert.True(item.IsDirty);
        item.RevertEdits();
        Assert.False(item.IsDirty);

        item.SelectedColor = vm.Colors.First(c => !string.Equals(c.Hex, item.SelectedColor?.Hex, StringComparison.OrdinalIgnoreCase));
        Assert.True(item.IsDirty);
        item.RevertEdits();
        Assert.False(item.IsDirty);

        item.SelectedAccessMode = vm.AccessModeOptions.Single(o => o.Value == AccessMode.ReadOnly);
        Assert.True(item.IsDirty);
    }

    [Fact]
    public async Task A_typed_but_unsaved_password_is_an_unsaved_change()
    {
        var vm = await CreateAsync(Account("Personal"));
        vm.BeginChangePasswordCommand.Execute(null);
        Assert.False(vm.SelectedItem!.IsDirty);

        vm.SelectedItem.NewPassword = "new secret";

        Assert.True(vm.SelectedItem.IsDirty);
        Assert.True(vm.SelectedItem.HasPendingPassword);
        Assert.False(vm.SelectedItem.HasSettingsChanges);
    }

    [Fact]
    public async Task Switching_accounts_without_edits_does_not_ask()
    {
        var (first, second) = (Account("First"), Account("Second"));
        var vm = await CreateAsync(first, second);

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Equal(second.Id, vm.SelectedItem!.Id);
        await _dialogs.DidNotReceiveWithAnyArgs().AskUnsavedChangesAsync(default!, default!);
    }

    [Fact]
    public async Task Cancel_keeps_the_edited_account_selected_with_its_edits()
    {
        var (first, second) = (Account("First"), Account("Second"));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var vm = await CreateAsync(first, second);
        vm.SelectedItem!.DisplayName = "Edited";
        var listChanges = 0;
        vm.PropertyChanged += (_, e) => listChanges += e.PropertyName == nameof(AccountsViewModel.ListSelectedItem) ? 1 : 0;

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Equal(first.Id, vm.SelectedItem!.Id);
        Assert.Same(vm.SelectedItem, vm.ListSelectedItem);
        Assert.Equal("Edited", vm.SelectedItem.DisplayName);
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(listChanges >= 1); // the list is told to move back to the edited account
        await _dialogs.Received(1).AskUnsavedChangesAsync(
            Strings.Unsaved_Title,
            Arg.Is<string>(m => m.Contains("First", StringComparison.Ordinal)));
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task Dont_save_reverts_the_edits_and_moves_on()
    {
        var (first, second) = (Account("First"), Account("Second"));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Discard);
        var vm = await CreateAsync(first, second);
        var edited = vm.SelectedItem!;
        edited.DisplayName = "Edited";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Equal(second.Id, vm.SelectedItem!.Id);
        Assert.Equal("First", edited.DisplayName);
        Assert.False(edited.IsDirty);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task Save_stores_the_edits_and_moves_on()
    {
        var (first, second) = (Account("First"), Account("Second"));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var vm = await CreateAsync(first, second);
        vm.SelectedItem!.DisplayName = "Edited";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => a.Id == first.Id && a.DisplayName == "Edited"), Arg.Any<CancellationToken>());
        Assert.Equal(second.Id, vm.SelectedItem!.Id);
        Assert.Same(vm.SelectedItem, vm.ListSelectedItem);
    }

    [Fact]
    public async Task Save_with_invalid_edits_stays_on_the_edited_account()
    {
        var (first, second) = (Account("First"), Account("Second"));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var vm = await CreateAsync(first, second);
        vm.SelectedItem!.DisplayName = "   ";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Equal(first.Id, vm.SelectedItem!.Id);
        Assert.True(vm.IsError);
        Assert.True(vm.HasUnsavedChanges);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task Save_fails_closed_when_the_typed_password_cannot_be_stored()
    {
        _secretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Unavailable, "os", null)));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var vm = await CreateAsync(Account("First"), Account("Second"));
        vm.BeginChangePasswordCommand.Execute(null);
        vm.SelectedItem!.NewPassword = "secret";

        Assert.False(await vm.ConfirmLeaveAsync());

        Assert.Equal("First", vm.SelectedItem!.DisplayName);
        Assert.True(vm.HasUnsavedChanges);
        await _accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
    }

    [Fact]
    public async Task Confirm_leave_without_edits_returns_true_without_asking()
    {
        var vm = await CreateAsync(Account("First"));

        Assert.True(await vm.ConfirmLeaveAsync());

        await _dialogs.DidNotReceiveWithAnyArgs().AskUnsavedChangesAsync(default!, default!);
    }

    [Fact]
    public async Task Adding_an_account_asks_first_and_cancel_does_not_start_the_wizard()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var vm = await CreateAsync(Account("First"));
        vm.SelectedItem!.DisplayName = "Edited";

        await vm.AddAccountCommand.ExecuteAsync(null);

        await _wizard.DidNotReceiveWithAnyArgs().AddAccountAsync(Ct);
        Assert.Equal("Edited", vm.SelectedItem!.DisplayName);
    }

    [Fact]
    public async Task Select_account_from_the_navigation_menu_asks_about_edits()
    {
        var (first, second) = (Account("First"), Account("Second"));
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var vm = await CreateAsync(first, second);
        vm.SelectedItem!.DisplayName = "Edited";

        Assert.False(await vm.SelectAccountAsync(second.Id));
        Assert.Equal(first.Id, vm.SelectedItem!.Id);

        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Discard);
        Assert.True(await vm.SelectAccountAsync(second.Id));
        Assert.Equal(second.Id, vm.SelectedItem!.Id);
    }

    [Fact]
    public async Task A_reload_keeps_unsaved_edits()
    {
        var vm = await CreateAsync(Account("First"));
        vm.SelectedItem!.DisplayName = "Edited";

        await vm.LoadAsync(Ct);

        Assert.Equal("Edited", vm.SelectedItem!.DisplayName);
        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task An_account_without_a_colour_shows_a_stable_palette_colour_without_changing_it()
    {
        var first = Account("First") with { Color = null, SortOrder = 0 };
        var second = Account("Second") with { Color = null, SortOrder = 1 };
        var vm = await CreateAsync(first, second);

        var markers = vm.Items.Select(i => ((Avalonia.Media.ISolidColorBrush)i.MarkerBrush).Color.ToString()).ToList();
        Assert.Equal(2, markers.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(vm.Items, i => Assert.False(i.IsDirty));
        Assert.Null(vm.Items[0].BuildSettings().Color);
    }

    private async Task<AccountsViewModel> CreateAsync(params AccountSettings[] accounts)
    {
        _accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>(accounts));
        var vm = new AccountsViewModel(_accounts, _dialogs, _wizard, Substitute.For<IConnectionTester>(), _secretStore, NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        return vm;
    }

    private static AccountSettings Account(string name) => MainViewModelFixture.Account(name, AccessMode.Manage) with
    {
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@example.com",
        UserName = "user@example.com",
        Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
        Color = "#2E7D32",
    };
}
