namespace MailMonitor.Authentication.Google;

/// <summary>
/// Fixed Google identity facts (docs/authentication/google.md §1, read from the live discovery
/// document on 2026-12-09). Endpoints themselves come from the provider registry; these values are
/// used to recognise Google registrations and to validate responses.
/// </summary>
public static class GoogleOAuthConstants
{
    /// <summary>Issuer used in ID tokens and in the RFC 9207 <c>iss</c> callback parameter.</summary>
    public const string Issuer = "https://accounts.google.com";

    /// <summary>Legacy issuer form Google may still put into ID tokens (OIDC guide).</summary>
    public const string LegacyIssuer = "accounts.google.com";

    /// <summary>Host of the authorization endpoint.</summary>
    public const string AuthorizationHost = "accounts.google.com";

    /// <summary>Host of the token and revocation endpoints.</summary>
    public const string TokenHost = "oauth2.googleapis.com";

    /// <summary>
    /// Full-mailbox scope required by Gmail IMAP/POP XOAUTH2. Never requested in standard mode
    /// (Instructions.MD §7.2, ADR 0007).
    /// </summary>
    public const string FullMailScope = "https://mail.google.com/";

    /// <summary>Identity scopes added to every authorization request to bind the account by ID-token <c>sub</c>.</summary>
    public static IReadOnlyList<string> IdentityScopes { get; } = ["openid", "email"];

    /// <summary>Name of the <see cref="System.Net.Http.IHttpClientFactory"/> client used for token, refresh and revocation requests.</summary>
    public const string HttpClientName = "MailMonitor.Authentication.Google";
}
