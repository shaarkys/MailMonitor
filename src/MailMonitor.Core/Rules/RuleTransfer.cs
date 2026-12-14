using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;

namespace MailMonitor.Core.Rules;

/// <summary>Severity of a <see cref="RuleTransferNotice"/>.</summary>
public enum RuleTransferNoticeSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>Stable codes of <see cref="RuleTransferNotice.Code"/> (the UI localizes them).</summary>
public static class RuleTransferNoticeCodes
{
    /// <summary>The file is not a rule export of this application (wrong format marker or not JSON).</summary>
    public const string InvalidFormat = nameof(InvalidFormat);

    /// <summary>The file was written by a newer, unsupported export version.</summary>
    public const string UnsupportedVersion = nameof(UnsupportedVersion);

    /// <summary>The file or the rule list exceeds the size limits.</summary>
    public const string TooLarge = nameof(TooLarge);

    /// <summary>A rule could not be read (invalid enum value, missing required property); it was skipped.</summary>
    public const string RuleUnreadable = nameof(RuleUnreadable);

    /// <summary>A rule failed validation (<see cref="RuleValidator"/>); it was imported disabled. Argument: problem text.</summary>
    public const string RuleInvalid = nameof(RuleInvalid);

    /// <summary>A rule was imported in simulation mode without destructive authorization.</summary>
    public const string RuleSetToSimulation = nameof(RuleSetToSimulation);

    /// <summary>A rule's ID already existed and was replaced by a new ID.</summary>
    public const string RuleIdReplaced = nameof(RuleIdReplaced);

    /// <summary>Account scope entries that do not exist here were removed.</summary>
    public const string AccountScopeRemoved = nameof(AccountScopeRemoved);

    /// <summary>No scoped account exists here; the rule was disabled instead of silently applying to every account.</summary>
    public const string RuleDisabledNoAccount = nameof(RuleDisabledNoAccount);
}

/// <summary>A remark about a rule import. Never contains message content; <see cref="RuleName"/> is the imported rule name.</summary>
public sealed record RuleTransferNotice(RuleTransferNoticeSeverity Severity, string Code, string? RuleName = null, string? Argument = null);

/// <summary>Result of a rule import: rules ready to be merged into the configuration, and notices.</summary>
public sealed record RuleImportResult(IReadOnlyList<MailRule> Rules, IReadOnlyList<RuleTransferNotice> Notices)
{
    /// <summary>True when the file itself was rejected (no rules could be read at all).</summary>
    public bool Rejected => Rules.Count == 0 && Notices.Any(n => n.Severity == RuleTransferNoticeSeverity.Error && n.RuleName is null);
}

/// <summary>
/// JSON export and import of rule lists in a versioned envelope. Imports are untrusted input: size limited, validated,
/// and made safe (simulation mode, no destructive authorization, fresh IDs on conflicts, unknown accounts removed).
/// Nothing is saved; the caller merges <see cref="RuleImportResult.Rules"/> into the configuration.
/// </summary>
public interface IRuleTransferService
{
    Task ExportAsync(IReadOnlyList<MailRule> rules, Stream destination, CancellationToken cancellationToken);

    /// <param name="source">The export file content.</param>
    /// <param name="existingRuleIds">IDs already present in the configuration; conflicting imported IDs are replaced.</param>
    /// <param name="accounts">Accounts of this installation; scope entries for other accounts are removed.</param>
    Task<RuleImportResult> ImportAsync(
        Stream source,
        IReadOnlyCollection<Guid> existingRuleIds,
        IReadOnlyList<AccountSettings> accounts,
        CancellationToken cancellationToken);
}

/// <summary>Result of converting PopMan rule text.</summary>
/// <param name="Rules">Converted rules (simulation mode, never destructively authorized) with per-rule notices.</param>
/// <param name="Unsupported">Rules or elements that could not be converted, with the reason.</param>
/// <param name="Notices">Notices about the text as a whole (size limit, syntax PopMan would reject).</param>
public sealed record PopManRuleConversion(
    IReadOnlyList<ImportedRuleDraft> Rules,
    IReadOnlyList<ImportUnsupportedItem> Unsupported,
    IReadOnlyList<ImportNotice> Notices);

/// <summary>Converts rule text written in another application's syntax into <see cref="MailRule"/>s without saving anything.</summary>
public interface IRuleTextConverter
{
    /// <summary>
    /// Converts PopMan <c>Rules.txt</c> syntax (pasted or loaded by the caller). Uses the same parser, mapping and safety
    /// defaults as the PopMan import: simulation mode, no destructive authorization, unsupported constructs reported.
    /// <c>Account="..."</c> attributes are matched against the display names of <paramref name="accounts"/>.
    /// </summary>
    PopManRuleConversion ConvertPopManRules(string text, IReadOnlyList<AccountSettings> accounts);
}
