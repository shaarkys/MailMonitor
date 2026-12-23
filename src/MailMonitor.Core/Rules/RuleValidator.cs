using System.Globalization;
using System.Text.RegularExpressions;

namespace MailMonitor.Core.Rules;

/// <summary>
/// Static checks for a rule before it is saved or activated. Returns human-readable problems (errors and safety
/// warnings); an empty list means the rule is valid. Messages describe only the rule configuration.
/// </summary>
public static class RuleValidator
{
    private static readonly RuleEvaluatorOptions DefaultOptions = new();

    /// <summary>Validates <paramref name="rule"/> using the default <see cref="RuleEvaluatorOptions"/> limits.</summary>
    public static IReadOnlyList<string> Validate(MailRule rule) => Validate(rule, DefaultOptions);

    /// <summary>Validates <paramref name="rule"/> against the limits the evaluator will apply.</summary>
    public static IReadOnlyList<string> Validate(MailRule rule, RuleEvaluatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return [.. ValidateDetailed(rule, options).Select(problem => problem.Message)];
    }

    /// <summary>
    /// Like <see cref="Validate(MailRule, RuleEvaluatorOptions)"/>, with each problem classified: errors make the rule
    /// (or a part of it) ineffective; safety notices (<see cref="RuleValidationProblem.IsError"/> false) describe
    /// safeguards that will hold back destructive actions of an otherwise valid rule.
    /// </summary>
    public static IReadOnlyList<RuleValidationProblem> ValidateDetailed(MailRule rule, RuleEvaluatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        options ??= DefaultOptions;
        options.Validate();

        var problems = new ProblemList();

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            problems.Add("Rule name is empty.");
        }

        if (!Enum.IsDefined(rule.Mode))
        {
            problems.AddNotice(Invariant($"Execution mode {(int)rule.Mode} is not supported; the rule is treated as a simulation."));
        }

        var conditionCount = 0;
        if (rule.Conditions is null)
        {
            problems.Add("Rule has no condition group.");
        }
        else
        {
            ValidateGroup(rule.Conditions, depth: 1, options, problems, ref conditionCount);
        }

        if (conditionCount == 0)
        {
            problems.Add("Rule has no conditions; a rule without conditions never matches.");
        }

        ValidateActions(rule, problems);
        return problems.Items;
    }

    private static void ValidateGroup(
        RuleConditionGroup group,
        int depth,
        RuleEvaluatorOptions options,
        ProblemList problems,
        ref int conditionCount)
    {
        if (depth > options.MaxConditionDepth)
        {
            problems.Add(Invariant($"Condition groups are nested deeper than {options.MaxConditionDepth} levels; the deeper groups are not evaluated."));
            return;
        }

        if (!Enum.IsDefined(group.Mode))
        {
            problems.Add(Invariant($"Group mode {(int)group.Mode} is not supported."));
        }

        foreach (var condition in group.Conditions ?? [])
        {
            if (condition is null)
            {
                continue;
            }

            conditionCount++;
            ValidateCondition(condition, conditionCount, options, problems);
        }

        foreach (var child in group.Groups ?? [])
        {
            if (child is not null)
            {
                ValidateGroup(child, depth + 1, options, problems, ref conditionCount);
            }
        }
    }

    private static void ValidateCondition(RuleCondition condition, int index, RuleEvaluatorOptions options, ProblemList problems)
    {
        var prefix = Invariant($"Condition {index} ({condition.Field} {condition.Operator})");
        var kind = RuleConditionSemantics.GetFieldKind(condition.Field);
        if (kind == RuleFieldKind.Unknown)
        {
            problems.Add($"{prefix}: field is not supported.");
            return;
        }

        if (!RuleConditionSemantics.IsOperatorSupported(kind, condition.Operator))
        {
            problems.Add($"{prefix}: operator is not applicable to this field.");
            return;
        }

        if (condition.Field == RuleField.Header && string.IsNullOrWhiteSpace(condition.HeaderName))
        {
            problems.Add($"{prefix}: header name is missing.");
        }

        if (kind == RuleFieldKind.Number && !RuleConditionSemantics.TryParseNumber(condition.Value, out _))
        {
            problems.Add($"{prefix}: value is not an integer.");
        }

        if (RuleConditionSemantics.IsPatternOperator(condition.Operator))
        {
            ValidatePattern(condition, prefix, options, problems);
        }
    }

    private static void ValidatePattern(RuleCondition condition, string prefix, RuleEvaluatorOptions options, ProblemList problems)
    {
        var pattern = condition.Value ?? string.Empty;
        if (pattern.Length > options.MaxPatternLength)
        {
            problems.Add(Invariant($"{prefix}: pattern is longer than {options.MaxPatternLength} characters."));
            return;
        }

        try
        {
            // Construction only parses the pattern; nothing is matched, so the timeout is not exercised here.
            _ = new Regex(
                RuleConditionSemantics.GetRegexSource(condition),
                RuleConditionSemantics.GetRegexOptions(condition, condition.Operator == RuleOperator.Wildcard),
                options.RegexTimeout);
        }
        catch (ArgumentException exception)
        {
            problems.Add($"{prefix}: {RuleConditionSemantics.DescribeParseError(exception)}.");
        }
    }

    private static void ValidateActions(MailRule rule, ProblemList problems)
    {
        var actions = (rule.Actions ?? []).Where(action => action is not null).ToList();
        if (actions.Count == 0)
        {
            problems.Add("Rule has no actions.");
            return;
        }

        foreach (var action in actions)
        {
            if (!Enum.IsDefined(action.Kind))
            {
                problems.Add(Invariant($"Action kind {(int)action.Kind} is not supported."));
            }
            else if (action.Kind == RuleActionKind.MoveToFolder && string.IsNullOrWhiteSpace(action.Argument))
            {
                problems.Add("MoveToFolder action has no target folder.");
            }
        }

        if (actions.Any(action => action.Kind == RuleActionKind.MarkForDeletion) && actions.Any(action => action.Kind == RuleActionKind.Protect))
        {
            problems.AddNotice("Rule contains both Protect and MarkForDeletion; the message is never marked for deletion.");
        }

        var destructive = actions.Where(action => action.IsDestructive).ToList();
        if (destructive.Count == 0)
        {
            return;
        }

        if (!rule.DestructiveActionsAuthorized)
        {
            problems.AddNotice("Rule contains destructive actions that are not authorized; they will not be executed until authorized.");
        }

        if (destructive.Count > 1)
        {
            problems.AddNotice("Rule contains more than one destructive action; only the first is executed.");
        }

        if (actions.Any(action => action.Kind == RuleActionKind.Protect))
        {
            problems.AddNotice("Rule contains both Protect and destructive actions; the destructive actions are never executed.");
        }
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed class ProblemList
    {
        public List<RuleValidationProblem> Items { get; } = [];

        public void Add(string message) => Items.Add(new RuleValidationProblem(message, IsError: true));

        public void AddNotice(string message) => Items.Add(new RuleValidationProblem(message, IsError: false));
    }
}

/// <summary>A rule validation finding; <see cref="Message"/> describes only the rule configuration.</summary>
/// <param name="Message">Invariant English description.</param>
/// <param name="IsError">True when the rule or part of it cannot work as written; false for safety notices.</param>
public sealed record RuleValidationProblem(string Message, bool IsError);
