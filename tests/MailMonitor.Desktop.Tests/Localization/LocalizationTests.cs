using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using MailMonitor.Application.Notifications;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.Tests.Localization;

public sealed partial class LocalizationTests
{
    private static readonly string[] PluralSuffixes = ["_One", "_Few", "_Many"];

    [Fact]
    public void Every_english_key_exists_in_czech_and_vice_versa_without_empty_values()
    {
        var english = Load(CultureInfo.InvariantCulture);
        var czech = Load(CultureInfo.GetCultureInfo("cs"));

        Assert.NotEmpty(english);
        Assert.Empty(english.Keys.Except(czech.Keys));
        Assert.Empty(czech.Keys.Except(english.Keys));
        Assert.All(english, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"English value of {pair.Key} is empty"));
        Assert.All(czech, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Czech value of {pair.Key} is empty"));
    }

    [Fact]
    public void Placeholders_match_between_languages()
    {
        var english = Load(CultureInfo.InvariantCulture);
        var czech = Load(CultureInfo.GetCultureInfo("cs"));

        foreach (var (key, value) in english)
        {
            Assert.True(
                Placeholders(value).SetEquals(Placeholders(czech[key])),
                $"Placeholders of {key} differ between English and Czech");
        }
    }

    [Fact]
    public void Plural_resources_have_all_forms()
    {
        var english = Load(CultureInfo.InvariantCulture);
        var prefixes = english.Keys
            .Where(k => PluralSuffixes.Any(s => k.EndsWith(s, StringComparison.Ordinal)))
            .Select(k => k[..k.LastIndexOf('_')])
            .Distinct();

        foreach (var prefix in prefixes)
        {
            Assert.All(PluralSuffixes, suffix => Assert.True(english.ContainsKey(prefix + suffix), $"{prefix}{suffix} is missing"));
        }
    }

    [Fact]
    public void Czech_values_use_diacritics()
    {
        var czech = Load(CultureInfo.GetCultureInfo("cs"));

        Assert.Equal("Všechny účty", czech[nameof(Strings.Nav_AllAccounts)]);
        Assert.Contains(czech.Values, v => v.Contains('ř', StringComparison.Ordinal));
    }

    [Fact]
    public void User_facing_texts_do_not_mention_internal_roadmap_phases()
    {
        foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("cs") })
        {
            Assert.All(Load(culture), entry => Assert.DoesNotMatch(@"(?i)\b(phase|fáze|fázi)\s+\d", entry.Value));
        }
    }

    [Fact]
    public void Czech_uses_one_term_for_the_monitoring_section()
    {
        var czech = Load(CultureInfo.GetCultureInfo("cs"));

        Assert.Equal(czech[nameof(Strings.Accounts_Section_Monitoring)], czech[nameof(Strings.Wizard_Section_Monitoring)]);
    }

    [Fact]
    public void Every_key_used_in_axaml_exists()
    {
        var english = Load(CultureInfo.InvariantCulture);
        var sourceDirectory = typeof(LocalizationTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "DesktopSourceDirectory").Value!;
        var files = Directory.GetFiles(sourceDirectory, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);
        var used = files.SelectMany(f => LocKeyPattern().Matches(File.ReadAllText(f)).Select(m => m.Groups["key"].Value)).ToHashSet();
        Assert.NotEmpty(used);
        Assert.All(used, key => Assert.True(english.ContainsKey(key), $"{key} is used in AXAML but missing"));
    }

    [Fact]
    public void Every_link_risk_has_a_description()
    {
        var english = Load(CultureInfo.InvariantCulture);
        foreach (var risk in Enum.GetValues<MailMonitor.Security.Links.LinkRisk>().Where(r => r != 0))
        {
            Assert.True(english.ContainsKey("Risk_" + risk), $"Risk_{risk} is missing");
        }
    }

    [Fact]
    public void Every_application_error_code_has_a_localized_message()
    {
        var english = Load(CultureInfo.InvariantCulture);

        foreach (var error in Enum.GetValues<MailMonitor.Application.Abstractions.AccountValidationError>())
        {
            Assert.True(english.ContainsKey(DisplayFormat.ValidationErrorKey(error)), $"{DisplayFormat.ValidationErrorKey(error)} is missing");
        }

        foreach (var step in Enum.GetValues<MailMonitor.Application.Accounts.AccountCleanupStep>())
        {
            Assert.True(english.ContainsKey(DisplayFormat.CleanupStepKey(step)), $"{DisplayFormat.CleanupStepKey(step)} is missing");
        }

        foreach (var category in Enum.GetValues<MailMonitor.Core.Providers.ProviderErrorCategory>())
        {
            Assert.True(english.ContainsKey("Error_Category_" + category), $"Error_Category_{category} is missing");
        }
    }

    [Fact]
    public void Account_errors_are_localized_and_hide_the_untranslated_detail()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("cs");

            var summary = DisplayFormat.AccountError("AuthenticationFailed: The mock server rejected the credentials (simulated).");
            var unknown = DisplayFormat.AccountError("garbage without a category");
            var detailed = DisplayFormat.AccountErrorWithDetail("Network: Connection reset.");

            Assert.Equal(Strings.Error_Category_AuthenticationFailed, summary);
            Assert.DoesNotContain("AuthenticationFailed", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("mock server", summary, StringComparison.Ordinal);
            Assert.Equal(Strings.Error_Category_Unknown, unknown);
            Assert.Equal(UiCulture.Format(Strings.Error_WithDetail, Strings.Error_Category_Network, "Connection reset."), detailed);
            Assert.Equal(string.Empty, DisplayFormat.AccountError(null));
            Assert.Equal(DisplayFormat.ValidationError(MailMonitor.Application.Abstractions.AccountValidationError.ColorInvalid), Strings.AccountValidation_ColorInvalid);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    private static Dictionary<string, string> Load(CultureInfo culture)
    {
        var set = Strings.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No resources for {culture.Name}.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in set)
        {
            result[(string)entry.Key] = (string)entry.Value!;
        }

        return result;
    }

    private static HashSet<string> Placeholders(string value) =>
        [.. PlaceholderPattern().Matches(value).Select(m => m.Value)];

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"\{loc:Str (?<key>[A-Za-z0-9_]+)\}")]
    private static partial Regex LocKeyPattern();
}

