using System.Globalization;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.Localization;

/// <summary>
/// Localized texts of the rule model: fields, operators, actions, history outcomes and reasons, transfer notices and
/// evaluation warnings. Rule values (patterns, categories, names) are user or import data and are shown sanitized.
/// </summary>
internal static class RuleText
{
    /// <summary>Longest rule value quoted in a summary.</summary>
    private const int MaxQuotedValue = 60;

    public static string Field(RuleField field) => field switch
    {
        RuleField.SenderAddress => Strings.RuleField_SenderAddress,
        RuleField.SenderDisplayName => Strings.RuleField_SenderDisplayName,
        RuleField.SenderDomain => Strings.RuleField_SenderDomain,
        RuleField.Subject => Strings.RuleField_Subject,
        RuleField.Recipient => Strings.RuleField_Recipient,
        RuleField.SizeBytes => Strings.RuleField_SizeBytes,
        RuleField.AgeMinutes => Strings.RuleField_AgeMinutes,
        RuleField.Header => Strings.RuleField_Header,
        RuleField.Body => Strings.RuleField_Body,
        RuleField.HasAttachments => Strings.RuleField_HasAttachments,
        RuleField.Account => Strings.RuleField_Account,
        RuleField.Folder => Strings.RuleField_Folder,
        RuleField.IsRead => Strings.RuleField_IsRead,
        _ => Strings.State_Unknown,
    };

    /// <summary>Operator label; <paramref name="negate"/> selects the "does not ..." form.</summary>
    public static string Operator(RuleOperator op, bool negate) => (op, negate) switch
    {
        (RuleOperator.Contains, false) => Strings.RuleOp_Contains,
        (RuleOperator.Contains, true) => Strings.RuleOp_NotContains,
        (RuleOperator.Equals, false) => Strings.RuleOp_Equals,
        (RuleOperator.Equals, true) => Strings.RuleOp_NotEquals,
        (RuleOperator.StartsWith, false) => Strings.RuleOp_StartsWith,
        (RuleOperator.StartsWith, true) => Strings.RuleOp_NotStartsWith,
        (RuleOperator.EndsWith, false) => Strings.RuleOp_EndsWith,
        (RuleOperator.EndsWith, true) => Strings.RuleOp_NotEndsWith,
        (RuleOperator.Wildcard, false) => Strings.RuleOp_Wildcard,
        (RuleOperator.Wildcard, true) => Strings.RuleOp_NotWildcard,
        (RuleOperator.Regex, false) => Strings.RuleOp_Regex,
        (RuleOperator.Regex, true) => Strings.RuleOp_NotRegex,
        (RuleOperator.GreaterThan, false) => Strings.RuleOp_GreaterThan,
        (RuleOperator.LessThan, false) => Strings.RuleOp_LessThan,
        (RuleOperator.GreaterOrEqual, false) => Strings.RuleOp_GreaterOrEqual,
        (RuleOperator.LessOrEqual, false) => Strings.RuleOp_LessOrEqual,
        (RuleOperator.IsTrue, false) or (RuleOperator.IsFalse, true) => Strings.RuleOp_IsTrue,
        (RuleOperator.IsFalse, false) or (RuleOperator.IsTrue, true) => Strings.RuleOp_IsFalse,
        _ => UiCulture.Format(Strings.RuleOp_NotFormat, Operator(op, negate: false)),
    };

    public static string Action(RuleActionKind kind) => kind switch
    {
        RuleActionKind.Highlight => Strings.RuleAction_Highlight,
        RuleActionKind.AssignCategory => Strings.RuleAction_AssignCategory,
        RuleActionKind.SuppressNotification => Strings.RuleAction_SuppressNotification,
        RuleActionKind.PlaySound => Strings.RuleAction_PlaySound,
        RuleActionKind.Flag => Strings.RuleAction_Flag,
        RuleActionKind.MarkRead => Strings.RuleAction_MarkRead,
        RuleActionKind.MoveToTrash => Strings.RuleAction_MoveToTrash,
        RuleActionKind.MoveToFolder => Strings.RuleAction_MoveToFolder,
        RuleActionKind.ReportSpam => Strings.RuleAction_ReportSpam,
        RuleActionKind.Protect => Strings.RuleAction_Protect,
        RuleActionKind.MarkForDeletion => Strings.RuleAction_MarkForDeletion,
        _ => Strings.State_Unknown,
    };

