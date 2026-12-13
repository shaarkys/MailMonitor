using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Sync;

/// <summary>Result of choosing the folders to monitor from a provider's folder list.</summary>
/// <param name="Folders">Monitored folders, in provider order (inbox first when present).</param>
/// <param name="Truncated">True when more folders qualified than <see cref="MonitoredFolderSelection.MaxFolders"/>.</param>
/// <param name="Candidates">Number of folders that qualified before the bound was applied.</param>
public sealed record FolderSelection(IReadOnlyList<MailFolder> Folders, bool Truncated, int Candidates);

/// <summary>
/// Which folders of an account are monitored and which cache scope each one uses. Shared by the sync coordinator
/// and the UI (navigation tree, Accounts window), so both agree on the rules.
/// <list type="bullet">
/// <item>Default (no folders configured, <see cref="AccountSettings.MonitorAllFolders"/> off): only the inbox, cache scope
/// <see cref="SyncCoordinator.InboxScopeId"/>.</item>
/// <item>Explicit list (<see cref="AccountSettings.MonitoredFolders"/>): exactly those folder identifiers, each its own scope.</item>
/// <item>All folders: every listed folder except Trash, Junk, Drafts and Sent (unless included in
/// <see cref="AccountSettings.AllFolders"/>) and except "All mail" (it duplicates every other folder), bounded by
/// <see cref="MaxFolders"/>. The inbox keeps the default inbox scope, so switching between the default and "all folders"
/// does not restart the inbox listing.</item>
/// </list>
/// </summary>
public static class MonitoredFolderSelection
{
    /// <summary>Upper bound of folders monitored with <see cref="AccountSettings.MonitorAllFolders"/>.</summary>
    public const int MaxFolders = 200;

    /// <summary>True when the account monitors every folder (discovered from the provider on each synchronization).</summary>
    public static bool UsesAllFolders(AccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.MonitorAllFolders && settings.Protocol != MailProtocol.Pop3;
    }

    /// <summary>True when a folder of this role qualifies for "all folders" with the given options.</summary>
    public static bool IsIncludedRole(FolderRole role, AllFoldersMonitoringOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return role switch
        {
            FolderRole.Trash => options.IncludeTrash,
            FolderRole.Junk => options.IncludeJunk,
            FolderRole.Drafts => options.IncludeDrafts,
            FolderRole.Sent => options.IncludeSent,
            FolderRole.All => false,
            _ => true,
        };
    }

    /// <summary>
    /// Chooses the monitored folders among <paramref name="folders"/> (the provider's list). Folders with an empty or
    /// duplicate identifier are skipped. In "all folders" mode at most <see cref="MaxFolders"/> are returned: the inbox
    /// first, then the rest in provider order.
    /// </summary>
    public static FolderSelection Select(AccountSettings settings, IReadOnlyList<MailFolder> folders)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(folders);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = folders.Where(f => f is not null && !string.IsNullOrEmpty(f.Id) && seen.Add(f.Id)).ToList();

        if (UsesAllFolders(settings))
        {
            var candidates = distinct
                .Where(f => IsIncludedRole(f.Role, settings.AllFolders))
                .OrderBy(f => f.Role == FolderRole.Inbox ? 0 : 1)
                .ToList();
            return candidates.Count > MaxFolders
                ? new FolderSelection([.. candidates.Take(MaxFolders)], Truncated: true, candidates.Count)
                : new FolderSelection(candidates, Truncated: false, candidates.Count);
        }

        if (settings.MonitoredFolders.Count == 0)
        {
            var inbox = distinct.Where(f => f.Role == FolderRole.Inbox).Take(1).ToList();
            return new FolderSelection(inbox, Truncated: false, inbox.Count);
        }

        var monitored = settings.MonitoredFolders.ToHashSet(StringComparer.Ordinal);
        var explicitFolders = distinct.Where(f => monitored.Contains(f.Id)).ToList();
        return new FolderSelection(explicitFolders, Truncated: false, explicitFolders.Count);
    }

    /// <summary>
    /// The provider folder identifier to request for a monitored folder: null (the provider's inbox) for the inbox in
    /// default and "all folders" mode, otherwise the folder identifier.
    /// </summary>
    public static string? RequestFolderId(AccountSettings settings, MailFolder folder)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(folder);
        return folder.Role == FolderRole.Inbox && (UsesAllFolders(settings) || settings.MonitoredFolders.Count == 0)
            ? null
            : folder.Id;
    }

    /// <summary>The cache scope identifier under which a monitored folder's messages are stored.</summary>
    public static string ScopeId(AccountSettings settings, MailFolder folder) =>
        RequestFolderId(settings, folder) ?? SyncCoordinator.InboxScopeId;
}
