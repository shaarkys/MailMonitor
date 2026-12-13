using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication;

/// <summary>
/// Provider-specific OAuth flow (Microsoft MSAL, Google installed-app, ...). Implementations are registered in DI as
/// <see cref="IOAuthProviderClient"/> and selected by <see cref="OAuthTokenService"/> through <see cref="CanHandle"/>.
/// <para>
/// The composite service has already resolved the registration, checked that it is configured (has a client ID),
/// selected the resource for the account's protocol and the scope set for its access mode (exactly as listed in the
/// registry), and serializes calls per account. Implementations must:
/// </para>
/// <list type="bullet">
/// <item>request exactly <see cref="OAuthTokenRequest.Scopes"/> / <see cref="OAuthProviderSignInRequest.Scopes"/>
/// (plus the identity scopes their flow always adds), never anything broader;</item>
/// <item>return tokens whose <see cref="AccessToken.ResourceId"/> is the requested <see cref="OAuthResource.Id"/>;</item>
/// <item>report every failure as <see cref="TokenAcquisitionException"/> with the matching
/// <see cref="TokenFailureKind"/> and a message without tokens, secrets or full e-mail addresses;</item>
/// <item>never open interactive UI from <see cref="GetTokenSilentAsync"/>;</item>
/// <item>bind the provider identity in <see cref="OAuthSignInResult.ProviderAccountId"/> and reject an interactive
/// result for a different identity when <see cref="OAuthProviderSignInRequest.ExpectedProviderAccountId"/> is set.</item>
/// </list>
/// </summary>
public interface IOAuthProviderClient
{
    /// <summary>Whether this client implements the flow of <paramref name="registration"/> (normally by <see cref="OAuthProviderRegistration.ClientKind"/>).</summary>
    bool CanHandle(OAuthProviderRegistration registration);

    /// <summary>Obtains a token without user interaction for an account that has signed in before.</summary>
    /// <exception cref="TokenAcquisitionException">Interaction, consent or administrator action is required, or acquisition failed.</exception>
    Task<AccessToken> GetTokenSilentAsync(
        OAuthProviderRegistration registration,
        OAuthAccountSettings account,
        OAuthTokenRequest request,
        CancellationToken cancellationToken);

    /// <summary>Runs the interactive sign-in. Only ever called because of a user action.</summary>
    /// <exception cref="TokenAcquisitionException">The sign-in failed, was cancelled or returned another identity.</exception>
    Task<OAuthSignInResult> SignInInteractiveAsync(
        OAuthProviderRegistration registration,
        OAuthProviderSignInRequest request,
        CancellationToken cancellationToken);

    /// <summary>Removes the account's tokens locally and revokes the grant where the provider supports it.</summary>
    Task SignOutAsync(OAuthProviderRegistration registration, OAuthAccountSettings account, CancellationToken cancellationToken);
}

/// <summary>Silent token request prepared by <see cref="OAuthTokenService"/>.</summary>
/// <param name="AccountId">Local account the token is for (log correlation and per-account storage keys).</param>
/// <param name="Resource">Resource (token audience) selected from the registration by the account's protocol.</param>
/// <param name="AccessMode">Least-privilege profile; selects the scope set.</param>
public sealed record OAuthTokenRequest(AccountId AccountId, OAuthResource Resource, AccessMode AccessMode)
{
    /// <summary>The resource's scope set for <see cref="AccessMode"/>, exactly as listed in the registry.</summary>
    public IReadOnlyList<string> Scopes => Resource.Scopes.For(AccessMode);
}

/// <summary>Interactive sign-in request prepared by <see cref="OAuthTokenService"/>.</summary>
/// <param name="Resource">Resource (token audience) selected from the registration by the requested protocol.</param>
/// <param name="AccessMode">Least-privilege profile; selects the scope set.</param>
/// <param name="LoginHint">E-mail address or user name to pre-select in the provider's account picker (may be null).</param>
/// <param name="ParentWindowHandle">Native parent window (HWND on Windows) or zero when unknown.</param>
/// <param name="ExpectedProviderAccountId">Identity the result must match (re-authentication), or null for a new account.</param>
public sealed record OAuthProviderSignInRequest(
    OAuthResource Resource,
    AccessMode AccessMode,
    string? LoginHint,
    nint ParentWindowHandle,
    string? ExpectedProviderAccountId)
{
    /// <summary>The resource's scope set for <see cref="AccessMode"/>, exactly as listed in the registry.</summary>
    public IReadOnlyList<string> Scopes => Resource.Scopes.For(AccessMode);
}