    /// <summary>Short description of one action including its argument (category, folder), e.g. "Category: Newsletter".</summary>
    public static string ActionWithArgument(RuleAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var argument = DisplayTextSanitizer.CleanSingleLine(action.Argument, MaxQuotedValue);
        return action.Kind switch
        {
            RuleActionKind.AssignCategory when argument.Length > 0 => UiCulture.Format(Strings.RuleAction_CategoryFormat, argument),
            RuleActionKind.MoveToFolder when argument.Length > 0 => UiCulture.Format(Strings.RuleAction_MoveToFolderFormat, argument),
            RuleActionKind.Highlight when argument.Length > 0 => UiCulture.Format(Strings.RuleAction_HighlightFormat, argument),
            _ => Action(action.Kind),
        };
    }

    /// <summary>
    /// Comma-separated actions of a rule ("Highlight #2E7D32, Category: News, Don't notify"). <paramref name="compact"/>
    /// (rule list caption) puts actions that change the server first, so they stay visible when the line is trimmed, and
    /// omits the highlight colour code (the list shows the colour itself).
    /// </summary>
    public static string Actions(IEnumerable<RuleAction?> actions, bool compact = false)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var present = actions.Where(a => a is not null).Select(a => a!).ToList();
        if (compact)
        {
            present = [.. present.OrderBy(a => a.IsDestructive ? 0 : a.ChangesServerState ? 1 : 2)];
        }

