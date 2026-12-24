using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace MailMonitor.Core.Updates;

/// <summary>
/// A version as defined by Semantic Versioning 2.0 (<c>1.2.3</c>, <c>1.2.3-beta.4</c>), with its ordering: a pre-release
/// comes before the version it leads to. Build metadata is not accepted.
/// </summary>
public sealed class SemanticVersion
{
    private const int MaxLength = 64;
    private readonly int[] _core;
    private readonly string[] _prerelease;

    private SemanticVersion(int[] core, string[] prerelease)
    {
        _core = core;
        _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length > 0;

    /// <summary>Parses untrusted text strictly; only ASCII digits, letters, '-' and '.' can be part of the result.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var numbers = (dash < 0 ? text : text[..dash]).Split('.');
        string[] prerelease = dash < 0 ? [] : text[(dash + 1)..].Split('.');
        if (numbers.Length != 3)
        {
            return false;
        }

        var core = new int[3];
        for (var i = 0; i < core.Length; i++)
        {
            if (!IsNumber(numbers[i]) || !int.TryParse(numbers[i], NumberStyles.None, CultureInfo.InvariantCulture, out core[i]))
            {
                return false;
            }
        }

        if (prerelease.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || (p.All(char.IsAsciiDigit) && !IsNumber(p))))
        {
            return false;
        }

        version = new SemanticVersion(core, prerelease);
        return true;
    }

    /// <summary>Negative, zero or positive when this version is older than, the same as or newer than <paramref name="other"/>.</summary>
    public int CompareTo(SemanticVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (var i = 0; i < _core.Length; i++)
        {
            if (_core[i] != other._core[i])
            {
                return _core[i].CompareTo(other._core[i]);
            }
        }

        if (IsPrerelease != other.IsPrerelease)
        {
            return IsPrerelease ? -1 : 1;
        }

        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            var result = ComparePart(_prerelease[i], other._prerelease[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    public override string ToString() =>
        string.Join('.', _core.Select(n => n.ToString(CultureInfo.InvariantCulture))) + (IsPrerelease ? "-" + string.Join('.', _prerelease) : string.Empty);

    private static int ComparePart(string left, string right)
    {
        var leftNumeric = left.All(char.IsAsciiDigit);
        if (leftNumeric != right.All(char.IsAsciiDigit))
        {
            return leftNumeric ? -1 : 1;
        }

        // Numbers have no leading zeros, so the longer one is the larger one.
        return leftNumeric && left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);
    }

    private static bool IsNumber(string text) => text.Length > 0 && text.All(char.IsAsciiDigit) && (text.Length == 1 || text[0] != '0');
}
