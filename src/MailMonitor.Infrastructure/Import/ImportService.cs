using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Import;

/// <summary>
/// Orchestrates discovery, preview and apply over the registered <see cref="IImportSource"/>s. Duplicate detection
/// combines the account identity (protocol, host, login) against the configuration with the import ledger (accounts
/// and rules imported earlier that still exist). Apply re-reads the source, refuses changed sources, and writes
/// everything in one <see cref="IImportTarget.CommitAsync"/>.
/// </summary>
internal sealed partial class ImportService : IImportService
{
    private const string AccountKind = "account";
    private const string RuleKind = "rule";

    private readonly IReadOnlyList<IImportSource> _sources;
    private readonly IImportTarget _target;
    private readonly IImportLedger _ledger;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public ImportService(IEnumerable<IImportSource> sources, IImportTarget target, IImportLedger ledger, TimeProvider time, ILogger<ImportService> logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _sources = [.. sources];
        _target = target;
        _ledger = ledger;
        _time = time;
        _logger = logger;
    }

    public async Task<ImportDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        var candidates = new List<ImportSourceLocation>();
        var notices = new List<ImportNotice>();
        foreach (var source in _sources)
        {
            var result = await source.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            candidates.AddRange(result.Candidates);
            notices.AddRange(result.Notices);
        }

