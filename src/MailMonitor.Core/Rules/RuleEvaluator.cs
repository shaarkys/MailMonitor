using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Rules;

/// <summary>
/// Local rule engine. Pure and deterministic for a given input; thread-safe (the only shared state is an
/// immutable-entry regex cache).
/// </summary>
/// <remarks>
/// <para><b>Ordering.</b> Only enabled rules are evaluated, in ascending <see cref="MailRule.Order"/> and then
/// <see cref="MailRule.Id"/>. Rules whose <see cref="MailRule.AccountScope"/> is non-empty and does not contain the
/// message account are skipped.</para>
/// <para><b>Three-valued logic.</b> Every condition evaluates to true, false or unknown. Unknown arises when the
/// data is not available (no size, no read state, header missing, body not retrieved, sender missing, no folder
/// information, no receive time) or the condition cannot be evaluated (invalid or too long pattern, regex timeout,
/// non-numeric value, unsupported operator, excessive nesting). Negation keeps unknown unknown. An All group is false
/// if any child is false, otherwise unknown if any child is unknown, otherwise true; an Any group is true if any child
/// is true, otherwise unknown if any child is unknown, otherwise false. An empty All group is true and an empty Any
/// group is false, but a rule without any leaf condition in its whole tree never matches, so an empty rule can
/// never act on every message. A rule matches only when its root group is definitely true.</para>
/// <para><b>Multi-valued fields.</b> Recipient, Header, Account and Folder match when any value matches. A message
/// without recipients has no values (the condition is false); missing headers and empty folder lists are unknown.</para>
/// <para><b>Simulation.</b> Matching simulation rules are reported in <see cref="RuleEvaluationResult.Matches"/> but
/// have no effect on the effective outcome: they contribute no effective actions, their Protect action does not
/// protect, and their StopProcessing does not stop later rules (a warning records that it would have).</para>
/// <para><b>Destructive actions.</b> A destructive action is kept only when the rule has
/// <see cref="MailRule.DestructiveActionsAuthorized"/> and the message is not protected. A Protect action of an
/// active matching rule protects against the destructive actions of that same rule and of every later rule;
/// destructive actions already selected from earlier rules stay effective (the order defines precedence, so put
/// protecting rules first). At most one destructive action becomes effective per message, because a message can
/// only be moved once; later destructive actions are dropped with a warning.</para>
/// </remarks>
public sealed class RuleEvaluator : IRuleEvaluator
{
    // Patterns come from user configuration, so the set is normally small; the bound only protects memory
    // against pathological inputs (e.g. generated rule sets). Beyond it, regexes are built per evaluation.
    private const int MaxCachedPatterns = 512;

    private readonly RuleEvaluatorOptions _options;
    private readonly ConcurrentDictionary<(string Source, RegexOptions Options), CompiledPattern> _patternCache = new();

    public RuleEvaluator()
        : this(new RuleEvaluatorOptions())
    {
    }

    public RuleEvaluator(RuleEvaluatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    public RuleEvaluationResult Evaluate(IReadOnlyList<MailRule> rules, RuleEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Message);

        var orderedRules = rules
            .Where(rule => rule is not null && rule.IsEnabled)
            .OrderBy(rule => rule.Order)
            .ThenBy(rule => rule.Id)
            .ToList();

        var warnings = new List<RuleEvaluationWarning>();
        var matches = new List<RuleMatch>();
        var effectiveActions = new List<RuleAction>();
        var isProtected = false;
        var destructiveActionSelected = false;

        foreach (var rule in orderedRules)
        {
            if (!IsInAccountScope(rule, context.Message.Key))
            {
                continue;
            }

            var scope = new RuleScope(rule, warnings);
            if (!HasLeafCondition(rule.Conditions, depth: 1) ||
                EvaluateGroup(rule.Conditions, context, scope, depth: 1) != TriState.True)
            {
                continue;
            }

            var isActive = rule.Mode == RuleExecutionMode.Active;
            var ruleProtects = rule.Actions.Any(action => action is not null && action.Kind == RuleActionKind.Protect);
            var actions = SelectActions(
                rule,
                scope,
                isProtected: isProtected || ruleProtects,
                destructiveAlreadySelected: isActive && destructiveActionSelected,
                out var selectedDestructive);

            matches.Add(new RuleMatch(rule, actions, IsSimulation: !isActive));

            if (isActive)
            {
                effectiveActions.AddRange(actions);
                isProtected |= ruleProtects;
                destructiveActionSelected |= selectedDestructive;
            }

            if (rule.StopProcessing)
            {
                if (isActive)
                {
                    break;
                }

                scope.Warn(RuleWarningKind.SimulatedStopProcessing, "Simulation rule would stop processing of later rules.");
            }
        }

        return new RuleEvaluationResult(matches, effectiveActions, isProtected, warnings);
    }

