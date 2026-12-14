using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>
/// Public entry point to the PopMan rule parser and mapper used by the PopMan import (popman.md §6): converts pasted or
/// loaded <c>Rules.txt</c> text into rule drafts with the same safety defaults as the import (simulation mode, no
/// destructive authorization, unsupported constructs reported, nothing executed). Nothing is saved.
/// </summary>
public sealed class PopManRuleTextConverter : IRuleTextConverter
{
    /// <summary>Longest accepted text in characters (same bound as the rules file of the import).</summary>
    public const int MaxTextLength = (int)ImportLimits.MaxRulesBytes;

    public PopManRuleConversion ConvertPopManRules(string text, IReadOnlyList<AccountSettings> accounts)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(accounts);

        if (text.Length > MaxTextLength)
        {
            return new PopManRuleConversion([], [], [ImportNotice.Error(ImportNoticeCodes.SourceFileTooLarge, "rules")]);
        }

        // Account="..." attributes refer to PopMan account names; here they are matched against display names.
        var accountsByName = new Dictionary<string, AccountId>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            if (account is not null && !string.IsNullOrWhiteSpace(account.DisplayName))
            {
                accountsByName.TryAdd(account.DisplayName.Trim(), account.Id);
            }
        }

        var document = PopManRulesParser.Parse(text);
        var rules = new List<ImportedRuleDraft>();
        var unsupported = new List<ImportUnsupportedItem>();
        var notices = new List<ImportNotice>();
        PopManRuleMapper.MapRules(document, accountsByName, rules, unsupported, notices);

        // The mapper already creates every rule through RuleSafety.AsImportedSafe; this re-applies it defensively so the
        // public contract does not depend on the mapper's internals.
        var safe = rules.Select(draft => draft with { Rule = RuleSafety.AsImportedSafe(draft.Rule) }).ToList();
        return new PopManRuleConversion(safe, unsupported, notices);
    }
}
