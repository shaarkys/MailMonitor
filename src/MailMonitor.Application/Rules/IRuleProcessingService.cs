using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;

namespace MailMonitor.Application.Rules;

/// <summary>An explicit (user-requested) rule run over cached messages.</summary>
public sealed record RuleRunRequest
{
    /// <summary>Upper bound of messages per on-demand run.</summary>
    public const int MaxMessages = 5000;

    public required AccountId AccountId { get; init; }

    /// <summary>Messages to process; empty = the account's newest cached messages (up to <see cref="MaxMessages"/>).</summary>
    public IReadOnlyList<MessageKey> Messages { get; init; } = [];

    /// <summary>
    /// Also execute server actions of active rules (subject to every safeguard and the executed-action ledger). False
    /// updates the local annotations only.
    /// </summary>
    public bool ExecuteServerActions { get; init; }
}

/// <summary>Counters and warnings of one rule run (cycle, on-demand run or recomputation).</summary>
public sealed record RuleRunSummary
{
    /// <summary>Upper bound of warnings kept per run.</summary>
    public const int MaxWarnings = 100;

    public static RuleRunSummary Empty { get; } = new();

    public int MessagesEvaluated { get; init; }

    public int AnnotationsChanged { get; init; }

    public int BodiesFetched { get; init; }

    public int ActionsExecuted { get; init; }

    public int ActionsSimulated { get; init; }

    public int ActionsSkipped { get; init; }

    public int ActionsFailed { get; init; }

    /// <summary>The per-run maximum of destructive actions was reached; further destructive actions were skipped.</summary>
    public bool DestructiveLimitReached { get; init; }

    /// <summary>Evaluation and processing warnings (bounded by <see cref="MaxWarnings"/>); never contain message content.</summary>
    public IReadOnlyList<RuleEvaluationWarning> Warnings { get; init; } = [];
}

/// <summary>Request for a dry run of (possibly unsaved) rules against cached messages.</summary>
public sealed record RuleSimulationRequest
{
    public const int MaxMessagesLimit = 2000;

    /// <summary>Restrict to one account; null = all accounts.</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Newest cached messages to test (clamped to 1..<see cref="MaxMessagesLimit"/>).</summary>
    public int MaxMessages { get; init; } = 500;
}

/// <summary>Result of a dry run for one message that at least one rule matched.</summary>
/// <param name="Key">The message.</param>
/// <param name="Subject">Subject, truncated for display.</param>
/// <param name="Result">The full evaluation result (matches with the actions they would perform, warnings).</param>
public sealed record RuleSimulationItem(MessageKey Key, string Subject, RuleEvaluationResult Result);

/// <summary>Result of <see cref="IRuleProcessingService.SimulateAsync"/>.</summary>
public sealed record RuleSimulationResult(
    int MessagesEvaluated,
    IReadOnlyList<RuleSimulationItem> Matches,
    IReadOnlyList<RuleEvaluationWarning> Warnings);

/// <summary>
/// Runs the configured rules (spec 8.5). After every synchronization cycle (before notifications are raised) it
/// evaluates the cycle's new and changed messages: local actions become persisted <see cref="RuleAnnotation"/>s, and
/// server actions of active rules are executed through <c>IMessageOperationService</c> with every safeguard (read-only
/// accounts, destructive authorization, Protect, per-run destructive maximum, executed-action ledger). Simulation rules
/// only record what they would do. See docs/architecture/rules.md.
/// </summary>
public interface IRuleProcessingService
{
    /// <summary>Raised (on a background thread) after stored annotations changed.</summary>
    event EventHandler<RuleAnnotationsChangedEventArgs>? AnnotationsChanged;

    /// <summary>Runs the rules on demand.</summary>
    Task<RuleRunSummary> RunAsync(RuleRunRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Returns current annotations of the given messages of one account, evaluating local actions first for messages
    /// that have none or an outdated one (never executes server actions). Used by notifications. When a body rule needs
    /// it, the bodies of those messages may be downloaded (bounded like a cycle; never for a disabled account).
    /// </summary>
    Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>> EnsureAnnotationsAsync(
        AccountId accountId,
        IReadOnlyList<MessageKey> keys,
        CancellationToken cancellationToken);

    /// <summary>
    /// Schedules a background recomputation of the local annotations of every cached message of the configured accounts
    /// (call after the rules or the accounts' rule inputs changed; account changes and rule changes seen during a cycle
    /// schedule it as well). Coalesces repeated requests; bounded, batched and cancelled on shutdown. Never touches the
    /// server: no server actions and no body downloads (body conditions only see bodies still held in memory).
    /// </summary>
    void RequestRecompute();

    /// <summary>Recomputes stale annotations now and returns when done (also used by <see cref="RequestRecompute"/>).</summary>
    Task<RuleRunSummary> RecomputeAnnotationsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Dry run: evaluates <paramref name="rules"/> (for example an unsaved rule being edited) against cached messages
    /// and returns what they match and would do. Writes nothing, executes nothing, downloads nothing (body conditions
    /// only see bodies that are still held in memory from earlier rule runs).
    /// </summary>
    Task<RuleSimulationResult> SimulateAsync(IReadOnlyList<MailRule> rules, RuleSimulationRequest request, CancellationToken cancellationToken);
}