    private static bool IsInAccountScope(MailRule rule, MessageKey key) =>
        rule.AccountScope is null || rule.AccountScope.Count == 0 || rule.AccountScope.Contains(key.AccountId);

    private bool HasLeafCondition(RuleConditionGroup? group, int depth)
    {
        if (group is null)
        {
            return false;
        }

        // Too-deep groups are not inspected (bounded recursion); they count as conditions so that evaluation
        // reports DepthExceeded. They evaluate to unknown, so this can never make a rule match.
        if (depth > _options.MaxConditionDepth)
        {
            return true;
        }

        return (group.Conditions?.Any(condition => condition is not null) ?? false) ||
               (group.Groups?.Any(child => HasLeafCondition(child, depth + 1)) ?? false);
    }

    private static List<RuleAction> SelectActions(
        MailRule rule,
        RuleScope scope,
        bool isProtected,
        bool destructiveAlreadySelected,
        out bool selectedDestructive)
    {
        selectedDestructive = false;
        var selected = new List<RuleAction>();
        foreach (var action in rule.Actions)
        {
            if (action is null)
            {
                continue;
            }

            if (!Enum.IsDefined(action.Kind))
            {
                scope.Warn(RuleWarningKind.InvalidAction, $"Action kind {(int)action.Kind} is not supported and was ignored.");
                continue;
            }

            if (action.Kind == RuleActionKind.MoveToFolder && string.IsNullOrWhiteSpace(action.Argument))
            {
                scope.Warn(RuleWarningKind.InvalidAction, "MoveToFolder has no target folder and was ignored.");
                continue;
            }

            if (action.Kind == RuleActionKind.MarkForDeletion && isProtected)
            {
                // Not destructive, but a message the user protected is never put up for deletion either.
                scope.Warn(RuleWarningKind.DestructiveActionProtected, "MarkForDeletion was not applied: the message is protected.");
                continue;
            }

            if (action.IsDestructive)
            {
                if (!rule.DestructiveActionsAuthorized)
                {
                    scope.Warn(RuleWarningKind.DestructiveActionNotAuthorized, $"{action.Kind} was not applied: destructive actions are not authorized for this rule.");
                    continue;
                }

                if (isProtected)
                {
                    scope.Warn(RuleWarningKind.DestructiveActionProtected, $"{action.Kind} was not applied: the message is protected.");
                    continue;
                }

                if (destructiveAlreadySelected || selectedDestructive)
                {
                    scope.Warn(RuleWarningKind.ConflictingDestructiveAction, $"{action.Kind} was not applied: another destructive action was already selected.");
                    continue;
                }

                selectedDestructive = true;
            }

            selected.Add(action);
        }

        return selected;
    }

    private TriState EvaluateGroup(RuleConditionGroup? group, RuleEvaluationContext context, RuleScope scope, int depth)
    {
        if (group is null)
        {
            return TriState.Unknown;
        }

        if (depth > _options.MaxConditionDepth)
        {
            scope.Warn(RuleWarningKind.DepthExceeded, string.Create(CultureInfo.InvariantCulture, $"Condition groups nested deeper than {_options.MaxConditionDepth} levels are not evaluated."));
            return TriState.Unknown;
        }

        var isAll = group.Mode != RuleGroupMode.Any;
        var result = isAll ? TriState.True : TriState.False;

        var children = (group.Conditions ?? [])
            .Where(condition => condition is not null)
            .Select(condition => (Func<TriState>)(() => EvaluateCondition(condition, context, scope)))
            .Concat((group.Groups ?? [])
                .Where(child => child is not null)
                .Select(child => (Func<TriState>)(() => EvaluateGroup(child, context, scope, depth + 1))));

        foreach (var evaluateChild in children)
        {
            var child = evaluateChild();
            if (isAll)
            {
                // Short-circuit: false decides an All group regardless of the remaining children.
                if (child == TriState.False)
                {
                    result = TriState.False;
                    break;
                }

                if (child == TriState.Unknown)
                {
                    result = TriState.Unknown;
                }
            }
            else
            {
                if (child == TriState.True)
                {
                    result = TriState.True;
                    break;
                }

                if (child == TriState.Unknown)
                {
                    result = TriState.Unknown;
                }
            }
        }

        return group.Negate ? Not(result) : result;
    }

