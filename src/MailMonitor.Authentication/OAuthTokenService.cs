using System.Collections.Concurrent;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Authentication;

/// <summary>
/// Composite <see cref="IAccessTokenProvider"/>: resolves the account's OAuth registration in the registry, selects the
/// resource by protocol and the scopes by access mode (exactly from the registry, checked by
/// <see cref="OAuthScopePolicy"/>), dispatches to the <see cref="IOAuthProviderClient"/> that handles the registration,
/// and verifies that a returned token belongs to the selected resource (token audience). Token operations of one account
/// are serialized (single flight), so concurrent pollers never refresh the same grant twice; interactive sign-ins are
/// serialized globally because only one provider sign-in UI may be open at a time.
/// </summary>
public sealed partial class OAuthTokenService : IAccessTokenProvider, IDisposable
{
    /// <summary>Documentation reference included in "not configured" messages.</summary>
    public const string DeveloperSetupDocument = "docs/authentication/developer-setup.md";

    private readonly IOAuthProviderRegistry _registry;
    private readonly IReadOnlyList<IOAuthProviderClient> _clients;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OAuthTokenService> _logger;
    private readonly ConcurrentDictionary<AccountId, SemaphoreSlim> _accountGates = new();
    private readonly SemaphoreSlim _interactiveGate = new(1, 1);

    public OAuthTokenService(
        IOAuthProviderRegistry registry,
        IEnumerable<IOAuthProviderClient> clients,
        TimeProvider timeProvider,
        ILogger<OAuthTokenService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _registry = registry;
        _clients = [.. clients];
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<OAuthTokenService>.Instance;
    }

    /// <summary>
    /// The message used when a registration has no client ID. It names both ways to obtain one; it contains no
    /// user data.
    /// </summary>
    public static string NotConfiguredMessage(string displayName) =>
        $"Sign-in with {displayName} is not available in this build because it contains no application registration (client ID). "
        + "Use a release build that ships the application's own registration, or switch the account to Advanced mode with "
        + $"your own client ID (see {DeveloperSetupDocument}).";

