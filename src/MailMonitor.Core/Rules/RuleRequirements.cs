using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Rules;

/// <summary>What evaluating a rule needs besides the message metadata.</summary>
public static class RuleRequirements
{
    private const int MaxDepth = 64;

    /// <summary>True when the rule has at least one <see cref="RuleField.Body"/> condition (at any nesting depth).</summary>
    public static bool NeedsBody(MailRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return GroupNeedsBody(rule.Conditions, depth: 1);
    }

    /// <summary>
    /// Enabled rules that can apply to <paramref name="account"/>, in evaluation order: the rule's
    /// <see cref="MailRule.AccountScope"/> is empty or contains the account, and, when the account lists
    /// <see cref="AccountSettings.RuleIds"/>, the rule is one of them.
    /// </summary>
    public static IReadOnlyList<MailRule> ApplicableRules(IEnumerable<MailRule> rules, AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(account);
        var assigned = account.RuleIds is { Count: > 0 } ids ? ids.ToHashSet() : null;
        return
        [
            .. rules
                .Where(rule => rule is not null && rule.IsEnabled)
                .Where(rule => rule.AccountScope is null || rule.AccountScope.Count == 0 || rule.AccountScope.Contains(account.Id))
                .Where(rule => assigned is null || assigned.Contains(rule.Id))
                .OrderBy(rule => rule.Order)
                .ThenBy(rule => rule.Id),
        ];
    }

    private static bool GroupNeedsBody(RuleConditionGroup? group, int depth)
    {
        if (group is null || depth > MaxDepth)
        {
            return false;
        }

        return (group.Conditions ?? []).Any(condition => condition is not null && condition.Field == RuleField.Body)
            || (group.Groups ?? []).Any(child => GroupNeedsBody(child, depth + 1));
    }
}
