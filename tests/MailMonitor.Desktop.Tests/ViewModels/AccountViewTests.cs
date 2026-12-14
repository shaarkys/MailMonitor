using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Per-account view settings: folder display (tree / flat), read filter, flagged only, and their combination with the global "Unread only".</summary>
public sealed class AccountViewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccountSettings WithView(AccountSettings account, FolderDisplayMode display = FolderDisplayMode.FolderTree, ReadStateFilter read = ReadStateFilter.All, bool flagged = false) =>
        account with { View = new AccountViewSettings { FolderDisplay = display, ReadFilter = read, FlaggedOnly = flagged } };

    private static MainViewModelFixture WithUpdates(MainViewModelFixture fixture)
    {
        fixture.Accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call =>
        {
            var updated = call.Arg<AccountSettings>();
            fixture.AccountList = [.. fixture.AccountList.Select(a => a.Id == updated.Id ? updated : a)];
            return Task.FromResult(updated);
        });
        return fixture;
    }

    [Theory]
    [InlineData(ReadStateFilter.All, false, ReadStateFilter.All)]
    [InlineData(ReadStateFilter.UnreadOnly, false, ReadStateFilter.UnreadOnly)]
    [InlineData(ReadStateFilter.ReadOnly, false, ReadStateFilter.ReadOnly)]
    [InlineData(ReadStateFilter.All, true, ReadStateFilter.UnreadOnly)]
    [InlineData(ReadStateFilter.ReadOnly, true, ReadStateFilter.UnreadOnly)]
    [InlineData((ReadStateFilter)99, false, ReadStateFilter.All)]
    public void Global_unread_only_overrides_the_account_read_filter(ReadStateFilter accountFilter, bool unreadOnly, ReadStateFilter expected)
    {
        var account = WithView(MainViewModelFixture.Account("A"), read: accountFilter, flagged: true);

        var filter = MainWindowViewModel.EffectiveFilter(account, unreadOnly);

        Assert.Equal(expected, filter.Read);
        Assert.True(filter.FlaggedOnly);
    }

    [Fact]
    public void Read_only_applies_to_pop3_whose_read_state_is_kept_locally()
    {
        var account = WithView(MainViewModelFixture.Account("A") with { Protocol = MailProtocol.Pop3 }, read: ReadStateFilter.ReadOnly);

        Assert.Equal(ReadStateFilter.ReadOnly, MainWindowViewModel.EffectiveFilter(account, unreadOnly: false).Read);
        Assert.Equal(ReadStateFilter.UnreadOnly, MainWindowViewModel.EffectiveFilter(account, unreadOnly: true).Read);
    }

    [Fact]
    public void All_accounts_with_equal_filters_use_one_query_and_different_filters_one_query_per_group()
    {
        var a = MainViewModelFixture.Account("A");
        var b = MainViewModelFixture.Account("B");
        var c = WithView(MainViewModelFixture.Account("C"), read: ReadStateFilter.ReadOnly);
        var node = new AllAccountsNodeViewModel();

        var same = MainWindowViewModel.BuildQueries(node, new Dictionary<AccountId, AccountSettings> { [a.Id] = a, [b.Id] = b }, null, false, MessageSortField.ReceivedUtc, true);
        var single = Assert.Single(same);
        Assert.Empty(single.Accounts);
        Assert.False(single.UnreadOnly || single.ReadMessagesOnly || single.FlaggedOnly);

        var mixed = MainWindowViewModel.BuildQueries(node, new Dictionary<AccountId, AccountSettings> { [a.Id] = a, [b.Id] = b, [c.Id] = c }, "x", false, MessageSortField.Subject, false);
        Assert.Equal(2, mixed.Count);
        Assert.Contains(mixed, q => q.Accounts.Count == 2 && q.Accounts.Contains(a.Id) && q.Accounts.Contains(b.Id) && !q.ReadMessagesOnly);
        Assert.Contains(mixed, q => q.Accounts.SequenceEqual([c.Id]) && q.ReadMessagesOnly && !q.UnreadOnly);
        Assert.All(mixed, q => Assert.Equal("x", q.SearchText));
        Assert.All(mixed, q => Assert.Equal(MessageSortField.Subject, q.SortBy));

        // The global toggle makes every account "unread only" again: a single query.
        var overridden = Assert.Single(MainWindowViewModel.BuildQueries(node, new Dictionary<AccountId, AccountSettings> { [a.Id] = a, [c.Id] = c }, null, true, MessageSortField.ReceivedUtc, true));
        Assert.True(overridden.UnreadOnly);
        Assert.False(overridden.ReadMessagesOnly);
    }

    [Fact]
    public async Task Account_read_filter_and_flagged_only_apply_to_the_account_and_to_all_accounts()
    {
        var reader = WithView(MainViewModelFixture.Account("Reader"), read: ReadStateFilter.ReadOnly);
        var flagged = WithView(MainViewModelFixture.Account("Flagged"), flagged: true);
        var fixture = new MainViewModelFixture(reader, flagged);
        fixture.AddMessage(reader, "R read", isRead: true);
        fixture.AddMessage(reader, "R unread", isRead: false);
        fixture.AddMessage(flagged, "F flagged", isFlagged: true);
        fixture.AddMessage(flagged, "F plain", isFlagged: false);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        Assert.Equal(["F flagged", "R read"], vm.Messages.Select(m => m.Subject).Order(StringComparer.Ordinal));

        vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == reader.Id);
        await vm.LastReload;
        Assert.Equal(["R read"], vm.Messages.Select(m => m.Subject));

        vm.UnreadOnly = true;
        fixture.Time.Advance(MainWindowViewModel.ReloadDebounce);
        await vm.LastReload;
        Assert.Equal(["R unread"], vm.Messages.Select(m => m.Subject));
    }

    [Fact]
    public async Task Merged_results_of_several_queries_keep_the_list_order()
    {
        var a = MainViewModelFixture.Account("A");
        var b = WithView(MainViewModelFixture.Account("B"), flagged: true);
        var fixture = new MainViewModelFixture(a, b);
        fixture.AddMessage(a, "newest");
        fixture.AddMessage(b, "middle", isFlagged: true);
        fixture.AddMessage(a, "oldest");
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.Equal(["newest", "middle", "oldest"], vm.Messages.Select(m => m.Subject));
        Assert.Contains(fixture.Queries, q => q.FlaggedOnly && q.Accounts.SequenceEqual([b.Id]));
    }

    [Fact]
    public async Task Ctrl_shift_u_command_toggles_unread_only()
    {
        var fixture = new MainViewModelFixture(MainViewModelFixture.Account("A"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.ToggleUnreadOnlyCommand.Execute(null);
        Assert.True(vm.UnreadOnly);
        vm.ToggleUnreadOnlyCommand.Execute(null);
        Assert.False(vm.UnreadOnly);
        Assert.Contains("Ctrl+Shift+U", Strings.Tip_UnreadOnly, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Folder_tree_shows_only_monitored_folders_with_the_inbox_on_the_default_scope()
    {
        var account = MainViewModelFixture.Account("Tree") with { MonitorAllFolders = true };
        var fixture = new MainViewModelFixture(account);
        fixture.Folders.AddRange(
        [
            new MailFolder("Trash", "Trash", FolderRole.Trash, FolderKind.Folder),
            new MailFolder("Projects", "Projects", FolderRole.None, FolderKind.Folder),
            new MailFolder("Junk", "Junk", FolderRole.Junk, FolderKind.Folder),
        ]);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        Assert.True(node.IsFolderTree);
        Assert.IsType<PlaceholderNodeViewModel>(Assert.Single(node.Children));

        node.IsExpanded = true;
        await node.FolderLoad;

        var folders = node.Children.OfType<FolderNodeViewModel>().ToList();
        Assert.Equal(["inbox", "Projects"], folders.Select(f => f.FolderId));

        vm.SelectedNode = folders[0];
        await vm.LastReload;
        Assert.False(vm.ShowFolderColumn);
        Assert.Contains(fixture.Queries, q => q.FolderId == SyncCoordinator.InboxScopeId);
    }

    [Fact]
    public async Task Tree_without_matching_folders_says_so()
    {
        var account = MainViewModelFixture.Account("Tree") with { MonitoredFolders = ["Gone"] };
        var fixture = new MainViewModelFixture(account);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();

        node.IsExpanded = true;
        await node.FolderLoad;

        Assert.Equal(Strings.Nav_NoMonitoredFolders, Assert.IsType<PlaceholderNodeViewModel>(Assert.Single(node.Children)).Name);
    }

    [Fact]
    public async Task Flat_account_lists_every_folder_together_with_a_folder_column()
    {
        var account = WithView(MainViewModelFixture.Account("Flat") with { MonitorAllFolders = true }, FolderDisplayMode.Flat);
        var fixture = new MainViewModelFixture(account);
        fixture.Folders.Add(new MailFolder("Work/Projects", "Projects", FolderRole.None, FolderKind.Folder));
        fixture.AddMessage(account, "In inbox", folderId: "INBOX");
        fixture.AddMessage(account, "In projects", folderId: "Work/Projects");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        Assert.True(node.IsFlat);
        Assert.Empty(node.Children);

        node.IsExpanded = true;
        Assert.Empty(node.Children);

        vm.SelectedNode = node;
        await vm.LastReload;
        Assert.True(vm.ShowFolderColumn);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Contains(fixture.Queries, q => q.FolderId is null && q.Accounts.SequenceEqual([account.Id]));

        // The folder names are loaded once and the list is reloaded with them.
        await WaitForAsync(() => vm.Messages.Any(m => m.FolderName == "Projects"), fixture);
        Assert.Contains(vm.Messages, m => m.Subject == "In projects" && m.FolderName == "Projects");

        vm.SelectedNode = vm.Navigation[0];
        await vm.LastReload;
        Assert.False(vm.ShowFolderColumn);
    }

    [Fact]
    public async Task Changing_the_view_from_the_navigation_context_menu_saves_the_account_and_reloads()
    {
        var account = MainViewModelFixture.Account("Menu");
        var fixture = WithUpdates(new MainViewModelFixture(account));
        fixture.AddMessage(account, "read", isRead: true);
        fixture.AddMessage(account, "unread", isRead: false, isFlagged: true);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        node.IsExpanded = true;
        await node.FolderLoad;
        var folder = node.Children.OfType<FolderNodeViewModel>().Single();
        vm.SelectedNode = folder;
        await vm.LastReload;

        await node.SetFolderDisplayCommand.ExecuteAsync(FolderDisplayMode.Flat);
        await vm.LastReload;

        await fixture.Accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => a.Id == account.Id && a.View.FolderDisplay == FolderDisplayMode.Flat),
            Arg.Any<CancellationToken>());
        Assert.True(node.IsFlat);
        Assert.Empty(node.Children);
        Assert.Same(node, vm.SelectedNode);
        Assert.True(vm.ShowFolderColumn);

        await node.SetReadFilterCommand.ExecuteAsync(ReadStateFilter.UnreadOnly);
        await vm.LastReload;
        Assert.True(node.IsReadFilterUnread);
        Assert.Equal(["unread"], vm.Messages.Select(m => m.Subject));

        await node.ToggleFlaggedOnlyCommand.ExecuteAsync(null);
        await vm.LastReload;
        Assert.True(node.IsFlaggedOnly);
        Assert.Equal(FolderDisplayMode.Flat, node.View.FolderDisplay);
        Assert.Equal(["unread"], vm.Messages.Select(m => m.Subject));

        await node.SetFolderDisplayCommand.ExecuteAsync(FolderDisplayMode.FolderTree);
        Assert.True(node.IsFolderTree);
        Assert.IsType<PlaceholderNodeViewModel>(Assert.Single(node.Children));
    }

    [Fact]
    public async Task Failed_view_change_is_reported_and_keeps_the_view()
    {
        var account = MainViewModelFixture.Account("Menu");
        var fixture = new MainViewModelFixture(account);
        fixture.Accounts.UpdateAsync(default!, Ct).ThrowsAsyncForAnyArgs(new IOException("disk"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();

        await node.SetFolderDisplayCommand.ExecuteAsync(FolderDisplayMode.Flat);

        Assert.True(node.IsFolderTree);
        Assert.Equal(Strings.Accounts_Error, vm.StatusMessage);
    }

    [Fact]
    public async Task Account_settings_command_opens_the_accounts_window_on_that_account()
    {
        var account = MainViewModelFixture.Account("Menu");
        var fixture = new MainViewModelFixture(account);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();

        await node.OpenAccountSettingsCommand.ExecuteAsync(null);

        await fixture.Navigator.Received(1).ShowAccountSettingsAsync(account.Id);
    }

    [Fact]
    public void Pop3_account_node_has_no_folder_options()
    {
        var pop3 = MainViewModelFixture.Account("Pop") with { Protocol = MailProtocol.Pop3 };
        var node = new AccountNodeViewModel(pop3, (_, _) => Task.FromResult<IReadOnlyList<MailFolder>>([]));

        Assert.False(node.SupportsFolderOptions);
        Assert.True(new AccountNodeViewModel(MainViewModelFixture.Account("Mock"), (_, _) => Task.FromResult<IReadOnlyList<MailFolder>>([])).SupportsFolderOptions);
    }

    [Fact]
    public void Hand_edited_undefined_view_values_are_normalized()
    {
        var view = AccountNodeViewModel.Normalize(new AccountViewSettings { FolderDisplay = (FolderDisplayMode)7, ReadFilter = (ReadStateFilter)9, FlaggedOnly = true });

        Assert.Equal(FolderDisplayMode.FolderTree, view.FolderDisplay);
        Assert.Equal(ReadStateFilter.All, view.ReadFilter);
        Assert.True(view.FlaggedOnly);
        Assert.Equal(new AccountViewSettings(), AccountNodeViewModel.Normalize(null));
    }

    private static async Task WaitForAsync(Func<bool> condition, MainViewModelFixture fixture)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            fixture.Time.Advance(MainWindowViewModel.ReloadDebounce);
            await Task.Delay(10, Ct);
        }

        Assert.True(condition());
    }
}

/// <summary>Which folders "monitor all folders" selects, and the bound.</summary>
public sealed class MonitoredFolderSelectionTests
{
    private static AccountSettings Imap(Func<AccountSettings, AccountSettings>? customize = null)
    {
        var account = new AccountSettings { Id = AccountId.New(), DisplayName = "IMAP", Protocol = MailProtocol.Imap };
        return customize?.Invoke(account) ?? account;
    }

    private static MailFolder Folder(string id, FolderRole role = FolderRole.None) => new(id, id, role, FolderKind.Folder);

    private static readonly MailFolder[] Mailbox =
    [
        Folder("Archive", FolderRole.Archive),
        Folder("INBOX", FolderRole.Inbox),
        Folder("Trash", FolderRole.Trash),
        Folder("Junk", FolderRole.Junk),
        Folder("Drafts", FolderRole.Drafts),
        Folder("Sent", FolderRole.Sent),
        Folder("[Gmail]/All Mail", FolderRole.All),
        Folder("Projects"),
    ];

    [Fact]
    public void All_folders_excludes_trash_junk_drafts_sent_and_all_mail_and_puts_the_inbox_first()
    {
        var selection = MonitoredFolderSelection.Select(Imap(a => a with { MonitorAllFolders = true }), Mailbox);

        Assert.Equal(["INBOX", "Archive", "Projects"], selection.Folders.Select(f => f.Id));
        Assert.False(selection.Truncated);
        Assert.Equal(3, selection.Candidates);
    }

    [Fact]
    public void Excluded_roles_can_be_included_individually()
    {
        var account = Imap(a => a with
        {
            MonitorAllFolders = true,
            AllFolders = new AllFoldersMonitoringOptions { IncludeTrash = true, IncludeSent = true },
        });

        var ids = MonitoredFolderSelection.Select(account, Mailbox).Folders.Select(f => f.Id).ToList();

        Assert.Equal(["INBOX", "Archive", "Trash", "Sent", "Projects"], ids);
        Assert.False(MonitoredFolderSelection.IsIncludedRole(FolderRole.All, new AllFoldersMonitoringOptions { IncludeTrash = true, IncludeJunk = true, IncludeDrafts = true, IncludeSent = true }));
    }

    [Fact]
    public void All_folders_is_bounded_and_reports_truncation()
    {
        var many = Enumerable.Range(0, MonitoredFolderSelection.MaxFolders + 50).Select(i => Folder("F" + i)).Append(Folder("INBOX", FolderRole.Inbox)).ToList();

        var selection = MonitoredFolderSelection.Select(Imap(a => a with { MonitorAllFolders = true }), many);

        Assert.True(selection.Truncated);
        Assert.Equal(MonitoredFolderSelection.MaxFolders + 51, selection.Candidates);
        Assert.Equal(MonitoredFolderSelection.MaxFolders, selection.Folders.Count);
        Assert.Equal("INBOX", selection.Folders[0].Id);
    }

    [Fact]
    public void Duplicate_and_empty_identifiers_are_ignored()
    {
        MailFolder[] folders = [Folder("INBOX", FolderRole.Inbox), Folder("A"), Folder("A"), Folder(string.Empty)];

        var selection = MonitoredFolderSelection.Select(Imap(a => a with { MonitorAllFolders = true }), folders);

        Assert.Equal(["INBOX", "A"], selection.Folders.Select(f => f.Id));
    }

    [Fact]
    public void Default_monitors_only_the_inbox_and_an_explicit_list_monitors_exactly_those()
    {
        Assert.Equal(["INBOX"], MonitoredFolderSelection.Select(Imap(), Mailbox).Folders.Select(f => f.Id));
        Assert.Equal(
            ["Archive", "Projects"],
            MonitoredFolderSelection.Select(Imap(a => a with { MonitoredFolders = ["Projects", "Archive", "Missing"] }), Mailbox).Folders.Select(f => f.Id));
    }

    [Fact]
    public void Pop3_ignores_monitor_all_folders()
    {
        var pop3 = Imap(a => a with { Protocol = MailProtocol.Pop3, MonitorAllFolders = true });

        Assert.False(MonitoredFolderSelection.UsesAllFolders(pop3));
        Assert.Equal(["INBOX"], MonitoredFolderSelection.Select(pop3, Mailbox).Folders.Select(f => f.Id));
    }

    [Fact]
    public void The_inbox_keeps_the_default_scope_except_in_an_explicit_list()
    {
        var inbox = Folder("INBOX", FolderRole.Inbox);

        Assert.Null(MonitoredFolderSelection.RequestFolderId(Imap(), inbox));
        Assert.Equal(SyncCoordinator.InboxScopeId, MonitoredFolderSelection.ScopeId(Imap(a => a with { MonitorAllFolders = true }), inbox));
        Assert.Equal("INBOX", MonitoredFolderSelection.ScopeId(Imap(a => a with { MonitoredFolders = ["INBOX"] }), inbox));
        Assert.Equal("Projects", MonitoredFolderSelection.ScopeId(Imap(a => a with { MonitorAllFolders = true }), Folder("Projects")));
    }
}
