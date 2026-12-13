using System.Globalization;
using System.Text;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>One stored value: text (INI, REG_SZ) or a DWORD (registry), or an unsupported registry type.</summary>
internal sealed record PopManValue(string Name, string? Text, uint? Dword, bool IsUnsupportedType = false);

/// <summary>
/// Immutable-after-parse key tree shared by the INI and registry readers (popman.md §3.1, the <c>PopManSnapshot</c>
/// DTO of §3.4 rule 9). Section paths are matched case-insensitively; value names case-sensitively for INI sources
/// and case-insensitively for the registry, as PopMan does.
/// </summary>
internal sealed class PopManKey
{
    private readonly List<PopManKey> _children = [];
    private readonly List<PopManValue> _values = [];

    public PopManKey(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public IReadOnlyList<PopManKey> Children => _children;

    public IReadOnlyList<PopManValue> Values => _values;

    /// <summary>First child with the name (case-insensitive), as PopMan's lookup returns the first matching node.</summary>
    public PopManKey? Child(string name) =>
        _children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public PopManKey AddChild(string name)
    {
        var child = new PopManKey(name);
        _children.Add(child);
        return child;
    }

    public PopManKey GetOrAddChild(string name) => Child(name) ?? AddChild(name);

    /// <summary>Sets a value; a duplicate name (same case) replaces the earlier one ("last occurrence wins").</summary>
    public void SetValue(PopManValue value)
    {
        var index = _values.FindIndex(v => string.Equals(v.Name, value.Name, StringComparison.Ordinal));
        if (index >= 0)
        {
            _values[index] = value;
        }
        else
        {
            _values.Add(value);
        }
    }
}

/// <summary>A parsed PopMan settings tree and how it must be queried.</summary>
internal sealed class PopManSettings
{
    public PopManSettings(PopManKey root, bool valueNamesCaseSensitive)
    {
        Root = root;
        ValueNamesCaseSensitive = valueNamesCaseSensitive;
    }

    public PopManKey Root { get; }

    public bool ValueNamesCaseSensitive { get; }

    /// <summary>Resolves a backslash-separated key path (first match per segment).</summary>
    public PopManKey? GetKey(string path)
    {
        var current = Root;
        foreach (var segment in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Child(segment);
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }
}

/// <summary>Typed reads with PopMan's semantics (popman.md §3.2): <c>§</c> unescaping, <c>strtol</c>/<c>strtoul</c>.</summary>
internal sealed class PopManKeyReader
{
    private readonly PopManKey? _key;
    private readonly bool _caseSensitive;
    private readonly HashSet<string> _caseMismatches = new(StringComparer.Ordinal);

    public PopManKeyReader(PopManKey? key, bool caseSensitive)
    {
        _key = key;
        _caseSensitive = caseSensitive;
    }

    /// <summary>Value names that exist only with a different casing (ignored by PopMan, reported).</summary>
    public IReadOnlyCollection<string> CaseMismatches => _caseMismatches;

    public bool Has(string name) => Find(name) is not null;

    public PopManValue? Find(string name)
    {
        if (_key is null)
        {
            return null;
        }

        var comparison = _caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var value = _key.Values.LastOrDefault(v => string.Equals(v.Name, name, comparison));
        if (value is null && _caseSensitive && _key.Values.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            _caseMismatches.Add(name);
        }

        return value is { IsUnsupportedType: false } ? value : null;
    }

    /// <summary>Unescaped string value, or null when absent.</summary>
    public string? GetString(string name)
    {
        var value = Find(name);
        if (value is null)
        {
            return null;
        }

        return value.Text is not null
            ? Unescape(value.Text)
            : value.Dword?.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Signed integer (<c>strtol</c>), or null when absent.</summary>
    public long? GetInt(string name)
    {
        var value = Find(name);
        if (value is null)
        {
            return null;
        }

        if (value.Dword is { } dword)
        {
            return unchecked((int)dword);
        }

        var parsed = StrToL(value.Text ?? string.Empty);

        // PopMan maps a parsed LONG_MAX to -1 (popman.md §3.2).
        return parsed == int.MaxValue ? -1 : parsed;
    }

    /// <summary>Unsigned integer (<c>strtoul</c>), or null when absent.</summary>
    public long? GetUInt(string name)
    {
        var value = Find(name);
        if (value is null)
        {
            return null;
        }

        return value.Dword ?? StrToUL(value.Text ?? string.Empty);
    }

    /// <summary>Boolean: any non-zero integer is true; null when absent.</summary>
    public bool? GetBool(string name) => GetInt(name) is { } number ? number != 0 : null;

    /// <summary>PopMan's <c>§</c> escaping: <c>§§</c> → <c>§</c>, <c>§r</c> → CR, <c>§n</c> → LF, other pairs literal, trailing lone <c>§</c> dropped.</summary>
    public static string Unescape(string text)
    {
        if (!text.Contains('§', StringComparison.Ordinal))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '§')
            {
                builder.Append(c);
                continue;
            }

            if (i + 1 >= text.Length)
            {
                break;
            }

            var next = text[++i];
            switch (next)
            {
                case '§':
                    builder.Append('§');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 'n':
                    builder.Append('\n');
                    break;
                default:
                    builder.Append(c).Append(next);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>C <c>strtol</c> base 10 on a 32-bit <c>long</c>: leading whitespace, optional sign, digits; saturates; invalid → 0.</summary>
    public static long StrToL(string text)
    {
        var (negative, magnitude, any) = ParseDigits(text);
        if (!any)
        {
            return 0;
        }

        if (negative)
        {
            return magnitude > 2147483648L ? int.MinValue : -magnitude;
        }

        return Math.Min(magnitude, int.MaxValue);
    }

    /// <summary>C <c>strtoul</c> base 10 on a 32-bit <c>unsigned long</c>: a minus sign negates modulo 2^32; saturates.</summary>
    public static long StrToUL(string text)
    {
        var (negative, magnitude, any) = ParseDigits(text);
        if (!any)
        {
            return 0;
        }

        if (magnitude > uint.MaxValue)
        {
            return uint.MaxValue;
        }

        return negative ? unchecked((uint)(-magnitude)) : magnitude;
    }

    private static (bool Negative, long Magnitude, bool Any) ParseDigits(string text)
    {
        var i = 0;
        while (i < text.Length && text[i] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
        {
            i++;
        }

        var negative = false;
        if (i < text.Length && text[i] is '+' or '-')
        {
            negative = text[i] == '-';
            i++;
        }

        long magnitude = 0;
        var any = false;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            any = true;

            // Saturate well above uint.MaxValue; callers clamp.
            if (magnitude < 100_000_000_000L)
            {
                magnitude = (magnitude * 10) + (text[i] - '0');
            }

            i++;
        }

        return (negative, magnitude, any);
    }
}
