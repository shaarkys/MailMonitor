using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Rules;
using MailMonitor.Infrastructure.Configuration;

namespace MailMonitor.Infrastructure.Rules;

/// <summary>
/// Rule export/import as JSON. Envelope: <c>{ "format": "rules-export", "version": 1, "exportedUtc": "...", "rules": [...] }</c>;
/// each rule uses exactly the settings.json representation (docs/architecture/configuration.md §3.7), so enum values are
/// names and integers are rejected. Imports are untrusted: size, depth and count limits; missing properties take model
/// defaults; every rule is validated; server-changing rules are forced into simulation without destructive
/// authorization; conflicting or empty IDs are replaced; unknown account scope entries are removed (and a rule whose
/// whole scope is unknown is disabled, so it never silently applies to every account).
/// </summary>
public sealed class JsonRuleTransferService : IRuleTransferService
{
    /// <summary>Format marker written to and required in the envelope.</summary>
    public const string FormatMarker = "rules-export";

    /// <summary>Envelope version written by this build; newer versions are refused.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Largest accepted import file.</summary>
    public const int MaxImportBytes = 4 * 1024 * 1024;

    /// <summary>Largest number of rules per import or export.</summary>
    public const int MaxRules = 2000;

    private const int MaxJsonDepth = 64;
    private const int MaxNameLength = 200;
    private const string FallbackName = "Imported rule";

    private readonly TimeProvider _time;

    public JsonRuleTransferService(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
    }