    /// <inheritdoc />
    public async Task<AccessToken> GetTokenSilentAsync(AccountSettings account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var oauth = RequireOAuth(account);
        var (registration, resource, client) = Resolve(oauth.RegistrationId, account.Protocol, account.AccessMode);

        if (string.IsNullOrWhiteSpace(oauth.ProviderAccountId))
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.InteractionRequired,
                $"The account has not been signed in with {registration.DisplayName} yet.");
        }

        var request = new OAuthTokenRequest(account.Id, resource, account.AccessMode);
        var gate = _accountGates.GetOrAdd(account.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        AccessToken token;
        try
        {
            token = await client.GetTokenSilentAsync(registration, oauth, request, cancellationToken).ConfigureAwait(false);
        }
        catch (TokenAcquisitionException ex)
        {
            LogSilentFailed(_logger, account.Id, registration.Id, resource.Id, ex.Kind);
            throw;
        }
        finally
        {
            gate.Release();
        }

        EnsureTokenMatches(token, resource);
        LogTokenIssued(_logger, account.Id, registration.Id, resource.Id, token.ExpiresOnUtc);
        return token;
    }

    /// <inheritdoc />
    public async Task<OAuthSignInResult> SignInInteractiveAsync(OAuthSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (registration, resource, client) = Resolve(request.RegistrationId, request.Protocol, request.AccessMode);
        var providerRequest = new OAuthProviderSignInRequest(
            resource,
            request.AccessMode,
            string.IsNullOrWhiteSpace(request.LoginHint) ? null : request.LoginHint.Trim(),
            request.ParentWindowHandle,
            string.IsNullOrWhiteSpace(request.ExpectedProviderAccountId) ? null : request.ExpectedProviderAccountId);

        // ConfigureAwait(true): when another sign-in holds the gate, the wait completes asynchronously and the client
        // must still be called on the caller's (UI) thread, because the Windows broker (WAM) requires it.
        await _interactiveGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        OAuthSignInResult result;
        try
        {
            LogInteractiveStarted(_logger, registration.Id, resource.Id);
            result = await client.SignInInteractiveAsync(registration, providerRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (TokenAcquisitionException ex)
        {
            LogInteractiveFailed(_logger, registration.Id, resource.Id, ex.Kind);
            throw;
        }
        finally
        {
            _interactiveGate.Release();
        }

        if (result is null || string.IsNullOrWhiteSpace(result.ProviderAccountId))
        {
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The sign-in did not return an account identity.");
        }

        if (providerRequest.ExpectedProviderAccountId is { } expected
            && !string.Equals(expected, result.ProviderAccountId, StringComparison.Ordinal))
        {
            // Defence in depth: clients check this themselves; the result is discarded either way.
            throw new TokenAcquisitionException(
                TokenFailureKind.InteractionRequired,
                "You signed in with a different account than the one configured here. Sign in again and choose the configured account.");
        }

        LogInteractiveSucceeded(_logger, registration.Id, resource.Id);
        return result;
    }

    /// <inheritdoc />
    public async Task SignOutAsync(AccountSettings account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.Authentication.Kind != AuthenticationKind.OAuth2 || account.Authentication.OAuth is not { } oauth)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(oauth.ProviderAccountId))
        {
            // Never signed in: nothing is cached for this account.
            return;
        }

        var registration = _registry.Find(oauth.RegistrationId);
        var client = registration is null ? null : _clients.FirstOrDefault(c => c.CanHandle(registration));
        if (registration is null || client is null)
        {
            // Without the registration the client cache cannot be located; report it so the caller can tell the user.
            LogSignOutSkipped(_logger, account.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                "The account's OAuth registration is no longer available, so its cached sign-in could not be removed.");
        }

        var gate = _accountGates.GetOrAdd(account.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await client.SignOutAsync(registration, oauth, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        LogSignedOut(_logger, account.Id, registration.Id);
    }

    public void Dispose()
    {
        _interactiveGate.Dispose();
        foreach (var gate in _accountGates.Values)
        {
            gate.Dispose();
        }

        _accountGates.Clear();
    }

    private static OAuthAccountSettings RequireOAuth(AccountSettings account)
    {
        if (account.Authentication.Kind != AuthenticationKind.OAuth2
            || account.Authentication.OAuth is not { } oauth
            || string.IsNullOrWhiteSpace(oauth.RegistrationId))
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, "The account does not use OAuth sign-in.");
        }

        return oauth;
    }

    private (OAuthProviderRegistration Registration, OAuthResource Resource, IOAuthProviderClient Client) Resolve(
        string registrationId,
        MailProtocol protocol,
        AccessMode accessMode)
    {
        var registration = string.IsNullOrWhiteSpace(registrationId) ? null : _registry.Find(registrationId);
        if (registration is null)
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                "The account's OAuth registration was not found. It may have been removed from the advanced settings or the developer registry file.");
        }

        if (!registration.IsConfigured)
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, NotConfiguredMessage(registration.DisplayName));
        }

        var resource = registration.FindResource(protocol);
        if (resource is null)
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                $"The {registration.DisplayName} registration has no OAuth resource for {protocol}.");
        }

        var scopeProblem = OAuthScopePolicy.Check(resource.Scopes.For(accessMode));
        if (scopeProblem is not null)
        {
            LogScopesRefused(_logger, registration.Id, resource.Id, scopeProblem);
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                $"The {registration.DisplayName} registration requests permissions this application does not use ({scopeProblem}).");
        }

        var client = _clients.FirstOrDefault(c => c.CanHandle(registration));
        if (client is null)
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                $"This build has no sign-in implementation for {registration.DisplayName} ({registration.ClientKind}).");
        }

        return (registration, resource, client);
    }

    private void EnsureTokenMatches(AccessToken token, OAuthResource resource)
    {
        if (token is null)
        {
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The sign-in service returned no token.");
        }

        if (!string.Equals(token.ResourceId, resource.Id, StringComparison.Ordinal))
        {
            LogAudienceMismatch(_logger, resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.Unknown,
                $"The token was issued for a different resource than '{resource.Id}'; it is not used.");
        }

        if (token.ExpiresOnUtc <= _timeProvider.GetUtcNow())
        {
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The sign-in service returned an expired token.");
        }
    }

    [LoggerMessage(EventId = 4000, Level = LogLevel.Debug, Message = "Account {AccountId}: token for {RegistrationId}/{ResourceId} obtained (expires {ExpiresOnUtc:O}).")]
    private static partial void LogTokenIssued(ILogger logger, AccountId accountId, string registrationId, string resourceId, DateTimeOffset expiresOnUtc);

    [LoggerMessage(EventId = 4001, Level = LogLevel.Warning, Message = "Account {AccountId}: silent token acquisition for {RegistrationId}/{ResourceId} failed ({Kind}).")]
    private static partial void LogSilentFailed(ILogger logger, AccountId accountId, string registrationId, string resourceId, TokenFailureKind kind);

    [LoggerMessage(EventId = 4002, Level = LogLevel.Information, Message = "Interactive sign-in started for {RegistrationId}/{ResourceId}.")]
    private static partial void LogInteractiveStarted(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4003, Level = LogLevel.Information, Message = "Interactive sign-in for {RegistrationId}/{ResourceId} succeeded.")]
    private static partial void LogInteractiveSucceeded(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4004, Level = LogLevel.Warning, Message = "Interactive sign-in for {RegistrationId}/{ResourceId} failed ({Kind}).")]
    private static partial void LogInteractiveFailed(ILogger logger, string registrationId, string resourceId, TokenFailureKind kind);

    [LoggerMessage(EventId = 4005, Level = LogLevel.Error, Message = "A token for a different resource than {ResourceId} was returned and discarded.")]
    private static partial void LogAudienceMismatch(ILogger logger, string resourceId);

    [LoggerMessage(EventId = 4006, Level = LogLevel.Warning, Message = "Registration {RegistrationId}/{ResourceId}: scope set refused: {Reason}.")]
    private static partial void LogScopesRefused(ILogger logger, string registrationId, string resourceId, string reason);

    [LoggerMessage(EventId = 4007, Level = LogLevel.Information, Message = "Account {AccountId}: signed out of {RegistrationId}.")]
    private static partial void LogSignedOut(ILogger logger, AccountId accountId, string registrationId);

    [LoggerMessage(EventId = 4008, Level = LogLevel.Warning, Message = "Account {AccountId}: sign-out skipped because the OAuth registration or its client is unavailable.")]
    private static partial void LogSignOutSkipped(ILogger logger, AccountId accountId);
}
