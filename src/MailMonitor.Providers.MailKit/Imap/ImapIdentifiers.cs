using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace MailMonitor.Providers.MailKit.Imap;

/// <summary>
/// IMAP <c>ProviderMessageId</c>: <c>"{folderFullName}\n{uidValidity}\n{uid}"</c> (provider-contract.md §3).
/// The folder full name is the decoded name returned by the server; UIDVALIDITY and UID are unsigned
/// decimal integers. LF cannot occur in an IMAP mailbox name, and parsing splits from the end, so a hostile
/// folder name cannot shift the numeric parts.
/// </summary>
internal readonly record struct ImapMessageId(string FolderFullName, uint UidValidity, uint Uid)
{
    /// <summary>Cache limit of <c>ProviderMessageId</c> (provider-contract.md §3).</summary>
    public const int MaxLength = 4096;

    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{FolderFullName}\n{UidValidity}\n{Uid}");

    public static bool TryParse(string? value, [NotNullWhen(true)] out ImapMessageId? id)
    {
        id = null;
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        var last = value.LastIndexOf('\n');
        if (last <= 0)
        {
            return false;
        }

        var middle = value.LastIndexOf('\n', last - 1);
        if (middle < 0)
        {
            return false;
        }

        var folder = value[..middle];
        if (!uint.TryParse(value.AsSpan(middle + 1, last - middle - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var validity)
            || !uint.TryParse(value.AsSpan(last + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            || uid == 0 || validity == 0)
        {
            return false;
        }

        id = new ImapMessageId(folder, validity, uid);
        return true;
    }
}

/// <summary>
/// IMAP synchronization cursor <c>"{uidValidity}:{highestModSeq}:{uidNext}"</c> (provider-contract.md §4.6):
/// decimal numbers, <c>highestModSeq</c> = 0 without CONDSTORE. An unparsable cursor means
/// <see cref="Core.Providers.SyncResultKind.CursorInvalid"/>.
/// </summary>
internal readonly record struct ImapCursor(uint UidValidity, ulong HighestModSeq, uint UidNext)
{
    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{UidValidity}:{HighestModSeq}:{UidNext}");

    public static bool TryParse(string? value, out ImapCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrEmpty(value) || value.Length > 64)
        {
            return false;
        }

        var parts = value.Split(':');
        if (parts.Length != 3
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var validity)
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var modSeq)
            || !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var uidNext)
            || validity == 0 || uidNext == 0)
        {
            return false;
        }

        cursor = new ImapCursor(validity, modSeq, uidNext);
        return true;
    }
}
