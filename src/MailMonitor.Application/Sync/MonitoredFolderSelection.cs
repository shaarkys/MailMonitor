using System.Collections.Frozen;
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
/// <see cref="AccountSettings.AllFolders"/>), except the subfolders of an excluded Trash or Junk folder, except the folders in
/// <see cref="AccountSettings.ExcludedFolders"/> with their subfolders, and except "All mail" (it duplicates every other folder), bounded by
/// <see cref="MaxFolders"/>. The inbox keeps the default inbox scope, so switching between the default and "all folders"
/// does not restart the inbox listing.</item>
/// </list>
/// </summary>
public static class MonitoredFolderSelection
{
    /// <summary>Upper bound of folders monitored with <see cref="AccountSettings.MonitorAllFolders"/>.</summary>
    public const int MaxFolders = 200;

    private const int MaxFolderDepth = 64;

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

    /// <summary>The role that decides whether a folder qualifies: its own, or the one its name suggests.</summary>
    public static FolderRole EffectiveRole(MailFolder folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return folder.Role != FolderRole.None ? folder.Role : folder.NameRole;
    }

    /// <summary>For every folder of the provider's list: true when neither it nor a folder above it is a junk folder.</summary>
    public static IReadOnlyDictionary<string, bool> FindFoldersOutsideJunk(IEnumerable<MailFolder> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var byId = new Dictionary<string, MailFolder>(StringComparer.Ordinal);
        foreach (var folder in folders.Where(f => f is not null && !string.IsNullOrEmpty(f.Id)))
        {
            byId.TryAdd(folder.Id, folder);
        }

        return byId.ToFrozenDictionary(p => p.Key, p => IsOutside(p.Value), StringComparer.Ordinal);

        bool IsOutside(MailFolder folder)
        {
            var current = folder;
            for (var depth = 0; depth < MaxFolderDepth; depth++)
            {
                if (EffectiveRole(current) == FolderRole.Junk)
                {
                    return false;
                }

                if (current.ParentId is not { } parentId || !byId.TryGetValue(parentId, out var parent))
                {
                    return true;
                }

                current = parent;
            }

            return false;
        }
    }

    /// <summary>True when the user can exclude this folder (by identifier or cache scope): not the inbox, and another one remains.</summary>
    public static bool CanExclude(AccountSettings settings, string? folderId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return !string.IsNullOrEmpty(folderId)
            && !string.Equals(folderId, SyncCoordinator.InboxScopeId, StringComparison.OrdinalIgnoreCase)
            && (UsesAllFolders(settings)
                || (settings.Protocol != MailProtocol.Pop3 && settings.MonitoredFolders.Count > 1 && settings.MonitoredFolders.Contains(folderId, StringComparer.Ordinal)));
    }

    /// <summary>The settings without <paramref name="folderId"/> (<see cref="CanExclude"/> must be true).</summary>
    public static AccountSettings Exclude(AccountSettings settings, string folderId)
    {
        if (!CanExclude(settings, folderId))
        {
            throw new ArgumentException("The folder cannot be excluded.", nameof(folderId));
        }

        return UsesAllFolders(settings)
            ? settings with { ExcludedFolders = [.. (settings.ExcludedFolders ?? []).Append(folderId).Distinct(StringComparer.Ordinal)] }
            : settings with { MonitoredFolders = [.. settings.MonitoredFolders.Where(f => !string.Equals(f, folderId, StringComparison.Ordinal))] };
    }

    private static Func<MailFolder, bool> CreateFilter(AccountSettings settings, List<MailFolder> folders)
    {
        var byId = folders.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var excluded = (settings.ExcludedFolders ?? []).ToHashSet(StringComparer.Ordinal);
        return folder =>
        {
            if (folder.Role == FolderRole.Inbox)
            {
                return true;
            }

            if (!IsIncludedRole(EffectiveRole(folder), settings.AllFolders))
            {
                return false;
            }

            // The parents come from the server: a cycle must not hang the check.
            var current = folder;
            for (var depth = 0; depth < MaxFolderDepth; depth++)
            {
                if (excluded.Contains(current.Id)
                    || (EffectiveRole(current) is FolderRole.Trash or FolderRole.Junk && !IsIncludedRole(EffectiveRole(current), settings.AllFolders)))
                {
                    return false;
                }

                if (current.ParentId is not { } parentId || !byId.TryGetValue(parentId, out var parent))
                {
                    break;
                }

                current = parent;
            }

            return true;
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
                .Where(CreateFilter(settings, distinct))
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
