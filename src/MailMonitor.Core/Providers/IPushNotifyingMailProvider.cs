namespace MailMonitor.Core.Providers;

/// <summary>
/// Optional extension of <see cref="IMailProvider"/> for providers whose server can push change
/// notifications over an open connection (IMAP IDLE, RFC 2177). A provider implements this interface
/// and declares <see cref="ProviderCapabilities.PushNotifications"/> only while push is actually
/// usable for the account; callers must check both.
/// </summary>
/// <remarks>
/// <para>
/// The wait uses a connection of its own, so it never blocks synchronization or operations on the
/// provider. It only signals that something changed; the caller then runs a normal synchronization
/// cycle (push never replaces <see cref="IMailProvider.SynchronizeAsync"/>, and the poll interval stays
/// the safety net).
/// </para>
/// <para>
/// Implementations re-issue the server-side wait well within server inactivity limits (IMAP: at most
/// every 25 minutes, RFC 2177 requires less than 29) and bound the wait by <c>maxWait</c>, so a dead
/// connection never stalls the caller longer than the poll interval plus a small grace period.
/// </para>
/// </remarks>
public interface IPushNotifyingMailProvider
{
    /// <summary>
    /// Waits until the server reports a change in <paramref name="folderId"/> (the inbox when null),
    /// <paramref name="maxWait"/> elapses, or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <returns>
    /// True when the server reported changes. False when <paramref name="maxWait"/> elapsed without
    /// changes, or immediately when push is not available (for example the server does not support
    /// IDLE, or the capabilities are not known yet); the caller then falls back to its timer.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="MailProviderException">The push connection failed; the caller falls back to polling.</exception>
    Task<bool> WaitForChangesAsync(string? folderId, TimeSpan maxWait, CancellationToken cancellationToken);
}