        LogDiscovered(_logger, candidates.Count);
        return new ImportDiscoveryResult(candidates, notices);
    }

    public async Task<ImportPlan> ReadAsync(ImportSourceLocation location, ImportReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        options ??= new ImportReadOptions();
        var read = await SourceFor(location).ReadAsync(location, options, cancellationToken).ConfigureAwait(false);
        var state = await _target.LoadAsync(cancellationToken).ConfigureAwait(false);
        var ledger = await _ledger.LoadAsync(cancellationToken).ConfigureAwait(false);
        var index = new DuplicateIndex(location.Source, state, ledger);

        var accounts = new List<ImportedAccountDraft>();
        var planKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var draft in read.Accounts)
        {
            accounts.Add(index.Classify(draft, planKeys));
        }

        var rules = read.Rules.Select(index.Classify).ToList();
        var plan = new ImportPlan
        {
            PlanId = Guid.NewGuid(),
            Location = location,
            CreatedUtc = _time.GetUtcNow(),
            Options = options,
            EncodingName = read.EncodingName,
            Fingerprints = read.Fingerprints,
            Accounts = accounts,
            Rules = rules,
            GeneralSettings = read.GeneralSettings,
            Unsupported = read.Unsupported,
            Notices = [.. location.Notices, .. read.Notices],
        };

        var duplicateCount = accounts.Count(a => a.Status == ImportItemStatus.Duplicate);
        LogPlanCreated(_logger, location.Source, accounts.Count, duplicateCount, rules.Count, read.Unsupported.Count);
        return plan;
    }

    public async Task<ImportResult> ApplyAsync(ImportPlan plan, ImportSelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(selection);

        // Integrity: the source must be unchanged since the preview (popman.md §9).
        var reread = await SourceFor(plan.Location).ReadAsync(plan.Location, plan.Options, cancellationToken).ConfigureAwait(false);
        if (!SameFingerprints(plan.Fingerprints, reread.Fingerprints))
        {
            LogSourceChanged(_logger, plan.Location.Source);
            throw new ImportSourceChangedException();
        }

        var state = await _target.LoadAsync(cancellationToken).ConfigureAwait(false);
        var ledger = await _ledger.LoadAsync(cancellationToken).ConfigureAwait(false);
        var index = new DuplicateIndex(plan.Location.Source, state, ledger);
        var existingAccountIds = state.Accounts.Select(a => a.Id).ToHashSet();
        var existingRuleIds = state.Rules.Select(r => r.Id).ToHashSet();

        // Accounts: draft ID -> final account ID (new account, or the existing duplicate when skipped).
        var idMap = new Dictionary<AccountId, AccountId>();
        var accountResults = new List<ImportItemResult>();
        var accountsToAdd = new List<AccountSettings>();
        var ledgerEntries = new List<ImportLedgerEntry>();
        var importedKeys = new Dictionary<string, AccountId>(StringComparer.Ordinal);
        var now = _time.GetUtcNow();

        foreach (var draft in plan.Accounts)
        {
            var settings = selection.UseAlternativeFor.Contains(draft.ItemId) && draft.Alternative is not null ? draft.Alternative : draft.Settings;
            // Within-plan duplicates count only against items actually imported in this apply.
            var current = index.Classify(draft with { Settings = settings }, new Dictionary<string, string>(StringComparer.Ordinal));
            var identityKey = ImportAccountIdentity.GetKey(settings);
            if (current.Status != ImportItemStatus.Duplicate && identityKey is not null && importedKeys.TryGetValue(identityKey, out var sameInPlan))
            {
                current = current with
                {
                    Status = ImportItemStatus.Duplicate,
                    DuplicateOf = sameInPlan,
                    Notices = [.. current.Notices, ImportNotice.Warning(ImportNoticeCodes.AccountDuplicateInSource)],
                };
            }

            var duplicateOf = current.DuplicateOf;
            if (!selection.AccountItemIds.Contains(draft.ItemId))
            {
                if (duplicateOf is { } existing)
                {
                    idMap[draft.Settings.Id] = existing;
                }

                accountResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.NotSelected, []) { AccountId = duplicateOf });
                continue;
            }

            var action = selection.DuplicateActions.TryGetValue(draft.ItemId, out var chosen) ? chosen : ImportDuplicateAction.Skip;
            if (current.Status == ImportItemStatus.Duplicate && action == ImportDuplicateAction.Skip)
            {
                if (duplicateOf is { } existing)
                {
                    idMap[draft.Settings.Id] = existing;
                }

                accountResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.SkippedDuplicate, [.. current.Notices.Where(IsDuplicateNotice)])
                {
                    AccountId = duplicateOf,
                });
                continue;
            }

            // Imports never carry credentials, whatever the plan contains.
            settings = settings with
            {
                Authentication = settings.Authentication with
                {
                    PasswordReference = null,
                    OAuth = settings.Authentication.OAuth is { } oauth ? oauth with { ProviderAccountId = null } : null,
                },
            };
            if (existingAccountIds.Contains(settings.Id) || accountsToAdd.Any(a => a.Id == settings.Id))
            {
                settings = settings with { Id = AccountId.New() };
            }

            var problems = _target.ValidateAccount(settings);
            if (problems.Count > 0)
            {
                accountResults.Add(new ImportItemResult(
                    draft.ItemId,
                    ImportItemOutcome.Invalid,
                    [.. problems.Take(5).Select(p => ImportNotice.Error(ImportNoticeCodes.AccountValidationFailed, p))]));
                continue;
            }

            accountsToAdd.Add(settings);
            idMap[draft.Settings.Id] = settings.Id;
            accountResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.Imported, []) { AccountId = settings.Id });
            if (identityKey is not null)
            {
                importedKeys.TryAdd(identityKey, settings.Id);
            }

            if (ImportAccountIdentity.GetKey(settings) is { } key)
            {
                ledgerEntries.Add(new ImportLedgerEntry(plan.Location.Source.ToString(), AccountKind, HashIdentity(key), settings.Id.ToString(), now));
            }
        }

        var ruleResults = new List<ImportItemResult>();
        var rulesToAdd = new List<MailRule>();
        foreach (var draft in plan.Rules)
        {
            if (!selection.RuleItemIds.Contains(draft.ItemId))
            {
                ruleResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.NotSelected, []));
                continue;
            }

            var current = index.Classify(draft);
            var action = selection.DuplicateActions.TryGetValue(draft.ItemId, out var chosen) ? chosen : ImportDuplicateAction.Skip;
            if (current.Status == ImportItemStatus.Duplicate && action == ImportDuplicateAction.Skip)
            {
                ruleResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.SkippedDuplicate, [ImportNotice.Info(ImportNoticeCodes.RuleDuplicate)])
                {
                    RuleId = current.DuplicateOf,
                });
                continue;
            }

            var notices = new List<ImportNotice>();
            var scope = new List<AccountId>();
            var unresolved = false;
            foreach (var id in draft.Rule.AccountScope)
            {
                if (idMap.TryGetValue(id, out var mapped))
                {
                    scope.Add(mapped);
                }
                else if (existingAccountIds.Contains(id))
                {
                    scope.Add(id);
                }
                else
                {
                    unresolved = true;
                }
            }

            var rule = RuleSafety.AsImportedSafe(draft.Rule with { AccountScope = scope.Distinct().ToList() });
            if (unresolved)
            {
                // The rule was limited to accounts that are not imported; keep it but never let it run for all accounts.
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.ApplyRuleScopeUnresolved));
                rule = rule with { IsEnabled = false, AccountScope = scope.Count > 0 ? scope : [] };
            }

            if (existingRuleIds.Contains(rule.Id) || rulesToAdd.Any(r => r.Id == rule.Id))
            {
                rule = rule with { Id = Guid.NewGuid() };
            }

            rulesToAdd.Add(rule);
            ruleResults.Add(new ImportItemResult(draft.ItemId, ImportItemOutcome.Imported, notices) { RuleId = rule.Id });
            if (draft.ContentHash is { } hash)
            {
                ledgerEntries.Add(new ImportLedgerEntry(plan.Location.Source.ToString(), RuleKind, hash, rule.Id.ToString("N"), now));
            }
        }

        var applyGeneral = selection.ApplyGeneralSettings && plan.GeneralSettings is { HasChanges: true };
        if (accountsToAdd.Count > 0 || rulesToAdd.Count > 0 || applyGeneral)
        {
            await _target.CommitAsync(
                new ImportCommit
                {
                    AccountsToAdd = accountsToAdd,
                    RulesToAdd = rulesToAdd,
                    GeneralSettings = applyGeneral ? plan.GeneralSettings : null,
                },
                cancellationToken).ConfigureAwait(false);
        }

        var resultNotices = new List<ImportNotice>();
        try
        {
            await _ledger.AppendAsync(ledgerEntries, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The configuration is already saved; only the provenance record is missing (re-imports still detect accounts).
            LogLedgerWriteFailed(_logger, exception.GetType().Name);
            resultNotices.Add(ImportNotice.Warning(ImportNoticeCodes.ApplyLedgerNotWritten));
        }

        var result = new ImportResult
        {
            PlanId = plan.PlanId,
            Accounts = accountResults,
            Rules = ruleResults,
            GeneralSettingsApplied = applyGeneral,
            Notices = resultNotices,
        };
        LogApplied(_logger, plan.Location.Source, result.ImportedAccountCount, result.ImportedRuleCount, applyGeneral);
        return result;
    }

    internal static string HashIdentity(string identityKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("account\n" + identityKey)));

    /// <summary>
    /// Hash of what a rule does (name, conditions, actions, stop processing), ignoring the properties that import or the
    /// user change afterwards (identifier, enabled state, execution mode, authorization, order, account scope). Lets a
    /// re-import recognize rules it added before even when the import ledger could not be written.
    /// </summary>
    internal static string HashRuleShape(MailRule rule)
    {
        var normalized = rule with
        {
            Id = Guid.Empty,
            IsEnabled = true,
            Mode = RuleExecutionMode.Simulation,
            DestructiveActionsAuthorized = false,
            Order = 0,
            AccountScope = [],
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized, ConfigurationJsonContext.Default.MailRule)));
    }

    private static bool IsDuplicateNotice(ImportNotice notice) =>
        notice.Code is ImportNoticeCodes.AccountDuplicateExisting or ImportNoticeCodes.AccountPreviouslyImported or ImportNoticeCodes.AccountDuplicateInSource;

    private static bool SameFingerprints(IReadOnlyList<ImportSourceFingerprint> expected, IReadOnlyList<ImportSourceFingerprint> actual)
    {
        static string Key(ImportSourceFingerprint f) => f.LogicalName + "|" + f.Sha256Hex + "|" + f.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var left = expected.Select(Key).Order(StringComparer.Ordinal).ToList();
        var right = actual.Select(Key).Order(StringComparer.Ordinal).ToList();
        return left.SequenceEqual(right, StringComparer.Ordinal);
    }

    private IImportSource SourceFor(ImportSourceLocation location) =>
        _sources.FirstOrDefault(s => s.Kind == location.Source)
        ?? throw new ImportSourceException("No reader is registered for this import source.");

    /// <summary>Duplicate classification against the configuration, the ledger and earlier items of the same plan.</summary>
    private sealed class DuplicateIndex
    {
        private readonly Dictionary<string, AccountId> _accountsByKey = new(StringComparer.Ordinal);
        private readonly HashSet<string> _addresses = new(StringComparer.Ordinal);
        private readonly HashSet<string> _displayNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AccountId> _ledgerAccounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> _ledgerRules = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> _ruleShapes = new(StringComparer.Ordinal);

        public DuplicateIndex(ImportSourceKind source, ImportTargetState state, IReadOnlyList<ImportLedgerEntry> ledger)
        {
            var accountIds = new HashSet<AccountId>();
            foreach (var account in state.Accounts)
            {
                accountIds.Add(account.Id);
                if (ImportAccountIdentity.GetKey(account) is { } key)
                {
                    _accountsByKey.TryAdd(key, account.Id);
                }

                if (ImportAccountIdentity.GetAddressKey(account) is { } address)
                {
                    _addresses.Add(address);
                }

                _displayNames.Add(account.DisplayName);
            }

            var ruleIds = state.Rules.Select(r => r.Id).ToHashSet();
            foreach (var rule in state.Rules)
            {
                _ruleShapes.TryAdd(HashRuleShape(rule), rule.Id);
            }

            var sourceName = source.ToString();
            foreach (var entry in ledger.Where(e => e.Source == sourceName))
            {
                // Only entries whose target still exists count: a deleted account or rule may be imported again.
                if (entry.Kind == AccountKind && AccountId.TryParse(entry.TargetId, out var accountId) && accountIds.Contains(accountId))
                {
                    _ledgerAccounts.TryAdd(entry.Hash, accountId);
                }
                else if (entry.Kind == RuleKind && Guid.TryParseExact(entry.TargetId, "N", out var ruleId) && ruleIds.Contains(ruleId))
                {
                    _ledgerRules.TryAdd(entry.Hash, ruleId);
                }
            }
        }

        public ImportedAccountDraft Classify(ImportedAccountDraft draft, Dictionary<string, string> planKeys)
        {
            var notices = draft.Notices.Where(n => !IsDuplicateNotice(n) && n.Code is not (ImportNoticeCodes.AccountSameAddressExists or ImportNoticeCodes.AccountDisplayNameExists)).ToList();
            var status = draft.Status == ImportItemStatus.Duplicate ? ImportItemStatus.Ready : draft.Status;
            AccountId? duplicateOf = null;
            string? duplicateOfItem = null;

            var key = ImportAccountIdentity.GetKey(draft.Settings);
            if (key is not null && _accountsByKey.TryGetValue(key, out var existing))
            {
                duplicateOf = existing;
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountDuplicateExisting));
            }
            else if (key is not null && _ledgerAccounts.TryGetValue(HashIdentity(key), out var imported))
            {
                duplicateOf = imported;
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountPreviouslyImported));
            }
            else if (key is not null && planKeys.TryGetValue(key, out var earlierItem))
            {
                duplicateOfItem = earlierItem;
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountDuplicateInSource, earlierItem));
            }

            if (duplicateOf is not null || duplicateOfItem is not null)
            {
                status = ImportItemStatus.Duplicate;
            }
            else
            {
                if (key is not null)
                {
                    planKeys[key] = draft.ItemId;
                }

                if (ImportAccountIdentity.GetAddressKey(draft.Settings) is { } address && _addresses.Contains(address))
                {
                    notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSameAddressExists));
                    status = ImportItemStatus.NeedsReview;
                }
            }

            if (_displayNames.Contains(draft.Settings.DisplayName))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountDisplayNameExists));
            }

            return draft with { Status = status, DuplicateOf = duplicateOf, DuplicateOfItemId = duplicateOfItem, Notices = notices };
        }

        public ImportedRuleDraft Classify(ImportedRuleDraft draft)
        {
            var notices = draft.Notices.Where(n => n.Code != ImportNoticeCodes.RuleDuplicate).ToList();
            // The ledger is authoritative (it also recognizes imported rules the user edited later); an identical rule in
            // the configuration is the fallback when the ledger was not written (popman.md §9 idempotence).
            Guid existing = default;
            if ((draft.ContentHash is { } hash && _ledgerRules.TryGetValue(hash, out existing))
                || _ruleShapes.TryGetValue(HashRuleShape(draft.Rule), out existing))
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.RuleDuplicate));
                return draft with { Status = ImportItemStatus.Duplicate, DuplicateOf = existing, Notices = notices };
            }

            return draft with
            {
                Status = draft.Status == ImportItemStatus.Duplicate ? ImportItemStatus.NeedsReview : draft.Status,
                DuplicateOf = null,
                Notices = notices,
            };
        }
    }

    [LoggerMessage(EventId = 7031, Level = LogLevel.Information, Message = "Import discovery found {CandidateCount} candidate locations")]
    private static partial void LogDiscovered(ILogger logger, int candidateCount);

    [LoggerMessage(EventId = 7032, Level = LogLevel.Information, Message = "Import preview from {Source}: {AccountCount} accounts ({DuplicateCount} duplicates), {RuleCount} rules, {UnsupportedCount} unsupported items")]
    private static partial void LogPlanCreated(ILogger logger, ImportSourceKind source, int accountCount, int duplicateCount, int ruleCount, int unsupportedCount);

    [LoggerMessage(EventId = 7033, Level = LogLevel.Warning, Message = "Import from {Source} refused: the source changed after the preview")]
    private static partial void LogSourceChanged(ILogger logger, ImportSourceKind source);

    [LoggerMessage(EventId = 7034, Level = LogLevel.Information, Message = "Import from {Source} applied: {AccountCount} accounts, {RuleCount} rules, general settings {GeneralApplied}")]
    private static partial void LogApplied(ILogger logger, ImportSourceKind source, int accountCount, int ruleCount, bool generalApplied);

    [LoggerMessage(EventId = 7035, Level = LogLevel.Warning, Message = "The import ledger could not be written ({ErrorType}); the import itself was saved")]
    private static partial void LogLedgerWriteFailed(ILogger logger, string errorType);
}
