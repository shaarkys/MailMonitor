using System.Security.Cryptography.X509Certificates;

namespace MailMonitor.Providers.MailKit;

/// <summary>
/// Options of the IMAP and POP3 providers. Defaults follow docs/providers/imap-pop3.md. The options are
/// read when a provider instance is created; changing them afterwards affects only new instances.
/// </summary>
public sealed class MailKitProviderOptions
{
    /// <summary>Lower bound accepted for <see cref="ConnectTimeout"/> and <see cref="OperationTimeout"/>.</summary>
    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound accepted for <see cref="ConnectTimeout"/> and <see cref="OperationTimeout"/>.</summary>
    public static readonly TimeSpan MaximumTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Upper bound for <see cref="IdleRefreshInterval"/> (RFC 2177 requires re-issuing IDLE within 29 minutes).</summary>
    public static readonly TimeSpan MaximumIdleRefreshInterval = TimeSpan.FromMinutes(25);

    /// <summary>
    /// Time allowed for TCP connect, TLS handshake (including STARTTLS/STLS) and the server greeting.
    /// Default 2 minutes (MailKit's default socket timeout, imap-pop3.md §2.4).
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Socket read/write timeout for every command after the connection is established
    /// (<c>MailService.Timeout</c>). Default 2 minutes. An elapsed timeout is treated as a dead connection.
    /// </summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Additional trust anchors for servers whose certificate chains to a private CA (enterprise PKI).
    /// When the operating system rejects a server certificate only because of its chain, the chain is
    /// rebuilt against these roots alone (custom root trust, server-authentication EKU required,
    /// revocation per <see cref="CheckCertificateRevocation"/>). Host-name mismatches and missing
    /// certificates are never accepted. Empty by default: self-signed servers fail with a TLS error.
    /// </summary>
    public X509Certificate2Collection AdditionalTrustedRoots { get; } = [];

    /// <summary>Whether certificate revocation is checked online (default true; never disable silently).</summary>
    public bool CheckCertificateRevocation { get; set; } = true;

    /// <summary>
    /// How long one IDLE command may run before it is ended and re-issued. Default 9 minutes
    /// (MailKit default, safe behind NAT gateways); clamped to at most 25 minutes.
    /// </summary>
    public TimeSpan IdleRefreshInterval { get; set; } = TimeSpan.FromMinutes(9);

    /// <summary>
    /// Extra time an IDLE wait may exceed its maximum before the push connection is considered dead and
    /// closed (watchdog, imap-pop3.md §5.4). Default 2 minutes.
    /// </summary>
    public TimeSpan IdleWatchdogGrace { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// POP3 servers without <c>TOP</c>: messages up to this size are downloaded with <c>RETR</c> to read
    /// their headers during synchronization (never when the server advertises <c>EXPIRE 0</c>). Larger
    /// messages are listed with size and UIDL only. Zero disables the fallback. Default 256 KiB.
    /// </summary>
    public long Pop3HeaderFallbackMaxBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// Upper bound for one POP3 <c>TOP n 0</c> response (the header block), enforced while the data arrives: a server that
    /// sends more (a hostile server, or one that ignores the line count and sends the whole message) is cut off. During
    /// synchronization such a message is then listed with UIDL and size only. Default 512 KiB; must be positive.
    /// </summary>
    public long Pop3HeaderMaxBytes { get; set; } = 512 * 1024;

    /// <summary>Maximum number of UIDs per IMAP FETCH command (bounds response size). Default 500.</summary>
    public int FetchBatchSize { get; set; } = 500;

    /// <summary>
    /// How often a dropped IMAP connection is re-established transparently within one read-only call
    /// (synchronization, headers, download). Write operations are never repeated after they were sent.
    /// Default 1.
    /// </summary>
    public int MaxReconnectAttempts { get; set; } = 1;

    /// <summary>
    /// Header fields fetched with the metadata for rules and displayed in <c>MessageSummary.Headers</c>
    /// (imap-pop3.md §5.3).
    /// </summary>
    public IList<string> RuleHeaderNames { get; } =
    [
        "From", "Reply-To", "Return-Path", "To", "Cc", "Subject", "Date", "Message-ID", "List-Id",
        "Authentication-Results", "Content-Type",
    ];

    internal MailKitProviderOptions Validated()
    {
        if (ConnectTimeout < MinimumTimeout || ConnectTimeout > MaximumTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout), ConnectTimeout, "The connect timeout must be between 1 second and 10 minutes.");
        }

        if (OperationTimeout < MinimumTimeout || OperationTimeout > MaximumTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(OperationTimeout), OperationTimeout, "The operation timeout must be between 1 second and 10 minutes.");
        }

        if (IdleRefreshInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IdleRefreshInterval), IdleRefreshInterval, "The IDLE refresh interval must be positive.");
        }

        if (IdleWatchdogGrace < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IdleWatchdogGrace), IdleWatchdogGrace, "The IDLE watchdog grace must not be negative.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(Pop3HeaderFallbackMaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Pop3HeaderMaxBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(FetchBatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FetchBatchSize, 5000);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxReconnectAttempts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxReconnectAttempts, 5);
        return this;
    }

    internal TimeSpan EffectiveIdleRefreshInterval =>
        IdleRefreshInterval > MaximumIdleRefreshInterval ? MaximumIdleRefreshInterval : IdleRefreshInterval;
}
