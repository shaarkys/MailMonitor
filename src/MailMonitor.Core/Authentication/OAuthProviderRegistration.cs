using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Authentication;

/// <summary>Which client library/flow implements the registration.</summary>
public enum OAuthClientKind
{
    /// <summary>Microsoft identity platform via MSAL.NET (WAM broker on Windows, system browser elsewhere).</summary>
    Msal = 0,

    /// <summary>Standards-based RFC 8252 native-app flow: system browser, loopback redirect, PKCE S256.</summary>
    NativeAppPkce = 1,
}

[Flags]
public enum OAuthAccountTypes
{
    None = 0,
    Personal = 1,
    WorkOrSchool = 2,
    Both = Personal | WorkOrSchool,
}

/// <summary>Scopes for the two least-privilege profiles of one resource.</summary>
public sealed record OAuthScopeSets(IReadOnlyList<string> ReadOnly, IReadOnlyList<string> Manage)
{
    public IReadOnlyList<string> For(AccessMode mode) => mode == AccessMode.Manage ? Manage : ReadOnly;
}

/// <summary>
/// One token audience (resource) of a registration, e.g. Microsoft Graph or Outlook IMAP. A token
/// issued for a resource is only ever sent to <see cref="AllowedHosts"/> and only for
/// <see cref="Protocols"/>; this keeps token audience, scopes and protocol correctly associated.
/// </summary>
public sealed record OAuthResource
{
    /// <summary>Registry-unique identifier, e.g. "graph", "outlook-imap", "gmail-api".</summary>
    public required string Id { get; init; }

    public required IReadOnlyList<MailProtocol> Protocols { get; init; }

    /// <summary>Exact host names (lower case) the token may be sent to.</summary>
    public required IReadOnlyList<string> AllowedHosts { get; init; }

    public required OAuthScopeSets Scopes { get; init; }

    /// <summary>
    /// True when the scope set grants more than the protocol needs (e.g. Gmail IMAP requires
    /// https://mail.google.com/). The UI must warn and the resource is restricted to advanced mode
    /// unless a release explicitly approves it.
    /// </summary>
    public bool RequiresBroadScope { get; init; }
}

/// <summary>
/// Entry of the centralized OAuth provider registry (authentication amendment). Client IDs are
/// public identifiers, not secrets. <see cref="ClientSecret"/> exists only for providers whose
/// installed-app model requires a non-confidential "secret" parameter (Google desktop clients);
/// it must never be treated as a confidential credential nor be a server-side secret.
/// </summary>
public sealed record OAuthProviderRegistration
{
    /// <summary>Registry identifier, e.g. "microsoft", "google", or a user-defined ID for advanced mode.</summary>
    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    public required OAuthClientKind ClientKind { get; init; }

    /// <summary>Public client identifier; null when the build ships without an application-owned registration.</summary>
    public string? ClientId { get; init; }

    /// <summary>Non-confidential installed-app client secret where the provider requires one.</summary>
    public string? ClientSecret { get; init; }

    /// <summary>MSAL authority (e.g. https://login.microsoftonline.com/common) or OIDC issuer.</summary>
    public string? Authority { get; init; }

    /// <summary>Tenant restriction for organizational registrations (MSAL), e.g. a tenant GUID.</summary>
    public string? Tenant { get; init; }

    public OAuthAccountTypes AccountTypes { get; init; } = OAuthAccountTypes.Both;

    public Uri? AuthorizationEndpoint { get; init; }

    public Uri? TokenEndpoint { get; init; }

    public Uri? RevocationEndpoint { get; init; }

    /// <summary>
    /// Redirect URIs registered with the provider. Loopback URIs (http://127.0.0.1, http://[::1],
    /// http://localhost) get an ephemeral port at runtime; broker URIs are used as-is.
    /// </summary>
    public IReadOnlyList<Uri> RedirectUris { get; init; } = [];

    public required IReadOnlyList<OAuthResource> Resources { get; init; }

    /// <summary>E-mail domains (lower case) that map to this provider for automatic detection.</summary>
    public IReadOnlyList<string> EmailDomains { get; init; } = [];

    /// <summary>True for entries shipped with the application (standard mode).</summary>
    public bool IsBuiltIn { get; init; }

    /// <summary>The application can run the flow (has a client ID); otherwise sign-in is unavailable.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);

    public OAuthResource? FindResource(MailProtocol protocol) =>
        Resources.FirstOrDefault(r => r.Protocols.Contains(protocol));
}
