namespace MailMonitor.Core.AccountSetup;

/// <summary>
/// Localization resource keys used in <see cref="DiscoveredConfiguration.Notes"/> and in preset
/// <c>notes</c>. The UI resolves them from its string resources (English and Czech); an unknown key
/// must be ignored, not shown raw.
/// </summary>
public static class DiscoveryNoteKeys
{
    // Provider-specific user actions (docs/providers/presets.md section 1.1).
    public const string OutlookEnableImapPop = "Discovery_Note_OutlookEnableImapPop";
    public const string Microsoft365TenantPolicy = "Discovery_Note_Microsoft365TenantPolicy";
    public const string GmailEnablePop = "Discovery_Note_GmailEnablePop";
    public const string GmailAppPasswordRequires2Sv = "Discovery_Note_GmailAppPasswordRequires2Sv";
    public const string GoogleWorkspaceAdminPolicy = "Discovery_Note_GoogleWorkspaceAdminPolicy";
    public const string YahooAppPassword = "Discovery_Note_YahooAppPassword";
    public const string ICloudAppPassword = "Discovery_Note_ICloudAppPassword";
    public const string ICloudUserNameLocalPart = "Discovery_Note_ICloudUserNameLocalPart";
    public const string ICloudNoPop = "Discovery_Note_ICloudNoPop";
    public const string GmxEnableImapPop = "Discovery_Note_GmxEnableImapPop";
    public const string GmxAppPasswordIf2Fa = "Discovery_Note_GmxAppPasswordIf2Fa";
    public const string FastmailAppPassword = "Discovery_Note_FastmailAppPassword";
    public const string SeznamAppPasswordIf2Fa = "Discovery_Note_SeznamAppPasswordIf2Fa";
    public const string SeznamPop3LoginDelay = "Discovery_Note_SeznamPop3LoginDelay";

    // Generic notes added by the discovery service.
    public const string OAuthNotConfigured = "Discovery_Note_OAuthNotConfigured";
    public const string OAuthBroadScope = "Discovery_Note_OAuthBroadScope";
    public const string UnverifiedPreset = "Discovery_Note_UnverifiedPreset";
    public const string HostOutsideEmailDomain = "Discovery_Note_HostOutsideEmailDomain";
    public const string StartTlsOnly = "Discovery_Note_StartTlsOnly";
    public const string DomainAsserted = "Discovery_Note_DomainAsserted";
    public const string DetectedByMx = "Discovery_Note_DetectedByMx";
    public const string ThirdPartyDatabase = "Discovery_Note_ThirdPartyDatabase";
    public const string GuessRequiresConnectionTest = "Discovery_Note_GuessRequiresConnectionTest";

    /// <summary>Every key defined here (for resource-completeness tests).</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        OutlookEnableImapPop, Microsoft365TenantPolicy, GmailEnablePop, GmailAppPasswordRequires2Sv,
        GoogleWorkspaceAdminPolicy, YahooAppPassword, ICloudAppPassword, ICloudUserNameLocalPart, ICloudNoPop,
        GmxEnableImapPop, GmxAppPasswordIf2Fa, FastmailAppPassword, SeznamAppPasswordIf2Fa, SeznamPop3LoginDelay,
        OAuthNotConfigured, OAuthBroadScope, UnverifiedPreset, HostOutsideEmailDomain, StartTlsOnly, DomainAsserted,
        DetectedByMx, ThirdPartyDatabase, GuessRequiresConnectionTest,
    ];
}

/// <summary>
/// Machine-readable reason codes for <see cref="DiscoveryStep.Detail"/>. Not localized text.
/// <see cref="HttpStatus"/> is reported with the numeric status appended ("http-status-404").
/// </summary>
public static class DiscoveryStepDetails
{
    public const string DisabledByOptions = "disabled-by-options";
    public const string NotNeededVerifiedPreset = "not-needed-verified-preset";
    public const string NotNeededEarlierSource = "not-needed-earlier-source";
    public const string NoMatch = "no-match";
    public const string MxNoKnownProvider = "mx-no-known-provider";
    public const string HttpStatus = "http-status";
    public const string NetworkError = "network-error";
    public const string DnsError = "dns-error";
    public const string RedirectNotHttps = "redirect-not-https";
    public const string RedirectForeignHost = "redirect-foreign-host";
    public const string TooManyRedirects = "too-many-redirects";
    public const string NotXml = "content-type-not-xml";
    public const string TooLarge = "response-too-large";
    public const string InvalidEncoding = "invalid-encoding";
    public const string InvalidXml = "invalid-xml";
    public const string DtdProhibited = "dtd-prohibited";
    public const string NoUsableServers = "no-usable-servers";
    public const string PlainSocketDropped = "plain-socket-dropped";
    public const string InvalidServerDropped = "invalid-server-dropped";
    public const string UnsupportedAuthenticationDropped = "unsupported-authentication-dropped";
    public const string DiscoveredOAuthIgnored = "discovered-oauth-ignored";
    public const string OAuthNotInRegistry = "oauth-not-in-registry";

    /// <summary>A discovered server on a host that accepts only OAuth (Microsoft) offered a password; the password was dropped.</summary>
    public const string PasswordRefusedForOAuthOnlyHost = "password-refused-oauth-only-host";
    public const string CandidateLimitReached = "candidate-limit-reached";
}
