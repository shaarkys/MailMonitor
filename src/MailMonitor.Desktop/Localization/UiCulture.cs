using System.Globalization;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.Localization;

/// <summary>
/// Selects the UI language. Only the UI culture changes; dates and numbers keep the operating-system
/// locale (<see cref="CultureInfo.CurrentCulture"/>), as required by the specification.
/// </summary>
internal static class UiCulture
{
    public const string English = "en";
    public const string Czech = "cs";

    public static IReadOnlyList<string> SupportedLanguages { get; } = [English, Czech];

    /// <summary>
    /// Returns the culture for <paramref name="configuredLanguage"/> (null or empty = operating
    /// system). Unsupported languages fall back to English.
    /// </summary>
    public static CultureInfo Resolve(string? configuredLanguage, CultureInfo systemUiCulture)
    {
        ArgumentNullException.ThrowIfNull(systemUiCulture);
        var requested = string.IsNullOrWhiteSpace(configuredLanguage)
            ? systemUiCulture.TwoLetterISOLanguageName
            : configuredLanguage.Trim();

        foreach (var language in SupportedLanguages)
        {
            if (string.Equals(requested, language, StringComparison.OrdinalIgnoreCase)
                || requested.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase))
            {
                return CultureInfo.GetCultureInfo(language);
            }
        }

        return CultureInfo.GetCultureInfo(English);
    }

    /// <summary>Applies the UI culture to the resources and the current/default threads. Call once at startup.</summary>
    public static void Apply(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        Strings.Culture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <summary>Picks the plural form; Czech distinguishes 1, 2-4 and 5+ (including 0).</summary>
    public static PluralForm GetPluralForm(long count, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (count == 1)
        {
            return PluralForm.One;
        }

        if (culture.TwoLetterISOLanguageName == Czech && count is >= 2 and <= 4)
        {
            return PluralForm.Few;
        }

        return PluralForm.Many;
    }

    /// <summary>Formats a count with the resource variant suffixed "_One", "_Few" or "_Many".</summary>
    public static string FormatCount(string keyPrefix, long count, params object?[] extraArgs)
    {
        ArgumentNullException.ThrowIfNull(extraArgs);
        var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
        var form = GetPluralForm(count, culture);
        var pattern = Strings.ResourceManager.GetString($"{keyPrefix}_{form}", culture)
            ?? throw new InvalidOperationException($"Missing plural resource {keyPrefix}_{form}.");
        object?[] args = [count, .. extraArgs];
        return string.Format(CultureInfo.CurrentCulture, pattern, args);
    }

    /// <summary>Formats a resource pattern with the formatting culture.</summary>
    public static string Format(string pattern, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, pattern, args);

    /// <summary>The text with its first character in upper case (UI culture), for fragments shown on their own.</summary>
    public static string Capitalize(string text) =>
        string.IsNullOrEmpty(text) || !char.IsLower(text[0])
            ? text ?? string.Empty
            : string.Concat(char.ToUpper(text[0], CultureInfo.CurrentUICulture).ToString(), text.AsSpan(1));
}

internal enum PluralForm
{
    One,
    Few,
    Many,
}
