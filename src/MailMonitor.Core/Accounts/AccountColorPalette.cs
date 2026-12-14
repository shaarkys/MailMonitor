namespace MailMonitor.Core.Accounts;

/// <summary>
/// The account colours offered by the user interface and the deterministic choice of a default colour for a new
/// account. Single source of truth for the account wizard, the Accounts window, imports and demo accounts.
/// Colours are <c>#RRGGBB</c> strings (configuration format, see <see cref="AccountSettings.Color"/>).
/// </summary>
public static class AccountColorPalette
{
    /// <summary>The palette in the order in which defaults are handed out.</summary>
    public static IReadOnlyList<string> Colors { get; } =
    [
        "#2E7D32", "#1565C0", "#C62828", "#6A1B9A", "#EF6C00",
        "#00838F", "#AD1457", "#4E342E", "#455A64", "#9E9D24",
    ];

    /// <summary>
    /// Validates a colour from configuration, an import or user input and returns it as upper-case <c>#RRGGBB</c>.
    /// Anything else (null, named colours, alpha, short forms, stray characters) is rejected.
    /// </summary>
    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (value is not { Length: 7 } || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!char.IsAsciiHexDigit(value[i]))
            {
                return false;
            }
        }

        normalized = value.ToUpperInvariant();
        return true;
    }

    /// <summary>The normalized colour, or null when <paramref name="value"/> is not a valid <c>#RRGGBB</c> colour.</summary>
    public static string? Normalize(string? value) => TryNormalize(value, out var normalized) ? normalized : null;

    /// <summary>
    /// The default colour for one more account: the first palette colour no account uses yet. When every palette colour
    /// is in use, the palette is cycled: the least-used colour is chosen (palette order breaks ties), so the colours stay
    /// evenly spread. Invalid or missing entries in <paramref name="usedColors"/> are ignored. Deterministic.
    /// </summary>
    public static string NextColor(IEnumerable<string?> usedColors)
    {
        ArgumentNullException.ThrowIfNull(usedColors);
        var counts = new int[Colors.Count];
        foreach (var color in usedColors)
        {
            if (IndexOf(color) is var index and >= 0)
            {
                counts[index]++;
            }
        }

        var best = 0;
        for (var i = 1; i < counts.Length; i++)
        {
            if (counts[i] < counts[best])
            {
                best = i;
            }
        }

        return Colors[best];
    }

    /// <summary>
    /// The colour each account is shown with, in the given order: a valid stored colour as it is, otherwise a stable
    /// fallback chosen with <see cref="NextColor"/> against all stored colours and the fallbacks chosen before it. Used
    /// for display only (configurations written before colours were assigned are not rewritten). The result has the
    /// same length and order as <paramref name="colors"/>.
    /// </summary>
    public static IReadOnlyList<string> Resolve(IReadOnlyList<string?> colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        var used = new List<string?>(colors.Count);
        used.AddRange(colors.Select(Normalize).Where(c => c is not null));
        var result = new string[colors.Count];
        for (var i = 0; i < colors.Count; i++)
        {
            if (Normalize(colors[i]) is { } stored)
            {
                result[i] = stored;
                continue;
            }

            var fallback = NextColor(used);
            used.Add(fallback);
            result[i] = fallback;
        }

        return result;
    }

    /// <summary>Effective display colours keyed by account (see <see cref="Resolve"/>); accounts keep their list order.</summary>
    public static IReadOnlyDictionary<AccountId, string> ResolveAccounts(IReadOnlyList<AccountSettings> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var ordered = accounts.OrderBy(a => a.SortOrder).ThenBy(a => a.Id.ToString(), StringComparer.Ordinal).ToList();
        var colors = Resolve([.. ordered.Select(a => a.Color)]);
        var result = new Dictionary<AccountId, string>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            result.TryAdd(ordered[i].Id, colors[i]);
        }

        return result;
    }

    private static int IndexOf(string? color)
    {
        if (!TryNormalize(color, out var normalized))
        {
            return -1;
        }

        for (var i = 0; i < Colors.Count; i++)
        {
            if (string.Equals(Colors[i], normalized, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