    private TriState EvaluateCondition(RuleCondition condition, RuleEvaluationContext context, RuleScope scope)
    {
        var kind = RuleConditionSemantics.GetFieldKind(condition.Field);
        if (!RuleConditionSemantics.IsOperatorSupported(kind, condition.Operator))
        {
            scope.Warn(RuleWarningKind.OperatorNotSupported, $"Operator {condition.Operator} is not supported for field {condition.Field}.");
            return TriState.Unknown;
        }

        var result = kind switch
        {
            RuleFieldKind.Text => EvaluateText(condition, context, scope),
            RuleFieldKind.Number => EvaluateNumber(condition, context, scope),
            _ => EvaluateBoolean(condition, context.Message),
        };

        return condition.Negate ? Not(result) : result;
    }

    private TriState EvaluateText(RuleCondition condition, RuleEvaluationContext context, RuleScope scope)
    {
        var values = GetTextValues(condition, context, scope);
        if (values is null)
        {
            return TriState.Unknown;
        }

        if (RuleConditionSemantics.IsPatternOperator(condition.Operator))
        {
            return EvaluatePattern(condition, values, scope);
        }

        var expected = RuleConditionSemantics.Normalize(condition.Value ?? string.Empty);
        var comparison = condition.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var rawValue in values)
        {
            var value = RuleConditionSemantics.Normalize(rawValue);
            var isMatch = condition.Operator switch
            {
                RuleOperator.Equals => string.Equals(value, expected, comparison),
                RuleOperator.Contains => value.Contains(expected, comparison),
                RuleOperator.StartsWith => value.StartsWith(expected, comparison),
                _ => value.EndsWith(expected, comparison),
            };

            if (isMatch)
            {
                return TriState.True;
            }
        }

