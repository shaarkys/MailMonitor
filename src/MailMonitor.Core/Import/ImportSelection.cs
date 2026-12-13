using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Import;

/// <summary>What the user confirmed in the import preview.</summary>
public sealed record ImportSelection
{
    /// <summary><see cref="ImportedAccountDraft.ItemId"/> values to import.</summary>
    public IReadOnlySet<string> AccountItemIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Per account item: use <see cref="ImportedAccountDraft.Alternative"/> instead of
    /// <see cref="ImportedAccountDraft.Settings"/>.
    /// </summary>
    public IReadOnlySet<string> UseAlternativeFor { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><see cref="ImportedRuleDraft.ItemId"/> values to import.</summary>
    public IReadOnlySet<string> RuleItemIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Apply <see cref="ImportPlan.GeneralSettings"/>.</summary>
    public bool ApplyGeneralSettings { get; init; }

    /// <summary>Handling of selected duplicates by item ID; items not listed are skipped (<see cref="ImportDuplicateAction.Skip"/>).</summary>
    public IReadOnlyDictionary<string, ImportDuplicateAction> DuplicateActions { get; init; } =
        new Dictionary<string, ImportDuplicateAction>(StringComparer.Ordinal);

    /// <summary>Selects every item that is selected by default, plus the general settings when present.</summary>
    public static ImportSelection Defaults(ImportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new ImportSelection
        {
            AccountItemIds = plan.Accounts.Where(a => a.IsSelectedByDefault).Select(a => a.ItemId).ToHashSet(StringComparer.Ordinal),
            RuleItemIds = plan.Rules.Where(r => r.IsSelectedByDefault).Select(r => r.ItemId).ToHashSet(StringComparer.Ordinal),
            ApplyGeneralSettings = plan.GeneralSettings is { HasChanges: true },
        };
    }
}

/// <summary>Per-item outcome of an apply.</summary>
public sealed record ImportItemResult(string ItemId, ImportItemOutcome Outcome, IReadOnlyList<ImportNotice> Notices)
{
    /// <summary>The account the item now corresponds to (new account, or the existing duplicate when skipped).</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>The rule created for the item.</summary>
    public Guid? RuleId { get; init; }
}

/// <summary>Result of <see cref="IImportService.ApplyAsync"/>. Contains no secrets.</summary>
public sealed record ImportResult
{
    public required Guid PlanId { get; init; }

    public IReadOnlyList<ImportItemResult> Accounts { get; init; } = [];

    public IReadOnlyList<ImportItemResult> Rules { get; init; } = [];

    public bool GeneralSettingsApplied { get; init; }

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    public int ImportedAccountCount => Accounts.Count(a => a.Outcome == ImportItemOutcome.Imported);

    public int ImportedRuleCount => Rules.Count(r => r.Outcome == ImportItemOutcome.Imported);
}
