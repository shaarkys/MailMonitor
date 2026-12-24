using MailKit;
using MailKit.Net.Imap;
using MailMonitor.Core.Messages;
using MailMonitor.Security.Text;
using MailFolder = MailMonitor.Core.Messages.MailFolder;

namespace MailMonitor.Providers.MailKit.Imap;

/// <summary>
/// Folder discovery and role mapping (imap-pop3.md §5.7, capabilities.md §2). Roles come from, in order:
/// RFC 6154 special-use attributes in the LIST response, MailKit's special-folder lookup (SPECIAL-USE or
/// Gmail XLIST), and a name heuristic including common localized names. Folders whose names contain
/// control characters are ignored (hostile server).
/// </summary>
internal static class ImapFolderRoles
{
    private static readonly (FolderRole Role, string[] Names)[] NameHeuristics =
    [
        (FolderRole.Trash, ["Trash", "Deleted Items", "Deleted Messages", "Deleted", "Bin", "Koš", "Odstraněná pošta", "Smazané", "[Gmail]/Trash", "[Gmail]/Bin"]),
        (FolderRole.Junk, ["Junk", "Junk E-mail", "Junk Email", "Spam", "Bulk Mail", "Nevyžádaná pošta", "[Gmail]/Spam"]),
        (FolderRole.Archive, ["Archive", "Archives", "Archiv"]),
        (FolderRole.Sent, ["Sent", "Sent Items", "Sent Messages", "Sent Mail", "Odeslaná pošta", "Odeslané", "[Gmail]/Sent Mail"]),
        (FolderRole.Drafts, ["Drafts", "Koncepty", "Rozepsané", "[Gmail]/Drafts"]),
    ];

    private static readonly (FolderAttributes Attribute, FolderRole Role)[] AttributeRoles =
    [
        (FolderAttributes.Trash, FolderRole.Trash),
        (FolderAttributes.Junk, FolderRole.Junk),
        (FolderAttributes.Archive, FolderRole.Archive),
        (FolderAttributes.Sent, FolderRole.Sent),
        (FolderAttributes.Drafts, FolderRole.Drafts),
        (FolderAttributes.All, FolderRole.All),
    ];

    private static readonly (SpecialFolder Special, FolderRole Role)[] SpecialFolders =
    [
        (SpecialFolder.Trash, FolderRole.Trash),
        (SpecialFolder.Junk, FolderRole.Junk),
        (SpecialFolder.Archive, FolderRole.Archive),
        (SpecialFolder.Sent, FolderRole.Sent),
        (SpecialFolder.Drafts, FolderRole.Drafts),
        (SpecialFolder.All, FolderRole.All),
    ];

    /// <summary>Lists all folders of the personal namespace (or the root namespace without NAMESPACE support).</summary>
    public static async Task<IReadOnlyList<IMailFolder>> ListAsync(ImapClient client, CancellationToken cancellationToken)
    {
        var folderNamespace = client.PersonalNamespaces.Count > 0
            ? client.PersonalNamespaces[0]
            : new FolderNamespace(client.Inbox.DirectorySeparator == '\0' ? '/' : client.Inbox.DirectorySeparator, string.Empty);
        var folders = await client.GetFoldersAsync(folderNamespace, StatusItems.None, false, cancellationToken).ConfigureAwait(false);
        var result = new List<IMailFolder>(folders.Count + 1);
        if (!folders.Any(f => string.Equals(f.FullName, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(client.Inbox);
        }

        result.AddRange(folders.Where(f => IsUsableName(f.FullName)));
        return result;
    }

    /// <summary>Maps each role to the full name of the folder that has it (Inbox is always present).</summary>
    public static Dictionary<FolderRole, string> Resolve(ImapClient client, IReadOnlyList<IMailFolder> folders)
    {
        var roles = new Dictionary<FolderRole, string> { [FolderRole.Inbox] = client.Inbox.FullName };
        var selectable = folders.Where(IsSelectable).ToList();

        foreach (var (attribute, role) in AttributeRoles)
        {
            var match = selectable.FirstOrDefault(f => f.Attributes.HasFlag(attribute));
            if (match is not null)
            {
                roles.TryAdd(role, match.FullName);
            }
        }

        foreach (var (special, role) in SpecialFolders)
        {
            if (roles.ContainsKey(role))
            {
                continue;
            }

            try
            {
                if (client.GetFolder(special) is { } folder && IsSelectable(folder) && IsUsableName(folder.FullName))
                {
                    roles[role] = folder.FullName;
                }
            }
            catch (NotSupportedException)
            {
                // Neither SPECIAL-USE nor XLIST: only the name heuristic below can help.
                break;
            }
        }

        foreach (var (role, names) in NameHeuristics)
        {
            if (roles.ContainsKey(role))
            {
                continue;
            }

            foreach (var name in names)
            {
                var match = selectable.FirstOrDefault(f => HasName(f, name, client.Inbox.FullName));
                if (match is not null)
                {
                    roles[role] = match.FullName;
                    break;
                }
            }
        }

        return roles;
    }

    private static bool HasName(IMailFolder folder, string name, string inbox) =>
        string.Equals(folder.FullName, name, StringComparison.OrdinalIgnoreCase)
        || (folder.ParentFolder is { } parent && string.Equals(parent.FullName, inbox, StringComparison.OrdinalIgnoreCase)
            && string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The role a folder's name suggests (a second Trash, Junk, Sent or Drafts folder next to the server's own).</summary>
    private static FolderRole RoleByName(IMailFolder folder, IReadOnlyDictionary<FolderRole, string> roles)
    {
        var inbox = roles.GetValueOrDefault(FolderRole.Inbox) ?? "INBOX";
        return NameHeuristics.FirstOrDefault(h => h.Role != FolderRole.Archive && h.Names.Any(n => HasName(folder, n, inbox))).Role;
    }

    public static MailFolder ToMailFolder(IMailFolder folder, IReadOnlyDictionary<FolderRole, string> roles)
    {
        var role = roles.FirstOrDefault(r => string.Equals(r.Value, folder.FullName, StringComparison.Ordinal)).Key;
        var parent = folder.ParentFolder is { } p && !string.IsNullOrEmpty(p.FullName) ? p.FullName : null;
        var displayName = DisplayTextSanitizer.CleanSingleLine(
            role == FolderRole.Inbox ? folder.FullName : folder.Name, 256);
        return new MailFolder(folder.FullName, displayName.Length == 0 ? "?" : displayName, role, FolderKind.Folder, parent,
            NameRole: role == FolderRole.None ? RoleByName(folder, roles) : FolderRole.None);
    }

    public static bool IsSelectable(IMailFolder folder) =>
        !folder.Attributes.HasFlag(FolderAttributes.NoSelect) && !folder.Attributes.HasFlag(FolderAttributes.NonExistent);

    /// <summary>Folder names with control characters (including LF, the key separator) are not used.</summary>
    public static bool IsUsableName(string? fullName) =>
        !string.IsNullOrEmpty(fullName) && fullName.Length <= 1024 && !fullName.Any(DisplayTextSanitizer.IsControl);
}
