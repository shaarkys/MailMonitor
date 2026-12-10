namespace MailMonitor.Core.Rules;

/// <summary>Safety helpers for rules that change server state.</summary>
public static class RuleSafety
{
    /// <summary>True when the rule contains at least one destructive action (trash, move, report spam).</summary>
    public static bool HasDestructiveActions(MailRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return rule.Actions.Any(action => action is not null && action.IsDestructive);
    }

    /// <summary>
    /// Returns a copy suitable for importing: simulation mode and no destructive authorization, so an imported
    /// rule can never change server state until the user reviews and activates it (spec section 8.5).
    /// </summary>
    public static MailRule AsImportedSafe(MailRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return rule with
        {
            Mode = RuleExecutionMode.Simulation,
            DestructiveActionsAuthorized = false,
        };
    }
}
