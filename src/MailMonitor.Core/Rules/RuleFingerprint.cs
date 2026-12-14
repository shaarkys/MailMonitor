using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MailMonitor.Core.Rules;

/// <summary>
/// Deterministic content hashes of rules. A hash changes exactly when the behaviour-relevant content changes, so stored
/// results (annotations, the executed-action ledger) can tell whether they were produced by the current rule definition.
/// </summary>
public static class RuleFingerprint
{
    private const int MaxDepth = 64;

    /// <summary>
    /// Hash of everything that decides what a single rule does to a message: execution mode, destructive authorization,
    /// account scope, conditions and actions. The name, order, enabled state and <see cref="MailRule.StopProcessing"/>
    /// are excluded: renaming or re-ordering a rule must not make it execute its actions again on the same message.
    /// Lower-case hexadecimal SHA-256.
    /// </summary>
    public static string ComputeRule(MailRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var builder = new StringBuilder(256);
        AppendRuleContent(builder, rule);
        return Hash(builder);
    }

    /// <summary>
    /// Hash of a whole rule set including order, enabled state, names and <see cref="MailRule.StopProcessing"/>, i.e.
    /// everything that can change the local result (highlight, categories, matched rule names) of any message.
    /// Disabled rules contribute only their identity and enabled flag. Lower-case hexadecimal SHA-256.
    /// </summary>
    public static string ComputeRuleSet(IEnumerable<MailRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var builder = new StringBuilder(1024);
        foreach (var rule in rules.Where(r => r is not null).OrderBy(r => r.Order).ThenBy(r => r.Id))
        {
            Append(builder, "rule");
            Append(builder, rule.Id.ToString("N"));
            Append(builder, rule.IsEnabled);
            if (!rule.IsEnabled)
            {
                continue;
            }

            Append(builder, rule.Name);
            Append(builder, rule.Order);
            Append(builder, rule.StopProcessing);
            AppendRuleContent(builder, rule);
        }

        return Hash(builder);
    }

    /// <summary>
    /// Hash of everything that decides the local rule result (annotation) of a cached message: the rule set
    /// (<see cref="ComputeRuleSet"/>) plus, per account, the inputs the evaluation reads from the account settings (its
    /// display name, matched by <see cref="RuleField.Account"/>, and its <see cref="Accounts.AccountSettings.RuleIds"/>
    /// assignment). Renaming an account or changing its rule assignment therefore makes stored annotations outdated.
    /// Lower-case hexadecimal SHA-256.
    /// </summary>
    public static string ComputeEvaluationInputs(IEnumerable<MailRule> rules, IEnumerable<Accounts.AccountSettings> accounts)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(accounts);
        var builder = new StringBuilder(1024);
        Append(builder, ComputeRuleSet(rules));
        foreach (var account in accounts.Where(a => a is not null).OrderBy(a => a.Id.ToString(), StringComparer.Ordinal))
        {
            Append(builder, "account");
            Append(builder, account.Id.ToString());
            Append(builder, account.DisplayName);
            var ruleIds = (account.RuleIds ?? []).Select(id => id.ToString("N")).Order(StringComparer.Ordinal).ToList();
            Append(builder, ruleIds.Count);
            foreach (var id in ruleIds)
            {
                Append(builder, id);
            }
        }

        return Hash(builder);
    }

    private static void AppendRuleContent(StringBuilder builder, MailRule rule)
    {
        Append(builder, (int)rule.Mode);
        Append(builder, rule.DestructiveActionsAuthorized);
        var scope = (rule.AccountScope ?? []).Select(a => a.ToString()).Order(StringComparer.Ordinal).ToList();
        Append(builder, scope.Count);
        foreach (var account in scope)
        {
            Append(builder, account);
        }

        AppendGroup(builder, rule.Conditions, depth: 1);
        var actions = (rule.Actions ?? []).Where(a => a is not null).ToList();
        Append(builder, actions.Count);
        foreach (var action in actions)
        {
            Append(builder, (int)action.Kind);
            Append(builder, action.Argument);
        }
    }

    private static void AppendGroup(StringBuilder builder, RuleConditionGroup? group, int depth)
    {
        if (group is null || depth > MaxDepth)
        {
            Append(builder, "-");
            return;
        }

        Append(builder, "g");
        Append(builder, (int)group.Mode);
        Append(builder, group.Negate);
        var conditions = (group.Conditions ?? []).Where(c => c is not null).ToList();
        Append(builder, conditions.Count);
        foreach (var condition in conditions)
        {
            Append(builder, (int)condition.Field);
            Append(builder, (int)condition.Operator);
            Append(builder, condition.Value);
            Append(builder, condition.HeaderName);
            Append(builder, condition.CaseSensitive);
            Append(builder, condition.Negate);
        }

        var groups = (group.Groups ?? []).Where(g => g is not null).ToList();
        Append(builder, groups.Count);
        foreach (var child in groups)
        {
            AppendGroup(builder, child, depth + 1);
        }
    }

    // Length-prefixed tokens make the encoding unambiguous ("ab"+"c" differs from "a"+"bc"); null differs from "".
    private static void Append(StringBuilder builder, string? value)
    {
        if (value is null)
        {
            builder.Append("n;");
            return;
        }

        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
    }

    private static void Append(StringBuilder builder, int value) =>
        Append(builder, value.ToString(CultureInfo.InvariantCulture));

    private static void Append(StringBuilder builder, bool value) => Append(builder, value ? "1" : "0");

    private static string Hash(StringBuilder builder) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
}