        return TriState.False;
    }

    private TriState EvaluatePattern(RuleCondition condition, IReadOnlyList<string> values, RuleScope scope)
    {
        var pattern = condition.Value ?? string.Empty;
        if (pattern.Length > _options.MaxPatternLength)
        {
            scope.Warn(RuleWarningKind.PatternTooLong, string.Create(CultureInfo.InvariantCulture, $"{condition.Operator} pattern for field {condition.Field} is longer than {_options.MaxPatternLength} characters."));
            return TriState.Unknown;
        }

        var compiled = GetCompiledPattern(condition);
        if (compiled.Regex is null)
        {
            scope.Warn(RuleWarningKind.InvalidPattern, $"{condition.Operator} pattern for field {condition.Field}: {compiled.Error}.");
            return TriState.Unknown;
        }

        var result = TriState.False;
        foreach (var rawValue in values)
        {
            try
            {
                if (compiled.Regex.IsMatch(RuleConditionSemantics.Normalize(rawValue)))
                {
                    return TriState.True;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // The input is untrusted message content; it is deliberately not included in the warning.
                scope.Warn(RuleWarningKind.RegexTimeout, string.Create(CultureInfo.InvariantCulture, $"{condition.Operator} pattern for field {condition.Field} exceeded the {_options.RegexTimeout.TotalMilliseconds} ms match timeout."));
                result = TriState.Unknown;
            }
        }

        return result;
    }

    private CompiledPattern GetCompiledPattern(RuleCondition condition)
    {
        var source = RuleConditionSemantics.GetRegexSource(condition);
        var options = RuleConditionSemantics.GetRegexOptions(condition, condition.Operator == RuleOperator.Wildcard);
        var key = (source, options);
        if (_patternCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var compiled = CompilePattern(source, options);
        if (_patternCache.Count < MaxCachedPatterns)
        {
            _patternCache.TryAdd(key, compiled);
        }

        return compiled;
    }

    private CompiledPattern CompilePattern(string source, RegexOptions options)
    {
        try
        {
            return new CompiledPattern(new Regex(source, options, _options.RegexTimeout), Error: null);
        }
        catch (ArgumentException exception)
        {
            return new CompiledPattern(Regex: null, RuleConditionSemantics.DescribeParseError(exception));
        }
    }

    /// <summary>Returns the field values to compare, or null when the value is unknown.</summary>
    private static List<string>? GetTextValues(RuleCondition condition, RuleEvaluationContext context, RuleScope scope)
    {
        var message = context.Message;
        switch (condition.Field)
        {
            case RuleField.SenderAddress:
                return message.From is null ? null : [message.From.Address ?? string.Empty];
            case RuleField.SenderDisplayName:
                return message.From is null ? null : [message.From.DisplayName ?? string.Empty];
            case RuleField.SenderDomain:
                return message.From?.Address is null ? null : [message.From.Domain];
            case RuleField.Subject:
                return [message.Subject ?? string.Empty];
            case RuleField.Recipient:
                return (message.To ?? []).Where(address => address?.Address is not null).Select(address => address.Address).ToList();
            case RuleField.Body:
                return context.PlainTextBody is null ? null : [context.PlainTextBody];
            case RuleField.Account:
                var accountValues = new List<string> { message.Key.AccountId.ToString() };
                if (!string.IsNullOrEmpty(context.AccountDisplayName))
                {
                    accountValues.Add(context.AccountDisplayName);
                }

                return accountValues;
            case RuleField.Folder:
                var folders = (message.FolderIds ?? []).Where(id => id is not null).ToList();
                return folders.Count == 0 ? null : folders;
            case RuleField.Header:
                return GetHeaderValues(condition, message, scope);
            default:
                return null;
        }
    }

    private static List<string>? GetHeaderValues(RuleCondition condition, MessageSummary message, RuleScope scope)
    {
        if (string.IsNullOrWhiteSpace(condition.HeaderName))
        {
            scope.Warn(RuleWarningKind.MissingHeaderName, "Header condition has no header name.");
            return null;
        }

        var headerName = condition.HeaderName.Trim();
        var headers = message.Headers;
        if (headers is null)
        {
            return null;
        }

        // Header names are case-insensitive (RFC 5322); providers may supply a case-sensitive dictionary.
        if (!headers.TryGetValue(headerName, out var values))
        {
            values = headers
                .Where(header => string.Equals(header.Key, headerName, StringComparison.OrdinalIgnoreCase))
                .Select(header => header.Value)
                .FirstOrDefault();
        }

        var present = (values ?? []).Where(value => value is not null).ToList();
        return present.Count == 0 ? null : present;
    }

    private static TriState EvaluateNumber(RuleCondition condition, RuleEvaluationContext context, RuleScope scope)
    {
        if (!RuleConditionSemantics.TryParseNumber(condition.Value, out var expected))
        {
            scope.Warn(RuleWarningKind.InvalidNumber, $"Value for numeric field {condition.Field} is not an integer.");
            return TriState.Unknown;
        }

        long? actual = condition.Field switch
        {
            RuleField.SizeBytes => context.Message.SizeBytes,
            RuleField.AgeMinutes => GetAgeMinutes(context),
            _ => null,
        };

        if (actual is not { } value)
        {
            return TriState.Unknown;
        }

        var isMatch = condition.Operator switch
        {
            RuleOperator.Equals => value == expected,
            RuleOperator.GreaterThan => value > expected,
            RuleOperator.LessThan => value < expected,
            RuleOperator.GreaterOrEqual => value >= expected,
            _ => value <= expected,
        };

        return isMatch ? TriState.True : TriState.False;
    }

    /// <summary>Whole minutes since receipt (floored); negative when the server clock is ahead. Unknown when no receive time is set.</summary>
    private static long? GetAgeMinutes(RuleEvaluationContext context)
    {
        if (context.Message.ReceivedUtc == default)
        {
            return null;
        }

        return (long)Math.Floor((context.NowUtc - context.Message.ReceivedUtc).TotalMinutes);
    }

    private static TriState EvaluateBoolean(RuleCondition condition, MessageSummary message)
    {
        bool? actual = condition.Field switch
        {
            RuleField.HasAttachments => message.HasAttachments,
            RuleField.IsRead => message.IsRead,
            _ => null,
        };

        if (actual is not { } value)
        {
            return TriState.Unknown;
        }

        var expected = condition.Operator == RuleOperator.IsTrue;
        return value == expected ? TriState.True : TriState.False;
    }

    private static TriState Not(TriState value) => value switch
    {
        TriState.True => TriState.False,
        TriState.False => TriState.True,
        _ => TriState.Unknown,
    };

    private enum TriState
    {
        Unknown = 0,
        False = 1,
        True = 2,
    }

    private sealed record CompiledPattern(Regex? Regex, string? Error);

    private sealed class RuleScope(MailRule rule, List<RuleEvaluationWarning> warnings)
    {
        public void Warn(RuleWarningKind kind, string message) =>
            warnings.Add(new RuleEvaluationWarning(rule.Id, rule.Name ?? string.Empty, kind, message));
    }
}
