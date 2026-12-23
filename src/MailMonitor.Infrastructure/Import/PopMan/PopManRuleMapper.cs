using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>
/// Maps parsed PopMan rules and sender lists to <see cref="MailRule"/> drafts (popman.md §6.3–§6.4, ADR 0012 items
/// 5–6). Every rule is created in simulation mode without destructive authorization. Approximations are reported;
/// conditions without an equivalent make the whole rule unsupported (never silently reinterpreted).
/// </summary>
internal static class PopManRuleMapper
{
    /// <summary>
    /// PopMan's word boundaries (popman.md §6.2): string ends or one of these characters. Used as a regex character
    /// class; every character is escaped.
    /// </summary>
    private const string WordBoundaryClass = @"[\s.?!,:;@<>'$&|´`""()\[\]{}+\-*\\/~%=]";

    private const int MaxReferenceDepth = 8;
    private const int MaxCategoryLength = 100;

    private static readonly TimeSpan RegexCheckTimeout = TimeSpan.FromMilliseconds(100);

    public static void MapRules(
        PopManRulesDocument document,
        IReadOnlyDictionary<string, AccountId> accountsByName,
        List<ImportedRuleDraft> drafts,
        List<ImportUnsupportedItem> unsupported,
        List<ImportNotice> fileNotices)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(accountsByName);

