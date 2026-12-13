using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Authentication;

/// <summary>
/// Short-lived bearer token bound to one resource. <see cref="ToString"/> is redacted so the value
/// cannot leak through logging or string interpolation.
/// </summary>
public sealed class AccessToken
{
    public AccessToken(string value, DateTimeOffset expiresOnUtc, string resourceId, IReadOnlyList<string> grantedScopes)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        Value = value;
        ExpiresOnUtc = expiresOnUtc;
        ResourceId = resourceId;
        GrantedScopes = grantedScopes;
    }

    /// <summary>The bearer value. Never log or persist outside the token cache.</summary>
    public string Value { get; }

    public DateTimeOffset ExpiresOnUtc { get; }

    /// <summary><see cref="OAuthResource.Id"/> the token was issued for.</summary>
    public string ResourceId { get; }

    public IReadOnlyList<string> GrantedScopes { get; }

    public override string ToString() => $"AccessToken(resource={ResourceId}, expires={ExpiresOnUtc:O}, value=[REDACTED])";
}

/// <summary>Why a token could not be obtained without user interaction.</summary>
public enum TokenFailureKind
{
    InteractionRequired = 0,
    ConsentRequired = 1,
    PolicyBlocked = 2,
    Revoked = 3,
    NotConfigured = 4,
    Network = 5,
    Cancelled = 6,
    Unknown = 7,
}

public sealed class TokenAcquisitionException : Exception
{
    public TokenAcquisitionException(TokenFailureKind kind, string message, Exception? innerException = null)
        : base(message, innerException) => Kind = kind;

    public TokenAcquisitionException() : this(TokenFailureKind.Unknown, "Token acquisition failed.") { }

    public TokenAcquisitionException(string message) : this(TokenFailureKind.Unknown, message) { }

    public TokenAcquisitionException(string message, Exception innerException) : this(TokenFailureKind.Unknown, message, innerException) { }

    public TokenFailureKind Kind { get; }
}

/// <summary>
/// Supplies access tokens for an account's protocol. Implementations serialize refreshes per
/// account, use silent acquisition first, and require interaction only through
/// <see cref="SignInInteractiveAsync"/> which is invoked from the UI.
/// </summary>
public interface IAccessTokenProvider
{
    /// <summary>Silently obtains a token for the resource that serves <paramref name="account"/>'s protocol.</summary>
    /// <exception cref="TokenAcquisitionException">Interaction or administrator action is required.</exception>
    Task<AccessToken> GetTokenSilentAsync(AccountSettings account, CancellationToken cancellationToken);

    /// <summary>Runs the interactive sign-in and returns the provider account identifier and e-mail.</summary>
    Task<OAuthSignInResult> SignInInteractiveAsync(OAuthSignInRequest request, CancellationToken cancellationToken);

    /// <summary>Removes cached tokens for the account and revokes the grant where the provider supports it.</summary>
    Task SignOutAsync(AccountSettings account, CancellationToken cancellationToken);
}

public sealed record OAuthSignInRequest(
    string RegistrationId,
    MailProtocol Protocol,
    AccessMode AccessMode,
    string? LoginHint,
    nint ParentWindowHandle)
{
    /// <summary>
    /// For re-authentication of an existing account: the <see cref="OAuthAccountSettings.ProviderAccountId"/> the
    /// result must match. When set, a sign-in that returns a different provider identity (the user picked another
    /// account in the provider's picker) is rejected and no token is attached to the existing account. Null for
    /// new accounts; the caller then rejects a returned identity that is already bound to another account.
    /// </summary>
    public string? ExpectedProviderAccountId { get; init; }
}

public sealed record OAuthSignInResult(string ProviderAccountId, string EmailAddress, IReadOnlyList<string> GrantedScopes);
