using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;

namespace MailMonitor.Providers.MailKit.Internal;

/// <summary>
/// Collects one outcome per requested message of a <see cref="MessageOperationRequest"/>
/// (provider-contract.md §5). The first decision for a key wins, so later code paths cannot turn a
/// failure into a confirmation by accident; keys that never received a decision are reported as
/// <see cref="OperationState.Failed"/> ("not sent"), never as confirmed.
/// </summary>
internal class OperationTracker
{
    /// <summary>Stable error codes (in addition to <see cref="ProviderErrorCategory"/> names).</summary>
    public const string CapabilityMissing = "CapabilityMissing";
    public const string ReadOnly = "ReadOnly";
    public const string CrossAccount = "CrossAccount";
    public const string InvalidKey = "InvalidKey";
    public const string NotSent = "NotSent";
    public const string ConnectionLost = "ConnectionLost";

    private readonly Dictionary<MessageKey, MessageOperationOutcome> _outcomes = [];

    public OperationTracker(MessageOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;
    }

    public MessageOperationRequest Request { get; }

    /// <summary>Distinct requested keys that have no outcome yet, in request order.</summary>
    public IEnumerable<MessageKey> PendingKeys => Request.Messages.Distinct().Where(k => !_outcomes.ContainsKey(k));

    public bool HasPending => PendingKeys.Any();

    /// <summary>
    /// Defensive local checks the application already performs (read-only account, foreign keys, capability).
    /// Returns true when nothing is left to send.
    /// </summary>
    public bool RejectAllIfInvalid(AccountId accountId, AccessMode accessMode, ProviderCapabilities capabilities)
    {
        Reject(Request.Messages.Where(k => k.AccountId != accountId), CrossAccount, "The message belongs to a different account.");
        if (Request.AccountId != accountId)
        {
            Reject(PendingKeys.ToList(), CrossAccount, "The request belongs to a different account.");
        }

        if (accessMode != AccessMode.Manage)
        {
            Reject(PendingKeys.ToList(), ReadOnly, "The account is read-only.");
        }

        if (!Enum.IsDefined(Request.Kind) || !capabilities.HasFlag(Request.Kind.RequiredCapability()))
        {
            Reject(PendingKeys.ToList(), CapabilityMissing, "The server does not support this operation.");
        }

        return !HasPending;
    }

    public void Confirm(IEnumerable<MessageKey> keys) => Set(keys, OperationState.Confirmed, null, null);

    public void Fail(IEnumerable<MessageKey> keys, string errorCode, string detail) => Set(keys, OperationState.Failed, errorCode, detail);

    public void Fail(IEnumerable<MessageKey> keys, ProviderErrorCategory category, string detail) => Fail(keys, category.ToString(), detail);

    public void Reject(IEnumerable<MessageKey> keys, string errorCode, string detail) => Set(keys, OperationState.Rejected, errorCode, detail);

    public void Ambiguous(IEnumerable<MessageKey> keys, string detail) => Set(keys, OperationState.Ambiguous, ConnectionLost, detail);

    public void Pending(IEnumerable<MessageKey> keys, string errorCode, string detail) => Set(keys, OperationState.Pending, errorCode, detail);

    public void FailPending(ProviderErrorCategory category, string detail) => Fail(PendingKeys.ToList(), category, detail);

    public void RejectPending(string errorCode, string detail) => Reject(PendingKeys.ToList(), errorCode, detail);

    /// <summary>One outcome per requested key (duplicates repeat the same outcome), in request order.</summary>
    public MessageOperationResult ToResult() => new(
        Request.OperationId,
        [.. Request.Messages.Select(k => _outcomes.TryGetValue(k, out var outcome)
            ? outcome
            : new MessageOperationOutcome(k, OperationState.Failed, NotSent, "The operation was not sent to the server."))]);

    private void Set(IEnumerable<MessageKey> keys, OperationState state, string? errorCode, string? detail)
    {
        foreach (var key in keys)
        {
            _outcomes.TryAdd(key, new MessageOperationOutcome(key, state, errorCode, detail));
        }
    }
}
