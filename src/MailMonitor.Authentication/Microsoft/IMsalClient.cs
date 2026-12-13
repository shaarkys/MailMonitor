namespace MailMonitor.Authentication.Microsoft;

/// <summary>
/// Thin abstraction over one MSAL <c>IPublicClientApplication</c> so that the sign-in logic can be tested without
/// MSAL, the network or an identity provider. Implementations throw the original MSAL exceptions
/// (<c>MsalUiRequiredException</c>, <c>MsalServiceException</c>, <c>MsalClientException</c>); the caller maps them.
/// </summary>
public interface IMsalClient
{
    /// <summary>
    /// Silent acquisition for the cached account <paramref name="homeAccountId"/>. Throws
    /// <c>MsalUiRequiredException</c> (error code <c>user_null</c>) when the account is not in the cache.
    /// </summary>
    Task<MsalTokenResult> AcquireTokenSilentAsync(IReadOnlyList<string> scopes, string homeAccountId, CancellationToken cancellationToken);

    /// <summary>Interactive acquisition (WAM broker on Windows, system browser elsewhere). Never an embedded web view.</summary>
    Task<MsalTokenResult> AcquireTokenInteractiveAsync(MsalInteractiveRequest request, CancellationToken cancellationToken);

    /// <summary>Removes the account from the token cache. Returns false when it was not cached.</summary>
    Task<bool> RemoveAccountAsync(string homeAccountId, CancellationToken cancellationToken);
}

/// <summary>Creates (and caches) one <see cref="IMsalClient"/> per <see cref="MsalClientKey"/>.</summary>
public interface IMsalClientFactory
{
    /// <summary>
    /// Returns the client for <paramref name="key"/>. Fails closed with a <c>TokenAcquisitionException</c> when the
    /// OS-protected token cache cannot be used; no unprotected fallback exists.
    /// </summary>
    Task<IMsalClient> GetClientAsync(MsalClientKey key, CancellationToken cancellationToken);
}

/// <param name="Scopes">Resource scopes exactly as in the registry (MSAL adds openid, profile, offline_access).</param>
/// <param name="LoginHint">E-mail address pre-filled in the account picker, or null.</param>
/// <param name="HomeAccountId">Known account for re-authentication (preferred over the login hint), or null.</param>
/// <param name="ParentWindowHandle">Native parent window handle; zero to use the configured <see cref="IParentWindowProvider"/>.</param>
public sealed record MsalInteractiveRequest(
    IReadOnlyList<string> Scopes,
    string? LoginHint,
    string? HomeAccountId,
    nint ParentWindowHandle);

/// <summary>Relevant part of an MSAL <c>AuthenticationResult</c>.</summary>
/// <param name="AccessToken">Bearer value; never logged.</param>
/// <param name="ExpiresOn">Expiry reported by the identity platform.</param>
/// <param name="Scopes">Scopes granted for the token's resource.</param>
/// <param name="HomeAccountId"><c>IAccount.HomeAccountId.Identifier</c> ("{oid}.{tid}").</param>
/// <param name="Username"><c>preferred_username</c> of the signed-in account (display / login hint only).</param>
public sealed record MsalTokenResult(
    string AccessToken,
    DateTimeOffset ExpiresOn,
    IReadOnlyList<string> Scopes,
    string? HomeAccountId,
    string? Username)
{
    public override string ToString() => $"MsalTokenResult(expires={ExpiresOn:O}, value=[REDACTED])";
}
