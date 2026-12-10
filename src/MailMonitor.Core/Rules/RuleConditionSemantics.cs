using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MailMonitor.Core.Rules;

/// <summary>Value type of a <see cref="RuleField"/>.</summary>
internal enum RuleFieldKind
{
    Unknown = 0,
    Text = 1,
    Number = 2,
    Boolean = 3,
}

/// <summary>Field/operator typing and pattern construction shared by <see cref="RuleEvaluator"/> and <see cref="RuleValidator"/>.</summary>
internal static class RuleConditionSemantics
{
    public static RuleFieldKind GetFieldKind(RuleField field) => field switch
    {
        RuleField.SenderAddress or RuleField.SenderDisplayName or RuleField.SenderDomain or RuleField.Subject
            or RuleField.Recipient or RuleField.Header or RuleField.Body or RuleField.Account or RuleField.Folder
            => RuleFieldKind.Text,
        RuleField.SizeBytes or RuleField.AgeMinutes => RuleFieldKind.Number,
        RuleField.HasAttachments or RuleField.IsRead => RuleFieldKind.Boolean,
        _ => RuleFieldKind.Unknown,
    };

    public static bool IsOperatorSupported(RuleFieldKind kind, RuleOperator op) => kind switch
    {
        RuleFieldKind.Text => op is RuleOperator.Equals or RuleOperator.Contains or RuleOperator.StartsWith
            or RuleOperator.EndsWith or RuleOperator.Wildcard or RuleOperator.Regex,
        RuleFieldKind.Number => op is RuleOperator.Equals or RuleOperator.GreaterThan or RuleOperator.LessThan
            or RuleOperator.GreaterOrEqual or RuleOperator.LessOrEqual,
        RuleFieldKind.Boolean => op is RuleOperator.IsTrue or RuleOperator.IsFalse,
        _ => false,
    };

    public static bool IsPatternOperator(RuleOperator op) => op is RuleOperator.Regex or RuleOperator.Wildcard;

    public static bool TryParseNumber(string? value, out long number) =>
        long.TryParse(value?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);

    /// <summary>
    /// Canonical composition so that precomposed and decomposed diacritics (e.g. "č" vs "c" + caron) compare equal.
    /// </summary>
    public static string Normalize(string value) =>
        value.IsNormalized(NormalizationForm.FormC) ? value : value.Normalize(NormalizationForm.FormC);

    public static RegexOptions GetRegexOptions(RuleCondition condition, bool isWildcard)
    {
        var options = RegexOptions.CultureInvariant;
        if (!condition.CaseSensitive)
        {
            options |= RegexOptions.IgnoreCase;
        }

        // Wildcards treat the input as one string: '*' must span line breaks in multi-line bodies.
        if (isWildcard)
        {
            options |= RegexOptions.Singleline;
        }

        return options;
    }

    /// <summary>Converts a glob (<c>*</c> any run, <c>?</c> one character) into an anchored regex with every other character escaped.</summary>
    public static string WildcardToRegex(string wildcard)
    {
        var builder = new StringBuilder(wildcard.Length + 8);
        builder.Append(@"\A");
        var previousWasStar = false;
        foreach (var rune in wildcard.EnumerateRunes())
        {
            if (rune.Value == '*')
            {
                // Consecutive stars are equivalent to one and would only add backtracking.
                if (!previousWasStar)
                {
                    builder.Append(".*");
                }

                previousWasStar = true;
                continue;
            }

            previousWasStar = false;
            builder.Append(rune.Value == '?' ? "." : Regex.Escape(rune.ToString()));
        }

        builder.Append(@"\z");
        return builder.ToString();
    }

    /// <summary>Regex source for a pattern condition: the pattern itself, or the converted wildcard.</summary>
    public static string GetRegexSource(RuleCondition condition) =>
        condition.Operator == RuleOperator.Wildcard
            ? WildcardToRegex(Normalize(condition.Value))
            : Normalize(condition.Value);

    /// <summary>Describes a regex parse failure without echoing the pattern text.</summary>
    public static string DescribeParseError(ArgumentException exception) =>
        exception is RegexParseException parse
            ? string.Create(CultureInfo.InvariantCulture, $"invalid regular expression ({parse.Error} at offset {parse.Offset})")
            : "invalid regular expression";
}
