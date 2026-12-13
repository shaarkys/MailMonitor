using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.AccountSetup;

/// <summary>Where a discovered configuration came from (its provenance and trust level).</summary>
public enum DiscoverySource
{
    /// <summary>Verified preset shipped with the application, matched by the address's domain.</summary>
    BuiltInPreset = 0,

    /// <summary>Built-in OAuth provider registry (its <c>EmailDomains</c>); API-based providers.</summary>
    OAuthRegistry = 1,

    /// <summary>Domain-asserted: https://autoconfig.&lt;domain&gt;/mail/config-v1.1.xml.</summary>
    DomainAutoconfig = 2,

    /// <summary>Domain-asserted: https://&lt;domain&gt;/.well-known/autoconfig/mail/config-v1.1.xml.</summary>
    WellKnownAutoconfig = 3,

    /// <summary>DNS MX records matched a preset's MX suffixes (DNS is unauthenticated; selects only among presets).</summary>
    MxHeuristic = 4,

    /// <summary>Third-party database (Mozilla ISPDB), opt-in.</summary>
    Ispdb = 5,

    /// <summary>RFC 6186 SRV records. Reserved; not produced in Phase 2.</summary>
    SrvRecord = 6,

    /// <summary>Conventional host-name guess (imap.&lt;domain&gt;, pop.&lt;domain&gt;). Never applied without a connection test.</summary>
    Guess = 7,
}

/// <summary>Outcome of one discovery step.</summary>
public enum DiscoveryStepOutcome
{
    /// <summary>The source answered with usable data.</summary>
    Found = 0,

    /// <summary>The source answered but had nothing for this domain (HTTP 404, no MX records, no preset).</summary>
    NotFound = 1,

    /// <summary>The source could not be queried or returned an error (network, TLS, DNS, HTTP status).</summary>
    Failed = 2,

    /// <summary>The step did not finish within its time budget.</summary>
    TimedOut = 3,

    /// <summary>The step was not run (disabled by options, or not needed).</summary>
    Skipped = 4,

    /// <summary>The source answered, but the data (or part of it) was rejected for security reasons.</summary>
    Rejected = 5,
}

/// <summary>
/// One entry of the transparency log shown in the account wizard. Contains only the queried
/// source host or domain, never the full e-mail address, credentials or response bodies.
/// </summary>
/// <param name="Source">Which pipeline stage this step belongs to.</param>
/// <param name="Target">What was queried: a domain or a URL without query string (never the address).</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">Machine-readable reason code from <see cref="DiscoveryStepDetails"/>, or null.</param>
/// <param name="CandidateCount">Number of candidates this step contributed.</param>
public sealed record DiscoveryStep(
    DiscoverySource Source,
    string Target,
    DiscoveryStepOutcome Outcome,
    string? Detail = null,
    int CandidateCount = 0);

/// <summary>
/// One proposed account configuration. A proposal is never applied automatically unless
/// <see cref="IsVerified"/> is true, and even then the user confirms it in the wizard.
/// </summary>
public sealed record DiscoveredConfiguration
{
    public required DiscoverySource Source { get; init; }

    public required MailProtocol Protocol { get; init; }

    /// <summary>IMAP/POP3 endpoint; null for API-based protocols (Microsoft Graph, Gmail API).</summary>
    public ServerEndpoint? Server { get; init; }

    /// <summary>
    /// Authentication kinds usable for this endpoint, in preference order. <see cref="AuthenticationKind.OAuth2"/>
    /// appears only when <see cref="OAuthRegistrationId"/> resolves to a registry entry whose resource
    /// allows this host; OAuth metadata from discovered documents is never used.
    /// </summary>
    public required IReadOnlyList<AuthenticationKind> SupportedAuthentication { get; init; }

    /// <summary>OAuth registry entry used for <see cref="AuthenticationKind.OAuth2"/>, if offered.</summary>
    public string? OAuthRegistrationId { get; init; }

    /// <summary>Login-name template as published by the source (<c>%EMAILADDRESS%</c>, <c>%EMAILLOCALPART%</c>, <c>%EMAILDOMAIN%</c>).</summary>
    public string? UserNameTemplate { get; init; }

    /// <summary>Login name with the template resolved for this address; null when the template could not be resolved.</summary>
    public string? UserName { get; init; }

    /// <summary>Preset identifier when the proposal comes from a shipped preset.</summary>
    public string? PresetId { get; init; }

    /// <summary>True when password login needs a provider-issued app password (the normal password is rejected).</summary>
    public bool RequiresAppPassword { get; init; }

    /// <summary>Official provider help page (for example app-password instructions) from the preset.</summary>
    public string? HelpUrl { get; init; }

    /// <summary>Localization resource keys (see <see cref="DiscoveryNoteKeys"/>) describing required user actions or warnings.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Provider-imposed minimum interval between logins (for example Seznam POP3 LOGIN-DELAY), if known.</summary>
    public TimeSpan? MinimumPollInterval { get; init; }

    /// <summary>True only for data from a verified shipped preset or registry entry.</summary>
    public bool IsVerified { get; init; }

    /// <summary>True when the server host is outside the address's domain and not a verified preset host; the UI must highlight it.</summary>
    public bool IsHostOutsideEmailDomain { get; init; }

    /// <summary>At most one candidate per result is recommended: the first usable, non-guessed proposal.</summary>
    public bool Recommended { get; init; }
}

/// <summary>Result of <see cref="IAccountDiscoveryService.DiscoverAsync"/>.</summary>
public sealed record AccountDiscoveryResult
{
    /// <summary>Normalized address (local part as typed, domain lower-case ASCII/punycode).</summary>
    public required string EmailAddress { get; init; }

    /// <summary>Lower-case ASCII (punycode) domain.</summary>
    public required string Domain { get; init; }

    /// <summary>Proposals ordered by recommendation (best first). May be empty only when the run was cancelled by timeout before the fallback.</summary>
    public required IReadOnlyList<DiscoveredConfiguration> Candidates { get; init; }

    /// <summary>Identifier of the recognized preset (by domain or MX), if any.</summary>
    public string? RecognizedProviderId { get; init; }

    /// <summary>OAuth registry entry recognized for the address (EmailDomains, preset or MX detection), if any.</summary>
    public string? OAuthRegistrationId { get; init; }

    /// <summary>What was queried, which source answered and which failed, in pipeline order.</summary>
    public required IReadOnlyList<DiscoveryStep> Steps { get; init; }
}
