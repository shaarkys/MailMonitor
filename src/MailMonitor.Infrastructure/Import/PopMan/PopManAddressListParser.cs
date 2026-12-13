using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Import;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>
/// <c>BlackList.dat</c> / <c>WhiteList.dat</c> (popman.md §6.4): one entry per line, trimmed, empty lines skipped; an
/// <c>@</c> after the first character makes an address entry, otherwise a domain entry. Entries with whitespace,
/// control characters or wildcards, and anything that is not a valid address or host name, are reported and skipped.
/// </summary>
internal static class PopManAddressListParser
{
    public static IReadOnlyList<PopManListEntry> Parse(string text, string listName, List<ImportUnsupportedItem> unsupported, List<ImportNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entries = new List<PopManListEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (entries.Count >= ImportLimits.MaxListEntries)
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, listName));
                break;
            }

            var entry = ParseEntry(line);
            if (entry is null)
            {
                unsupported.Add(new ImportUnsupportedItem
                {
                    Category = "list-entry",
                    Name = listName,
                    Reason = ImportNotice.Warning(ImportNoticeCodes.RuleListEntryInvalid, listName, lineNumber),
                });
                continue;
            }

            if (seen.Add(entry.Text))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static PopManListEntry? ParseEntry(string line)
    {
        if (line.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '*' or '?'))
        {
            return null;
        }

        var at = line.IndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            return EmailAddressNormalizer.TryNormalize(line, out var address)
                ? new PopManListEntry(address.LocalPart.ToLowerInvariant() + "@" + address.Domain, IsAddress: true)
                : null;
        }

        // "@example.com" is treated as the domain entry "example.com".
        var domain = at == 0 ? line[1..] : line;
        return EmailAddressNormalizer.TryNormalizeHostName(domain, out var host) ? new PopManListEntry(host, IsAddress: false) : null;
    }
}
