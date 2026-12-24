using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Tests.Application.Fakes;
using Xunit;

namespace MailMonitor.Core.Tests.Application;

/// <summary>"Monitor all folders": folders recognised by name, subfolders and the folders excluded by the user.</summary>
public sealed class MonitoredFolderSelectionTests
{
    private static readonly AccountSettings AllFolders = TestAccounts.Imap() with { MonitorAllFolders = true };

    private static MailFolder Folder(string id, FolderRole role = FolderRole.None, string? parent = null, FolderRole nameRole = FolderRole.None) =>
        new(id, id, role, FolderKind.Folder, parent, NameRole: nameRole);

    private static IEnumerable<string> Select(AccountSettings settings, params MailFolder[] folders) =>
        MonitoredFolderSelection.Select(settings, folders).Folders.Select(f => f.Id);

    [Fact]
    public void A_second_trash_folder_follows_the_trash_option()
    {
        MailFolder[] folders =
        [
            Folder("INBOX", FolderRole.Inbox),
            Folder("Odstraněná pošta", FolderRole.Trash),
            Folder("Trash", nameRole: FolderRole.Trash),
            Folder("Projects"),
        ];

        Assert.Equal(["INBOX", "Projects"], Select(AllFolders, folders));
        Assert.Equal(4, Select(AllFolders with { AllFolders = new AllFoldersMonitoringOptions { IncludeTrash = true } }, folders).Count());
    }

    [Fact]
    public void Subfolders_of_the_trash_and_of_excluded_folders_are_left_out()
    {
        var settings = AllFolders with { ExcludedFolders = ["Lists", "INBOX", "gone"] };

        Assert.Equal(
            ["INBOX", "INBOX/Work", "Sent/2025"],
            Select(
                settings,
                Folder("INBOX", FolderRole.Inbox),
                Folder("INBOX/Work", parent: "Work-parent"),
                Folder("Trash", FolderRole.Trash),
                Folder("Trash/Old", parent: "Trash"),
                Folder("Trash/Old/Older", parent: "Trash/Old"),
                Folder("Lists"),
                Folder("Lists/Dev", parent: "Lists"),
                Folder("Sent", FolderRole.Sent),
                Folder("Sent/2025", parent: "Sent")));
    }

    [Fact]
    public void A_cycle_of_parents_from_the_server_does_not_hang()
    {
        Assert.Equal(["a", "b"], Select(AllFolders, Folder("a", parent: "b"), Folder("b", parent: "a")));
    }

    [Fact]
    public void Excluding_adds_to_the_exclusions_or_removes_from_the_chosen_folders()
    {
        var once = MonitoredFolderSelection.Exclude(AllFolders, "Lists");
        Assert.Equal(["Lists"], MonitoredFolderSelection.Exclude(once, "Lists").ExcludedFolders);

        var chosen = AllFolders with { MonitorAllFolders = false, MonitoredFolders = ["INBOX", "Lists"] };
        var left = MonitoredFolderSelection.Exclude(chosen, "Lists");
        Assert.Equal(["INBOX"], left.MonitoredFolders);
        Assert.Empty(left.ExcludedFolders);

        // The last folder stays: an empty list would mean "the inbox".
        Assert.False(MonitoredFolderSelection.CanExclude(left, "INBOX"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(SyncCoordinator.InboxScopeId)]
    public void The_inbox_cannot_be_excluded(string? folderId)
    {
        Assert.False(MonitoredFolderSelection.CanExclude(AllFolders, folderId));
        Assert.False(MonitoredFolderSelection.CanExclude(AllFolders with { Protocol = MailProtocol.Pop3 }, "Lists"));
    }
}