        var texts = present.Select(a => compact && a.Kind == RuleActionKind.Highlight ? Action(a.Kind) : ActionWithArgument(a)).ToList();
        return texts.Count == 0 ? Strings.Rules_NoActions : string.Join(", ", texts);
    }

    /// <summary>
    /// One-line description of the conditions ("Subject contains "invoice" and Sender domain ends with ..."). Nested groups
    /// are put in parentheses; the text is shortened to <paramref name="maxLength"/>.
    /// </summary>
    public static string Conditions(RuleConditionGroup? group, int maxLength = 300)
    {
        var text = Group(group, depth: 0);
        if (text.Length == 0)
        {
            return Strings.Rules_NoConditions;
        }

        return text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, Math.Max(1, maxLength - 1)), "…");
    }

    public static string Condition(RuleCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var field = condition.Field == RuleField.Header && !string.IsNullOrWhiteSpace(condition.HeaderName)
            ? UiCulture.Format(Strings.RuleField_HeaderNamed, DisplayTextSanitizer.CleanSingleLine(condition.HeaderName, 60))
            : Field(condition.Field);
        var op = Operator(condition.Operator, condition.Negate);
        if (condition.Operator is RuleOperator.IsTrue or RuleOperator.IsFalse)
        {
            return UiCulture.Format(Strings.RuleSummary_ConditionBoolean, field, op);
        }

        var value = DisplayTextSanitizer.CleanSingleLine(condition.Value, MaxQuotedValue);
        return UiCulture.Format(Strings.RuleSummary_Condition, field, op, value);
    }

    private static string Group(RuleConditionGroup? group, int depth)
    {
        if (group is null || depth > 8)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        parts.AddRange((group.Conditions ?? []).Where(c => c is not null).Select(Condition));
        foreach (var child in (group.Groups ?? []).Where(g => g is not null))
        {
            var text = Group(child, depth + 1);
            if (text.Length > 0)
            {
                parts.Add("(" + text + ")");
            }
        }

        if (parts.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(group.Mode == RuleGroupMode.Any ? Strings.RuleSummary_Or : Strings.RuleSummary_And, parts);
        return group.Negate ? UiCulture.Format(Strings.RuleSummary_NoneOf, joined) : joined;
    }

    public static string HistoryOutcome(RuleHistoryOutcome outcome) => outcome switch
    {
        RuleHistoryOutcome.Simulated => Strings.RuleHistory_Outcome_Simulated,
        RuleHistoryOutcome.Executed => Strings.RuleHistory_Outcome_Executed,
        RuleHistoryOutcome.Skipped => Strings.RuleHistory_Outcome_Skipped,
        RuleHistoryOutcome.Failed => Strings.RuleHistory_Outcome_Failed,
        _ => Strings.State_Unknown,
    };

    /// <summary>Resource key of a history reason code.</summary>
    internal static string HistoryReasonKey(string code) => "RuleHistory_Reason_" + code;

    /// <summary>
    /// Localized history reason: a <see cref="RuleHistoryReasons"/> code or an operation error code. Unknown codes are shown
    /// with a generic text and the sanitized code (it is a short identifier, never message content).
    /// </summary>
    public static string HistoryReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return string.Empty;
        }

        var code = DisplayTextSanitizer.CleanSingleLine(reason, 60);
        return Strings.ResourceManager.GetString(HistoryReasonKey(code), Strings.Culture)
            ?? UiCulture.Format(Strings.RuleHistory_Reason_Other, code);
    }

    /// <summary>Resource key of a rule transfer notice code.</summary>
    internal static string TransferNoticeKey(string code) => "RuleTransfer_Notice_" + code;

    /// <summary>Localized rule import notice, prefixed with the (sanitized) rule name when it refers to one rule.</summary>
    public static string TransferNotice(RuleTransferNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var text = Strings.ResourceManager.GetString(TransferNoticeKey(notice.Code), Strings.Culture) ?? Strings.RuleTransfer_Notice_Other;
        var argument = DisplayTextSanitizer.CleanSingleLine(notice.Argument, 160);
        if (argument.Length > 0)
        {
            text = UiCulture.Format(Strings.Import_Notice_WithArgument, text, argument);
        }

        var name = DisplayTextSanitizer.CleanSingleLine(notice.RuleName, 100);
        return name.Length > 0 ? UiCulture.Format(Strings.RuleTransfer_NoticeForRule, name, text) : text;
    }

    public static string Warning(RuleWarningKind kind) => kind switch
    {
        RuleWarningKind.RegexTimeout => Strings.RuleWarning_RegexTimeout,
        RuleWarningKind.InvalidPattern => Strings.RuleWarning_InvalidPattern,
        RuleWarningKind.PatternTooLong => Strings.RuleWarning_PatternTooLong,
        RuleWarningKind.InvalidNumber => Strings.RuleWarning_InvalidNumber,
        RuleWarningKind.OperatorNotSupported => Strings.RuleWarning_OperatorNotSupported,
        RuleWarningKind.MissingHeaderName => Strings.RuleWarning_MissingHeaderName,
        RuleWarningKind.DepthExceeded => Strings.RuleWarning_DepthExceeded,
        RuleWarningKind.DestructiveActionNotAuthorized => Strings.RuleWarning_DestructiveActionNotAuthorized,
        RuleWarningKind.DestructiveActionProtected => Strings.RuleWarning_DestructiveActionProtected,
        RuleWarningKind.ConflictingDestructiveAction => Strings.RuleWarning_ConflictingDestructiveAction,
        RuleWarningKind.InvalidAction => Strings.RuleWarning_InvalidAction,
        RuleWarningKind.SimulatedStopProcessing => Strings.RuleWarning_SimulatedStopProcessing,
        RuleWarningKind.BodyUnavailable => Strings.RuleWarning_BodyUnavailable,
        RuleWarningKind.DestructiveLimitReached => Strings.RuleWarning_DestructiveLimitReached,
        _ => Strings.State_Unknown,
    };

    /// <summary>"3 × Regular expression timed out; 1 × ..." for the distinct kinds of <paramref name="warnings"/>.</summary>
    public static string WarningSummary(IEnumerable<RuleEvaluationWarning> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        return string.Join("; ", warnings
            .GroupBy(w => w.Kind)
            .OrderBy(g => g.Key)
            .Select(g => string.Create(CultureInfo.CurrentCulture, $"{g.Count()} × {Warning(g.Key)}")));
    }
}
