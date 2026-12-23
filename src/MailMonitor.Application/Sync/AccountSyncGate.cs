using System.Diagnostics.CodeAnalysis;
using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Sync;

/// <summary>
/// How often the connection of an account was changed and its cached mailbox was reset in this process. A sync worker
/// whose version is older than the gate's must reload the account settings before its next cycle.
/// </summary>
internal readonly record struct AccountSyncVersion(int Connection, int Mailbox);

/// <summary>
/// Coordinates synchronization cycles with changes of an account's connection. The sync coordinator runs every cycle
/// inside <see cref="EnterCycleAsync"/>; the account service holds <see cref="BlockAsync"/> while it resets the cache and
/// saves new connection settings. Blocking cancels a running cycle and waits until it has ended, so a cycle that uses the
/// old settings can never write into the reset cache. Registered as a singleton.
/// </summary>
public sealed class AccountSyncGate
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AccountId, State> _states = [];

    /// <summary>
    /// The cached mailbox of an account was reset: message keys known before belong to another mailbox. Raised on the thread
    /// that changed the account, before new cycles start; handlers must be short and must not throw.
    /// </summary>
    internal event Action<AccountId>? MailboxReset;

    /// <summary>The current versions; accounts that never changed are missing (default version).</summary>
    internal Dictionary<AccountId, AccountSyncVersion> SnapshotVersions()
    {
        lock (_gate)
        {
            return _states.ToDictionary(s => s.Key, s => s.Value.Version);
        }
    }

    internal AccountSyncVersion GetVersion(AccountId accountId)
    {
        lock (_gate)
        {
            return _states.TryGetValue(accountId, out var state) ? state.Version : default;
        }
    }

    /// <summary>Starts a cycle; waits while the account is blocked. Dispose the result when the cycle has ended.</summary>
    internal async Task<CycleEntry> EnterCycleAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var state = GetState(accountId);
        await state.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        // Not disposed: a blocker may still cancel it after the cycle ended, and without a timer it holds no resources.
        var superseded = new CancellationTokenSource();
        lock (_gate)
        {
            state.Running = superseded;
            if (state.Blockers > 0)
            {
                // A blocker is already waiting behind this cycle.
                superseded.Cancel();
            }

            return new CycleEntry(this, state, state.Version, superseded.Token);
        }
    }

    /// <summary>
    /// Cancels the running cycle of the account, waits until it has ended and keeps new cycles from starting until the
    /// result is disposed.
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="resetsMailbox">The cached mailbox is about to be reset: the results of the cancelled cycle are void.</param>
    /// <param name="cancellationToken">Cancels waiting for the cycle.</param>
    internal async Task<BlockEntry> BlockAsync(AccountId accountId, bool resetsMailbox, CancellationToken cancellationToken)
    {
        var state = GetState(accountId);
        CancellationTokenSource? running;
        lock (_gate)
        {
            state.Blockers++;
            state.ResetRequested |= resetsMailbox;
            running = state.Running;
        }

        try
        {
            if (running is not null)
            {
                await running.CancelAsync().ConfigureAwait(false);
            }

            await state.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                EndBlock(state);
            }

            throw;
        }

        return new BlockEntry(this, accountId, state);
    }

    private static void EndBlock(State state)
    {
        if (--state.Blockers == 0)
        {
            state.ResetRequested = false;
        }
    }

    private State GetState(AccountId accountId)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(accountId, out var state))
            {
                state = new State();
                _states[accountId] = state;
            }

            return state;
        }
    }

    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "The state lives as long as the process-wide gate; the semaphore never allocates a wait handle.")]
    internal sealed class State
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public CancellationTokenSource? Running { get; set; }

        public int Blockers { get; set; }

        public bool ResetRequested { get; set; }

        public AccountSyncVersion Version { get; set; }

        /// <summary>The mailbox was reset and has not been listed completely since.</summary>
        public bool ListingAfterReset { get; set; }
    }

    /// <summary>A running cycle.</summary>
    internal sealed class CycleEntry(AccountSyncGate owner, State state, AccountSyncVersion version, CancellationToken superseded) : IDisposable
    {
        private bool _disposed;

        /// <summary>Cancelled when the connection of the account is about to change.</summary>
        public CancellationToken Superseded { get; } = superseded;

        /// <summary>The version the cycle's settings must have.</summary>
        public AccountSyncVersion Version { get; } = version;

        /// <summary>The cycle was superseded by a change that resets the cached mailbox. Valid until the entry is disposed.</summary>
        public bool IsMailboxResetRequested
        {
            get { lock (owner._gate) { return state.ResetRequested; } }
        }

        /// <summary>The mailbox was reset because its connection changed, and no cycle has listed it completely since.</summary>
        public bool IsListingAfterReset
        {
            get { lock (owner._gate) { return state.ListingAfterReset; } }
        }

        /// <summary>The cycle listed the mailbox completely. Call before the entry is disposed.</summary>
        public void CompleteListingAfterReset()
        {
            lock (owner._gate)
            {
                state.ListingAfterReset = false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (owner._gate)
            {
                state.Running = null;
            }

            state.Semaphore.Release();
        }
    }

    /// <summary>Holds cycles of the account back. The new versions become visible when it is disposed.</summary>
    internal sealed class BlockEntry(AccountSyncGate owner, AccountId accountId, State state) : IDisposable
    {
        private bool _connectionChanged;
        private bool _mailboxReset;
        private bool _disposed;

        /// <summary>New connection settings were saved.</summary>
        public void MarkConnectionChanged() => _connectionChanged = true;

        /// <summary>The cached mailbox was (or may have been) deleted.</summary>
        public void MarkMailboxReset() => _mailboxReset = true;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (owner._gate)
            {
                if (_connectionChanged || _mailboxReset)
                {
                    state.Version = new AccountSyncVersion(state.Version.Connection + 1, state.Version.Mailbox + (_mailboxReset ? 1 : 0));
                    state.ListingAfterReset |= _mailboxReset;
                }

                EndBlock(state);
            }

            try
            {
                if (_mailboxReset)
                {
                    owner.MailboxReset?.Invoke(accountId);
                }
            }
            finally
            {
                state.Semaphore.Release();
            }
        }
    }
}