public sealed class CultureDependentTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    [InlineData(0, 2)]
    [InlineData(22, 2)]
    public void Czech_plural_forms(long count, int expected) =>
        Assert.Equal((PluralForm)expected, UiCulture.GetPluralForm(count, CultureInfo.GetCultureInfo("cs")));

    [Theory]
    [InlineData(3, 2)]
    [InlineData(1, 0)]
    public void English_plural_forms(long count, int expected) =>
        Assert.Equal((PluralForm)expected, UiCulture.GetPluralForm(count, CultureInfo.GetCultureInfo("en")));

    [Theory]
    [InlineData(null, "cs-CZ", "cs")]
    [InlineData(null, "de-DE", "en")]
    [InlineData("", "cs-CZ", "cs")]
    [InlineData("en", "cs-CZ", "en")]
    [InlineData("cs", "en-US", "cs")]
    [InlineData("xx", "cs-CZ", "en")]
    public void Language_resolution(string? configured, string system, string expected) =>
        Assert.Equal(expected, UiCulture.Resolve(configured, CultureInfo.GetCultureInfo(system)).Name);

    [Fact]
    public void Czech_notification_uses_plural_forms_and_hides_details()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("cs");
            var formatter = new LocalizedNotificationTextFormatter();

            var hidden = formatter.Format(new NewMailNotification(AccountId.New(), "Práce", Messages(3), HideDetails: true));
            var shown = formatter.Format(new NewMailNotification(AccountId.New(), "Práce", Messages(5), HideDetails: false));

            Assert.Equal("3 nové zprávy – Práce", hidden.Title);
            Assert.DoesNotContain("Subject", hidden.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("Sender", hidden.Body, StringComparison.Ordinal);
            Assert.Equal("5 nových zpráv – Práce", shown.Title);
            Assert.Contains("Sender 0: Subject 0", shown.Body, StringComparison.Ordinal);
            Assert.EndsWith("…a ještě 2 další", shown.Body, StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public void English_notification_strips_control_characters()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            var formatter = new LocalizedNotificationTextFormatter();
            var message = new MessageSummary
            {
                Key = new MessageKey(AccountId.New(), "1"),
                Subject = "Invoice‮ fdp.exe\r\nBcc: x",
                From = null,
            };

            var text = formatter.Format(new NewMailNotification(AccountId.New(), "Work", [message], HideDetails: false));

            Assert.Equal("New message – Work", text.Title);
            Assert.DoesNotContain('‮', text.Body);
            Assert.DoesNotContain('\n', text.Body);
            Assert.StartsWith(Strings.Common_UnknownSender, text.Body, StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public void Size_formatting_marks_estimates_and_hides_unknown()
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = Strings.Culture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Strings.Culture = CultureInfo.GetCultureInfo("en");

            Assert.Equal(string.Empty, DisplayFormat.Size(null, approximate: false));
            Assert.Equal("512\u00A0B", DisplayFormat.Size(512, approximate: false));
            Assert.Equal("~1.5\u00A0KB", DisplayFormat.Size(1536, approximate: true));
            Assert.Equal("2\u00A0MB", DisplayFormat.Size(2 * 1024 * 1024, approximate: false));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            Strings.Culture = previousUi;
        }
    }

    private static List<MessageSummary> Messages(int count) =>
    [
        .. Enumerable.Range(0, count).Select(i => new MessageSummary
        {
            Key = new MessageKey(AccountId.New(), i.ToString(CultureInfo.InvariantCulture)),
            Subject = $"Subject {i}",
            From = new MailAddress($"Sender {i}", $"s{i}@example.test"),
        }),
    ];
}