    public async Task ExportAsync(IReadOnlyList<MailRule> rules, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(destination);
        if (rules.Count > MaxRules)
        {
            throw new ArgumentException($"At most {MaxRules} rules can be exported at once.", nameof(rules));
        }

        var writer = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        await using (writer.ConfigureAwait(false))
        {
            writer.WriteStartObject();
            writer.WriteString("format", FormatMarker);
            writer.WriteNumber("version", CurrentVersion);
            writer.WriteString("exportedUtc", _time.GetUtcNow().UtcDateTime);
            writer.WritePropertyName("rules");
            writer.WriteStartArray();
            foreach (var rule in rules)
            {
                ArgumentNullException.ThrowIfNull(rule, nameof(rules));
                cancellationToken.ThrowIfCancellationRequested();
                JsonSerializer.Serialize(writer, rule, ConfigurationJsonContext.Default.MailRule);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<RuleImportResult> ImportAsync(
        Stream source,
        IReadOnlyCollection<Guid> existingRuleIds,
        IReadOnlyList<AccountSettings> accounts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(existingRuleIds);
        ArgumentNullException.ThrowIfNull(accounts);

        var notices = new List<RuleTransferNotice>();
        var bytes = await ReadBoundedAsync(source, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return Rejected(RuleTransferNoticeCodes.TooLarge);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = MaxJsonDepth, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException)
        {
            return Rejected(RuleTransferNoticeCodes.InvalidFormat);
        }

        if (root is not JsonObject envelope
            || envelope["format"] is not JsonValue format || !format.TryGetValue<string>(out var marker) || marker != FormatMarker
            || envelope["rules"] is not JsonArray ruleArray)
        {
            return Rejected(RuleTransferNoticeCodes.InvalidFormat);
        }

        if (envelope["version"] is not JsonValue versionValue || !versionValue.TryGetValue<int>(out var version) || version < 1)
        {
            return Rejected(RuleTransferNoticeCodes.InvalidFormat);
        }

        if (version > CurrentVersion)
        {
            return Rejected(RuleTransferNoticeCodes.UnsupportedVersion);
        }

        if (ruleArray.Count > MaxRules)
        {
            return Rejected(RuleTransferNoticeCodes.TooLarge);
        }

        var knownAccounts = accounts.Select(a => a.Id).ToHashSet();
        var usedIds = existingRuleIds.ToHashSet();
        var rules = new List<MailRule>();
        foreach (var node in ruleArray)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = ReadRule(node, notices);
            if (rule is null)
            {
                continue;
            }

            rules.Add(MakeSafe(rule, knownAccounts, usedIds, notices));
        }

        return new RuleImportResult(rules, notices);
    }

    private static MailRule? ReadRule(JsonNode? node, List<RuleTransferNotice> notices)
    {
        var displayName = (node as JsonObject)?["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var rawName)
            ? CleanName(rawName)
            : null;
        if (node is not JsonObject ruleObject)
        {
            notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Warning, RuleTransferNoticeCodes.RuleUnreadable));
            return null;
        }

        try
        {
            // Fill omitted properties with the model defaults exactly like settings.json (an omitted "isEnabled" must not
            // disable the rule). Applied on a detached copy wrapped as a configuration document.
            var copy = (JsonObject)ruleObject.DeepClone();

            // A missing ID or name is replaced below instead of rejecting the rule.
            copy.TryAdd("id", Guid.Empty.ToString("D"));
            copy.TryAdd("name", string.Empty);
            var wrapper = new JsonObject { ["rules"] = new JsonArray(copy) };
            ConfigurationDefaults.Apply(wrapper);
            var filled = ((JsonArray)wrapper["rules"]!)[0]!;
            return filled.Deserialize(ConfigurationJsonContext.Default.MailRule);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Warning, RuleTransferNoticeCodes.RuleUnreadable, displayName));
            return null;
        }
    }

    private static MailRule MakeSafe(MailRule rule, HashSet<AccountId> knownAccounts, HashSet<Guid> usedIds, List<RuleTransferNotice> notices)
    {
        var name = CleanName(rule.Name) ?? FallbackName;
        rule = rule with
        {
            Name = name,
            AccountScope = rule.AccountScope ?? [],
            Actions = [.. (rule.Actions ?? []).Where(a => a is not null)],
            Conditions = rule.Conditions ?? new RuleConditionGroup(),
        };

        if (rule.Id == Guid.Empty || !usedIds.Add(rule.Id))
        {
            rule = rule with { Id = NewUniqueId(usedIds) };
            notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Info, RuleTransferNoticeCodes.RuleIdReplaced, name));
        }

        if (rule.AccountScope.Count > 0)
        {
            List<AccountId> kept = [.. rule.AccountScope.Where(knownAccounts.Contains).Distinct()];
            if (kept.Count == 0)
            {
                // An empty scope means "all accounts": never widen an imported rule that way. The unknown scope is kept,
                // so the rule applies to no account until the user chooses accounts.
                rule = rule with { IsEnabled = false };
                notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Warning, RuleTransferNoticeCodes.RuleDisabledNoAccount, name));
            }
            else if (kept.Count != rule.AccountScope.Count)
            {
                rule = rule with { AccountScope = kept };
                notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Warning, RuleTransferNoticeCodes.AccountScopeRemoved, name));
            }
        }

        if (rule.Actions.Any(a => a.ChangesServerState) && (rule.Mode != RuleExecutionMode.Simulation || rule.DestructiveActionsAuthorized))
        {
            rule = RuleSafety.AsImportedSafe(rule);
            notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Info, RuleTransferNoticeCodes.RuleSetToSimulation, name));
        }

        var errors = RuleValidator.ValidateDetailed(rule).Where(p => p.IsError).ToList();
        if (errors.Count > 0)
        {
            rule = rule with { IsEnabled = false };
            foreach (var error in errors.Take(5))
            {
                notices.Add(new RuleTransferNotice(RuleTransferNoticeSeverity.Warning, RuleTransferNoticeCodes.RuleInvalid, name, error.Message));
            }
        }

        return rule;
    }

    private static Guid NewUniqueId(HashSet<Guid> used)
    {
        Guid id;
        do
        {
            id = Guid.NewGuid();
        }
        while (!used.Add(id));

        return id;
    }

    private static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, MaxNameLength));
        foreach (var c in value)
        {
            if (builder.Length >= MaxNameLength)
            {
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var text = builder.ToString().Trim();
        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            text = text[..^1];
        }

        return text.Length == 0 ? null : text;
    }

    private static RuleImportResult Rejected(string code) =>
        new([], [new RuleTransferNotice(RuleTransferNoticeSeverity.Error, code)]);

    /// <summary>Reads at most <see cref="MaxImportBytes"/>; returns null when the source is larger.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream source, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > MaxImportBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }
}