        var definitions = new Dictionary<string, PopManDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in document.Definitions)
        {
            definitions.TryAdd(definition.Name, definition);
        }

        var popManWouldReject = document.Errors.Count > 0;
        foreach (var error in document.Errors)
        {
            unsupported.Add(new ImportUnsupportedItem
            {
                Category = "rule",
                Name = string.Empty,
                Reason = ImportNotice.Error(
                    error.Reason == "too-large" ? ImportNoticeCodes.RuleTooLarge : ImportNoticeCodes.RuleSyntaxError,
                    error.Reason == "too-large" ? null : error.Reason,
                    error.Line),
            });
        }

        if (document.TruncatedAtLimit)
        {
            fileNotices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "rules"));
        }

        var index = 0;
        foreach (var rule in document.Rules)
        {
            index++;
            var context = new RuleContext(definitions, rule.Line);
            var name = ImportAccountBuilder.CleanText(rule.Name) ?? "Rule #" + index.ToString(CultureInfo.InvariantCulture);
            try
            {
                var draft = MapRule(rule, name, index, context, accountsByName);
                if (draft is null)
                {
                    unsupported.Add(new ImportUnsupportedItem
                    {
                        Category = "rule",
                        Name = name,
                        Reason = context.Notices.LastOrDefault(n => n.Severity == ImportNoticeSeverity.Error)
                            ?? ImportNotice.Error(ImportNoticeCodes.RuleNoSupportedActions, line: rule.Line),
                    });
                    continue;
                }

                drafts.Add(draft);
            }
            catch (UnresolvedReferenceException exception)
            {
                popManWouldReject = true;
                unsupported.Add(new ImportUnsupportedItem
                {
                    Category = "rule",
                    Name = name,
                    Reason = ImportNotice.Error(ImportNoticeCodes.RuleUndefinedReference, exception.Name, rule.Line),
                });
            }
            catch (UnsupportedConditionException exception)
            {
                unsupported.Add(new ImportUnsupportedItem { Category = "rule", Name = name, Reason = exception.Notice });
            }
        }

        if (popManWouldReject)
        {
            fileNotices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleFileWouldBeRejectedByPopMan));
        }
    }

    /// <summary>
    /// The black list becomes one rule in simulation mode: "Mark for deletion" when PopMan only marked black-listed mail,
    /// otherwise "Move to Trash" (PopMan deleted it).
    /// </summary>
    public static ImportedRuleDraft? MapBlackList(IReadOnlyList<PopManListEntry> entries, bool popManMarkedOnly)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var notices = new List<ImportNotice>
        {
            popManMarkedOnly
                ? ImportNotice.Info(ImportNoticeCodes.RuleSimulationMode)
                : ImportNotice.Warning(ImportNoticeCodes.RuleBlackListWasDelete),
        };

        return new ImportedRuleDraft
        {
            ItemId = "blacklist",
            Rule = new MailRule
            {
                Id = Guid.NewGuid(),
                Name = "PopMan black list",
                Mode = RuleExecutionMode.Simulation,
                DestructiveActionsAuthorized = false,
                Conditions = SenderListConditions(entries),
                Actions = [new RuleAction { Kind = popManMarkedOnly ? RuleActionKind.MarkForDeletion : RuleActionKind.MoveToTrash }],
            },
            OriginalText = Truncate(string.Join('\n', entries.Select(e => e.Text))),
            ContentHash = Hash("popman-blacklist", string.Join('\n', entries.Select(e => e.Text))),
            Status = ImportItemStatus.NeedsReview,
            Notices = notices,
        };
    }

    /// <summary>The white list becomes a Protect rule (exempt from destructive actions of later rules).</summary>
    public static ImportedRuleDraft? MapWhiteList(IReadOnlyList<PopManListEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        return new ImportedRuleDraft
        {
            ItemId = "whitelist",
            Rule = new MailRule
            {
                Id = Guid.NewGuid(),
                Name = "PopMan white list",
                Mode = RuleExecutionMode.Simulation,
                DestructiveActionsAuthorized = false,
                Conditions = SenderListConditions(entries),
                Actions = [new RuleAction { Kind = RuleActionKind.Protect }],
            },
            OriginalText = Truncate(string.Join('\n', entries.Select(e => e.Text))),
            ContentHash = Hash("popman-whitelist", string.Join('\n', entries.Select(e => e.Text))),
            Status = ImportItemStatus.NeedsReview,
            Notices = [ImportNotice.Warning(ImportNoticeCodes.RuleWhiteListPartial), ImportNotice.Info(ImportNoticeCodes.RuleSimulationMode)],
        };
    }

    internal static string Hash(string kind, string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + content));
        return Convert.ToHexStringLower(bytes);
    }

    private static RuleConditionGroup SenderListConditions(IReadOnlyList<PopManListEntry> entries)
    {
        var conditions = new List<RuleCondition>();
        foreach (var entry in entries)
        {
            if (entry.IsAddress)
            {
                conditions.Add(new RuleCondition { Field = RuleField.SenderAddress, Operator = RuleOperator.Equals, Value = entry.Text });
            }
            else
            {
                // A domain entry matches the domain and its sub-domains (popman.md §6.4).
                conditions.Add(new RuleCondition { Field = RuleField.SenderDomain, Operator = RuleOperator.Equals, Value = entry.Text });
                conditions.Add(new RuleCondition { Field = RuleField.SenderDomain, Operator = RuleOperator.EndsWith, Value = "." + entry.Text });
            }
        }

        return new RuleConditionGroup { Mode = RuleGroupMode.Any, Conditions = conditions };
    }

    private static ImportedRuleDraft? MapRule(
        PopManRule rule,
        string name,
        int index,
        RuleContext context,
        IReadOnlyDictionary<string, AccountId> accountsByName)
    {
        // Conditions: CNF, AND over OR-groups (popman.md §6.2).
        var andChildren = new List<Node>();
        foreach (var orGroup in rule.Cnf)
        {
            var orChildren = orGroup.Select(c => MapCondition(c, context)).ToList();
            andChildren.Add(orChildren.Count == 1 ? orChildren[0] : Node.Combine(RuleGroupMode.Any, orChildren));
        }

        var root = andChildren.Count == 1 ? andChildren[0] : Node.Combine(RuleGroupMode.All, andChildren);
        var conditions = root.AsGroup();

        var enabled = true;
        var actions = new List<RuleAction>();
        foreach (var call in rule.Actions)
        {
            enabled &= MapAction(call, context, actions);
        }

        // "MarkForDelete, Delete": the message is deleted anyway, so the mark adds nothing.
        if (actions.Any(a => a.Kind == RuleActionKind.MoveToTrash))
        {
            actions.RemoveAll(a => a.Kind == RuleActionKind.MarkForDeletion);
        }

        if (actions.Count == 0)
        {
            context.Notices.Add(ImportNotice.Error(ImportNoticeCodes.RuleNoSupportedActions, line: rule.Line));
            return null;
        }

        var scope = new List<AccountId>();
        if (rule.Accounts is not null)
        {
            foreach (var accountName in context.ResolveStrings(rule.Accounts, depth: 0).Select(s => s.Text))
            {
                if (accountsByName.TryGetValue(accountName.Trim(), out var accountId))
                {
                    scope.Add(accountId);
                }
                else
                {
                    context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleAccountUnmatched, ImportAccountBuilder.CleanText(accountName), rule.Line));
                    enabled = false;
                }
            }
        }

        if (actions.Any(a => a.IsDestructive))
        {
            context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleSimulationMode));
        }

        if (!enabled)
        {
            context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleDisabledUnsupported, line: rule.Line));
        }

        var mailRule = RuleSafety.AsImportedSafe(new MailRule
        {
            Id = Guid.NewGuid(),
            Name = name,
            IsEnabled = enabled,
            Order = index,
            AccountScope = scope,
            Conditions = conditions,
            Actions = actions,
        });

        var needsReview = !enabled || context.Notices.Any(n => n.Severity >= ImportNoticeSeverity.Warning);
        return new ImportedRuleDraft
        {
            ItemId = "rule@" + rule.Line.ToString(CultureInfo.InvariantCulture),
            Rule = mailRule,
            OriginalText = rule.Text,
            Line = rule.Line,
            ContentHash = Hash("popman-rule", NormalizeWhitespace(rule.Text)),
            Status = needsReview ? ImportItemStatus.NeedsReview : ImportItemStatus.Ready,
            Notices = context.Notices.Distinct().ToList(),
        };
    }

    /// <summary>Maps one action; returns false when the rule must be imported disabled.</summary>
    private static bool MapAction(PopManActionCall call, RuleContext context, List<RuleAction> actions)
    {
        var name = call.Name.ToUpperInvariant();
        switch (name)
        {
            case "MARKFORDELETE":
                // PopMan only marked the message; the user deleted marked mail later. Local mark, no server change.
                AddOnce(actions, RuleActionKind.MarkForDeletion);
                return true;
            case "DELETE":
                AddOnce(actions, RuleActionKind.MoveToTrash);
                context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleDeleteWasImmediate, line: call.Line));
                return true;
            case "NOTNEW":
                AddOnce(actions, RuleActionKind.SuppressNotification);
                return true;
            case "READ":
                AddOnce(actions, RuleActionKind.MarkRead);
                context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleMarkReadChangesServer, line: call.Line));
                return true;
            case "PROTECT":
                AddOnce(actions, RuleActionKind.Protect);
                return true;
            case "PLAYSOUND":
            case "PLAYSINGLESOUND":
                // The sound file path is not imported (no path dereferencing); the default sound is used.
                AddOnce(actions, RuleActionKind.PlaySound);
                context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleSoundFileNotImported, line: call.Line));
                return true;
            case "COLOR":
                var color = call.Parameters.Count == 1 ? ParseColor(call.Parameters[0]) : null;
                if (color is null)
                {
                    context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleColorInvalid, line: call.Line));
                    return false;
                }

                actions.Add(new RuleAction { Kind = RuleActionKind.Highlight, Argument = color });
                return true;
            case "PREPENDSUBJECT":
                var category = call.Parameters.Count == 1 ? ImportAccountBuilder.CleanText(call.Parameters[0], MaxCategoryLength) : null;
                if (category is null)
                {
                    context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleActionUnsupported, call.Name, call.Line));
                    return false;
                }

                actions.Add(new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = category });
                context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RulePrependSubjectAsCategory, line: call.Line));
                return true;
            case "OPEN":
            case "PRINT":
                // Executing programs and automatic printing are never supported (spec 8.5).
                context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleActionUnsupported, call.Name.Length <= 32 ? call.Name : null, call.Line));
                return false;
            default:
                // PopMan would reject the whole rules file for an unknown action.
                throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleSyntaxError, "unknown action", call.Line));
        }
    }

    private static void AddOnce(List<RuleAction> actions, RuleActionKind kind)
    {
        if (!actions.Any(a => a.Kind == kind))
        {
            actions.Add(new RuleAction { Kind = kind });
        }
    }

    /// <summary>Exactly six hex digits after an optional '#' (popman.md §6.2); returns "#RRGGBB" or null.</summary>
    private static string? ParseColor(string value)
    {
        var text = value.Trim();
        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        return text.Length == 6 && text.All(char.IsAsciiHexDigit) ? "#" + text.ToUpperInvariant() : null;
    }

    private static Node MapCondition(PopManCondition condition, RuleContext context)
    {
        var values = condition.Predicate == PopManPredicate.IsEmpty ? [] : context.ResolveStrings(condition.Values, depth: 0);
        if (condition.Predicate != PopManPredicate.IsEmpty && values.Count == 0)
        {
            throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleSyntaxError, "empty list", condition.Line));
        }

        if (condition.Join == PopManAreaJoin.Plus && condition.Quantor == PopManQuantor.All)
        {
            // Real concatenation of areas has no equivalent.
            throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleConcatenationUnsupported, line: condition.Line));
        }

        var areaNodes = condition.Areas.Select(area => MapArea(area, condition, values, context)).ToList();
        Node node;
        if (areaNodes.Count == 1)
        {
            node = areaNodes[0];
        }
        else
        {
            var mode = condition.Join switch
            {
                PopManAreaJoin.And => RuleGroupMode.All,
                PopManAreaJoin.Or => RuleGroupMode.Any,

                // '+': "contains any of" evaluates like OR, "contains none of" like AND, "is empty" needs every area empty.
                _ when condition.Predicate == PopManPredicate.IsEmpty || condition.Quantor == PopManQuantor.None => RuleGroupMode.All,
                _ => RuleGroupMode.Any,
            };
            if (condition.Join == PopManAreaJoin.Plus && condition.Quantor == PopManQuantor.Single && condition.Predicate == PopManPredicate.Contains)
            {
                context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleAreaApproximated, "+", condition.Line));
            }

            node = Node.Combine(mode, areaNodes);
        }

        return condition.Not ? node.Negated() : node;
    }

    private static Node MapArea(PopManArea area, PopManCondition condition, IReadOnlyList<PopManString> values, RuleContext context)
    {
        var name = area.Name;
        List<(RuleField Field, string? Header)> targets;
        if (area.Raw || name.Equals("Header", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Mail", StringComparison.OrdinalIgnoreCase) || name.Equals("HTML", StringComparison.OrdinalIgnoreCase))
        {
            // Raw header, raw source and raw HTML have no equivalent in the rule model.
            throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleAreaUnsupported, area.Raw ? "<" + Short(name) + ">" : Short(name), condition.Line));
        }

        if (name.Equals("Subject", StringComparison.OrdinalIgnoreCase))
        {
            targets = [(RuleField.Subject, null)];
        }
        else if (name.Equals("From", StringComparison.OrdinalIgnoreCase))
        {
            // PopMan matched the full decoded From value; MailMonitor has the address and the display name separately.
            targets = [(RuleField.SenderAddress, null), (RuleField.SenderDisplayName, null)];
            context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleAreaApproximated, "From", condition.Line));
        }
        else if (name.Equals("To", StringComparison.OrdinalIgnoreCase) || name.Equals("Cc", StringComparison.OrdinalIgnoreCase))
        {
            targets = [(RuleField.Recipient, null)];
            context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleAreaApproximated, Short(name), condition.Line));
        }
        else if (name.Equals("Message", StringComparison.OrdinalIgnoreCase))
        {
            targets = [(RuleField.Body, null)];
            context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleRequiresBody, line: condition.Line));
        }
        else
        {
            if (!IsHeaderName(name))
            {
                throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleAreaUnsupported, Short(name), condition.Line));
            }

            targets = [(RuleField.Header, name)];
        }

        var perTarget = targets.Select(t => MapValues(t.Field, t.Header, condition, values, context)).ToList();
        if (perTarget.Count == 1)
        {
            return perTarget[0];
        }

        // From: the value matches either part; a negative quantor must hold for both parts.
        return condition.Quantor == PopManQuantor.None
            ? Node.Combine(RuleGroupMode.All, perTarget)
            : Node.Combine(RuleGroupMode.Any, perTarget);
    }

    private static Node MapValues(RuleField field, string? header, PopManCondition condition, IReadOnlyList<PopManString> values, RuleContext context)
    {
        if (condition.Predicate == PopManPredicate.IsEmpty)
        {
            return Node.Of(new RuleCondition { Field = field, HeaderName = header, Operator = RuleOperator.Equals, Value = string.Empty });
        }

        var nodes = values.Select(v => Node.Of(MapValue(field, header, condition.Predicate, v, context, condition.Line))).ToList();
        return condition.Quantor switch
        {
            PopManQuantor.Single => nodes[0],
            PopManQuantor.Any => nodes.Count == 1 ? nodes[0] : Node.Combine(RuleGroupMode.Any, nodes),
            PopManQuantor.All => nodes.Count == 1 ? nodes[0] : Node.Combine(RuleGroupMode.All, nodes),
            _ => Node.Combine(RuleGroupMode.Any, nodes).Negated(),
        };
    }

    private static RuleCondition MapValue(RuleField field, string? header, PopManPredicate predicate, PopManString value, RuleContext context, int line)
    {
        switch (value.Kind)
        {
            case PopManStringKind.Substring:
                return new RuleCondition
                {
                    Field = field,
                    HeaderName = header,
                    Operator = predicate switch
                    {
                        PopManPredicate.Equals => RuleOperator.Equals,
                        PopManPredicate.BeginsWith => RuleOperator.StartsWith,
                        PopManPredicate.EndsWith => RuleOperator.EndsWith,
                        _ => RuleOperator.Contains,
                    },
                    Value = value.Text,
                };

            case PopManStringKind.Word:
                if (predicate == PopManPredicate.Equals)
                {
                    return new RuleCondition { Field = field, HeaderName = header, Operator = RuleOperator.Equals, Value = value.Text };
                }

                context.Notices.Add(ImportNotice.Info(ImportNoticeCodes.RuleWordMatchApproximated, line: line));
                var word = Regex.Escape(value.Text);
                var before = "(?<=\\A|" + WordBoundaryClass + ")";
                var after = "(?=\\z|" + WordBoundaryClass + ")";
                var pattern = predicate switch
                {
                    PopManPredicate.BeginsWith => "\\A" + word + after,
                    PopManPredicate.EndsWith => before + word + "\\z",
                    _ => before + word + after,
                };
                return new RuleCondition { Field = field, HeaderName = header, Operator = RuleOperator.Regex, Value = pattern };

            case PopManStringKind.Regex:
                var source = predicate switch
                {
                    PopManPredicate.Equals => "\\A(?:" + value.Text + ")\\z",
                    PopManPredicate.BeginsWith => "\\A(?:" + value.Text + ")",
                    PopManPredicate.EndsWith => "(?:" + value.Text + ")\\z",
                    _ => value.Text,
                };
                if (!IsValidRegex(source))
                {
                    throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleRegexInvalid, line: line));
                }

                context.Notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleRegexVerify, line: line));
                return new RuleCondition { Field = field, HeaderName = header, Operator = RuleOperator.Regex, Value = source, CaseSensitive = true };

            default:
                throw new UnresolvedReferenceException(value.Text);
        }
    }

    private static bool IsValidRegex(string pattern)
    {
        if (pattern.Length > new RuleEvaluatorOptions().MaxPatternLength)
        {
            return false;
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, RegexCheckTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>RFC 5322 field name: printable ASCII except ':' and space.</summary>
    private static bool IsHeaderName(string name) =>
        name.Length is > 0 and <= 76 && name.All(c => c is > ' ' and < (char)127 and not ':');

    private static string Short(string text) => text.Length <= 40 ? text : text[..40];

    private static string Truncate(string text) =>
        text.Length <= ImportLimits.MaxOriginalTextChars ? text : text[..ImportLimits.MaxOriginalTextChars];

    private static string NormalizeWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed class RuleContext(IReadOnlyDictionary<string, PopManDefinition> definitions, int line)
    {
        public List<ImportNotice> Notices { get; } = [];

        public int Line { get; } = line;

        /// <summary>Expands named strings and lists (definitions may appear anywhere in the file).</summary>
        public List<PopManString> ResolveStrings(IReadOnlyList<PopManString> values, int depth)
        {
            if (depth > MaxReferenceDepth)
            {
                throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleUndefinedReference, line: Line));
            }

            var result = new List<PopManString>();
            foreach (var value in values)
            {
                if (value.Kind != PopManStringKind.Reference)
                {
                    result.Add(value);
                    continue;
                }

                if (!definitions.TryGetValue(value.Text, out var definition))
                {
                    throw new UnresolvedReferenceException(value.Text);
                }

                result.AddRange(ResolveStrings(definition.Values, depth + 1));
                if (result.Count > ImportLimits.MaxDefinitionValues)
                {
                    throw new UnsupportedConditionException(ImportNotice.Error(ImportNoticeCodes.RuleTooLarge, line: Line));
                }
            }

            return result;
        }
    }

    /// <summary>Either a single condition or a group; groups are flattened where possible to keep the tree shallow.</summary>
    private sealed class Node
    {
        private Node(RuleCondition? condition, RuleConditionGroup? group)
        {
            Condition = condition;
            Group = group;
        }

        public RuleCondition? Condition { get; }

        public RuleConditionGroup? Group { get; }

        public static Node Of(RuleCondition condition) => new(condition, null);

        public static Node Combine(RuleGroupMode mode, IReadOnlyList<Node> children)
        {
            var conditions = new List<RuleCondition>();
            var groups = new List<RuleConditionGroup>();
            foreach (var child in children)
            {
                if (child.Condition is not null)
                {
                    conditions.Add(child.Condition);
                }
                else if (child.Group is { Negate: false } same && same.Mode == mode)
                {
                    conditions.AddRange(same.Conditions);
                    groups.AddRange(same.Groups);
                }
                else
                {
                    groups.Add(child.Group!);
                }
            }

            return new Node(null, new RuleConditionGroup { Mode = mode, Conditions = conditions, Groups = groups });
        }

        public Node Negated() => Condition is not null
            ? new Node(Condition with { Negate = !Condition.Negate }, null)
            : new Node(null, Group! with { Negate = !Group!.Negate });

        public RuleConditionGroup AsGroup() => Group ?? new RuleConditionGroup { Mode = RuleGroupMode.All, Conditions = [Condition!] };
    }

    private sealed class UnresolvedReferenceException(string name) : Exception("Undefined rules reference.")
    {
        public string Name { get; } = name.Length <= 40 ? name : name[..40];
    }

    private sealed class UnsupportedConditionException(ImportNotice notice) : Exception("Unsupported rule element.")
    {
        public ImportNotice Notice { get; } = notice;
    }
}

/// <summary>One validated black/white list entry: an address or a domain (lower case).</summary>
internal sealed record PopManListEntry(string Text, bool IsAddress);
