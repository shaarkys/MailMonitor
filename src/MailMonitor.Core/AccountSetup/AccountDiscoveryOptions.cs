namespace MailMonitor.Core.AccountSetup;

/// <summary>
/// Privacy and network switches for <see cref="IAccountDiscoveryService"/>. The defaults follow
/// ADR 0015: the domain's own HTTPS autoconfig and the OS resolver's MX lookup are on; the
/// third-party ISPDB lookup and sending the full address are off.
/// </summary>
public sealed record AccountDiscoveryOptions
{
    /// <summary>Upper bound accepted for <see cref="Timeout"/>.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Default overall time budget of one discovery run.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Default options (shared immutable instance).</summary>
    public static AccountDiscoveryOptions Default { get; } = new();

    /// <summary>
    /// Fetch https://autoconfig.&lt;domain&gt;/mail/config-v1.1.xml and
    /// https://&lt;domain&gt;/.well-known/autoconfig/mail/config-v1.1.xml (HTTPS only). Sends the domain
    /// to the domain's own web server.
    /// </summary>
    public bool AllowDomainAutoconfig { get; init; } = true;

    /// <summary>Query the domain's MX records through the OS-configured DNS resolver (no DNS-over-HTTPS).</summary>
    public bool AllowMxLookup { get; init; } = true;

    /// <summary>
    /// Opt-in: query the Mozilla ISPDB (https://autoconfig.thunderbird.net/v1.1/&lt;domain&gt;). Sends the
    /// domain to a third party, therefore off by default.
    /// </summary>
    public bool AllowIspdbLookup { get; init; }

    /// <summary>
    /// Opt-in: append <c>?emailaddress=&lt;address&gt;</c> to the domain autoconfig requests so the ISP can
    /// personalise the answer. Never sent to the ISPDB. Off by default.
    /// </summary>
    public bool SendEmailAddressToAutoconfig { get; init; }

    /// <summary>Overall time budget. Must be positive and at most <see cref="MaxTimeout"/>.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;
}
