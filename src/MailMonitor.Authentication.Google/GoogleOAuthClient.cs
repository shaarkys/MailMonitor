using System.Collections.Concurrent;
using System.Text;
using MailMonitor.Authentication.Google.Internal;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Authentication.Google;

/// <summary>Result of revoking and deleting a Google grant.</summary>
public enum GoogleSignOutOutcome
{
    /// <summary>Google confirmed the revocation; the local refresh token was deleted.</summary>
    Revoked = 0,

    /// <summary>No refresh token was stored (never signed in, or already removed); nothing was revoked.</summary>
    NoStoredGrant = 1,

    /// <summary>
    /// The revocation request failed (network, endpoint error, no revocation endpoint). The local refresh token was
    /// still deleted; the grant may remain listed in the user's Google account until it expires or is removed there.
    /// </summary>
    RevocationFailed = 2,
}

/// <summary>
/// Google installed-app OAuth client (RFC 8252 / RFC 7636, docs/authentication/google.md): system browser through
/// <see cref="IBrowserLauncher"/>, one-shot 127.0.0.1 loopback redirect on an ephemeral port, <c>state</c>, PKCE S256
/// and OIDC <c>nonce</c>, code exchange and refresh over HTTPS, refresh tokens only in <see cref="ISecretStore"/>
/// (keyed by registration and Google <c>sub</c>, so several Google accounts are independent), access tokens only in
/// memory. The broad scope <c>https://mail.google.com/</c> is refused unless <see cref="GoogleBroadScopeConsent"/>
/// allows it (ADR 0007). Codes, tokens, verifiers, state and e-mail addresses are never logged.
/// </summary>
public sealed partial class GoogleOAuthClient : IOAuthProviderClient
{
    /// <summary>Access tokens are renewed this long before they expire.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly GoogleTokenClient _tokenClient;
    private readonly GoogleRefreshTokenStore _refreshTokens;
    private readonly IBrowserLauncher _browser;
    private readonly GoogleBroadScopeConsent _broadScopeConsent;
    private readonly GoogleOAuthOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GoogleOAuthClient> _logger;
    private readonly ConcurrentDictionary<string, AccessToken> _accessTokens = new(StringComparer.Ordinal);

    public GoogleOAuthClient(
        IHttpClientFactory httpClientFactory,
        GoogleRefreshTokenStore refreshTokens,
        IBrowserLauncher browser,
        GoogleBroadScopeConsent broadScopeConsent,
        GoogleOAuthOptions options,
        TimeProvider timeProvider,
        ILogger<GoogleOAuthClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(refreshTokens);
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(broadScopeConsent);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options.Validate();
        _tokenClient = new GoogleTokenClient(httpClientFactory, options, timeProvider);
        _refreshTokens = refreshTokens;
        _browser = browser;
        _broadScopeConsent = broadScopeConsent;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<GoogleOAuthClient>.Instance;
    }

    /// <summary>
    /// True for native-app registrations whose authorization and token endpoints are Google's (built-in <c>google</c>
    /// entry or an advanced registration with the user's own Google client). Registrations with other endpoints are a
    /// generic OAuth provider and never receive Google handling (google.md §9).
    /// </summary>
    public bool CanHandle(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return registration.ClientKind == OAuthClientKind.NativeAppPkce
            && IsGoogleEndpoint(registration.AuthorizationEndpoint, GoogleOAuthConstants.AuthorizationHost)
            && IsGoogleEndpoint(registration.TokenEndpoint, GoogleOAuthConstants.TokenHost)
            && (registration.RevocationEndpoint is null || IsGoogleEndpoint(registration.RevocationEndpoint, GoogleOAuthConstants.TokenHost));
    }

    /// <inheritdoc />
    public async Task<AccessToken> GetTokenSilentAsync(
        OAuthProviderRegistration registration,
        OAuthAccountSettings account,
        OAuthTokenRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request);
        EnsureUsable(registration);
        var subject = account.ProviderAccountId;
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "The Google account has not been signed in yet.");
        }

        if (GoogleBroadScopeConsent.IsBroad(request.Resource) && account.Mode != OAuthConfigurationMode.Advanced)
        {
            LogBroadScopeRefused(_logger, registration.Id, request.Resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                "Gmail IMAP/POP with Google sign-in needs full mailbox access and is available only in Advanced mode.");
        }

        var scopes = request.Scopes;
        var cacheKey = CacheKey(registration.Id, subject, request.Resource.Id, scopes);
        var now = _timeProvider.GetUtcNow();
        if (_accessTokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresOnUtc - RefreshMargin > now)
        {
            return cached;
        }

        var refreshToken = await _refreshTokens.ReadAsync(registration.Id, subject, cancellationToken).ConfigureAwait(false);
        if (refreshToken is null)
        {
            _accessTokens.TryRemove(cacheKey, out _);
            throw new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "No stored Google sign-in was found for this account. Sign in again.");
        }

        TokenResponse response;
        try
        {
            response = await _tokenClient.RefreshAsync(registration, refreshToken, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthEndpointException ex) when (ex.ErrorCode == "invalid_grant")
        {
            // Revoked, expired (6 months unused, 7-day testing limit, time-based access), password change or token
            // limit: the refresh token is dead. Delete it so nothing retries it (google.md §10).
            _accessTokens.TryRemove(cacheKey, out _);
            LogRefreshRevoked(_logger, registration.Id);
            await DeleteDeadRefreshTokenAsync(registration.Id, subject).ConfigureAwait(false);
            throw new TokenAcquisitionException(TokenFailureKind.Revoked, "Google no longer accepts the stored sign-in (it was revoked or expired). Sign in again.", ex);
        }
        catch (Exception ex) when (ex is OAuthEndpointException or TokenTransportException)
        {
            throw MapTokenEndpointFailure(ex, registration.Id, "refresh");
        }

        var granted = response.GrantedScopes ?? scopes;
        if (!ContainsAll(granted, scopes))
        {
            LogScopesMissing(_logger, registration.Id, request.Resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.ConsentRequired,
                "The Google sign-in does not include the permissions this account needs. Sign in again and allow access to Gmail.");
        }

        if (response.RefreshToken is { } rotated && !string.Equals(rotated, refreshToken, StringComparison.Ordinal))
        {
            await _refreshTokens.SaveAsync(registration.Id, subject, rotated, cancellationToken).ConfigureAwait(false);
        }

        var token = new AccessToken(response.AccessToken, now + response.ExpiresIn, request.Resource.Id, granted);
        _accessTokens[cacheKey] = token;
        LogRefreshed(_logger, registration.Id, request.Resource.Id);
        return token;
    }

    /// <inheritdoc />
    public async Task<OAuthSignInResult> SignInInteractiveAsync(
        OAuthProviderRegistration registration,
        OAuthProviderSignInRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(request);
        EnsureUsable(registration);
        var authorizationEndpoint = GoogleTokenClient.RequireHttps(registration.AuthorizationEndpoint, "authorization");
        EnsureBroadScopeAllowed(registration, request.Resource);

        var resourceScopes = request.Scopes;
        var requestedScopes = GoogleOAuthConstants.IdentityScopes.Concat(resourceScopes).Distinct(StringComparer.Ordinal).ToArray();
        var state = PkceGenerator.CreateRandomValue();
        var nonce = PkceGenerator.CreateRandomValue();
        var verifier = PkceGenerator.CreateRandomValue();

        AuthorizationCallback callback;
        Uri redirectUri;
        using (var listener = StartListener())
        {
            redirectUri = listener.RedirectUri;
            var authorizationUri = BuildAuthorizationUri(
                authorizationEndpoint,
                registration.ClientId!,
                redirectUri,
                requestedScopes,
                state,
                nonce,
                PkceGenerator.CreateS256Challenge(verifier),
                request.LoginHint);

            using var timeout = new CancellationTokenSource(_options.InteractiveTimeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                var waitForCallback = listener.WaitForCallbackAsync(
                    state,
                    new CallbackPageText(_options.CallbackPageTitle, _options.CallbackPageMessage),
                    _options.MaxInvalidCallbackRequests,
                    _options.CallbackReadTimeout,
                    _timeProvider,
                    linked.Token);

                LogInteractiveStarted(_logger, registration.Id, request.Resource.Id);
                bool opened;
                try
                {
                    opened = await _browser.OpenAsync(authorizationUri, linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogBrowserFailed(_logger, ex.GetType().Name);
                    opened = false;
                }

                if (!opened)
                {
                    await linked.CancelAsync().ConfigureAwait(false);
                    await ObserveAsync(waitForCallback).ConfigureAwait(false);
                    throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The system browser could not be opened for the Google sign-in.");
                }

                callback = await waitForCallback.ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                LogInteractiveTimedOut(_logger, registration.Id);
                throw new TokenAcquisitionException(TokenFailureKind.Cancelled, "The Google sign-in was not completed in time.", ex);
            }
            catch (LoopbackCallbackException ex)
            {
                throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The Google sign-in was aborted because unexpected requests reached the sign-in listener.", ex);
            }
        }

        // RFC 9207: a present iss is always compared; a missing iss is rejected when configured (checklist M2).
        if (callback.Issuer is { } issuer ? !string.Equals(issuer, GoogleOAuthConstants.Issuer, StringComparison.Ordinal) : _options.RequireIssuerParameter)
        {
            LogIssuerMismatch(_logger, registration.Id, callback.Issuer is null ? "missing" : "mismatch");
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The sign-in response did not come from Google and was discarded.");
        }

        if (callback.Error is { } error)
        {
            throw MapAuthorizationError(error, registration.Id);
        }

        TokenResponse response;
        try
        {
            response = await _tokenClient.ExchangeCodeAsync(registration, callback.Code!, verifier, redirectUri, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OAuthEndpointException or TokenTransportException)
        {
            throw MapTokenEndpointFailure(ex, registration.Id, "code-exchange");
        }

        // From here on, every rejection only discards the received tokens locally. Never revoke on an error path:
        // Google revokes the whole user x project grant, including another account's valid token (google.md §2.5).
        GoogleIdentity identity;
        try
        {
            identity = GoogleIdTokenReader.Read(response.IdToken, registration.ClientId!, nonce, _timeProvider.GetUtcNow(), _options.ClockSkew);
        }
        catch (IdTokenValidationException ex)
        {
            LogIdTokenRejected(_logger, registration.Id, ex.Message);
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "Google's sign-in response could not be verified and was discarded.", ex);
        }

        if (request.ExpectedProviderAccountId is { } expected && !string.Equals(expected, identity.Subject, StringComparison.Ordinal))
        {
            LogIdentityMismatch(_logger, registration.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.InteractionRequired,
                "You signed in with a different Google account than the one configured here. Sign in again and choose the configured account.");
        }

        var granted = response.GrantedScopes ?? requestedScopes;
        if (!ContainsAll(granted, resourceScopes))
        {
            LogScopesMissing(_logger, registration.Id, request.Resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.ConsentRequired,
                "Google did not grant access to Gmail. Sign in again and leave the Gmail permission selected.");
        }

        if (response.RefreshToken is null)
        {
            throw new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "Google did not return a long-term sign-in. Sign in again.");
        }

        // Fail closed: without the secret store nothing is kept (the SecretStoreException propagates).
        await _refreshTokens.SaveAsync(registration.Id, identity.Subject, response.RefreshToken, cancellationToken).ConfigureAwait(false);

        var token = new AccessToken(response.AccessToken, _timeProvider.GetUtcNow() + response.ExpiresIn, request.Resource.Id, granted);
        _accessTokens[CacheKey(registration.Id, identity.Subject, request.Resource.Id, resourceScopes)] = token;
        LogInteractiveSucceeded(_logger, registration.Id, request.Resource.Id, response.RefreshTokenExpiresIn is not null);
        return new OAuthSignInResult(identity.Subject, identity.Email, granted);
    }

    /// <inheritdoc />
    public async Task SignOutAsync(OAuthProviderRegistration registration, OAuthAccountSettings account, CancellationToken cancellationToken) =>
        await SignOutWithOutcomeAsync(registration, account, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Explicit disconnect: revokes the grant at Google's revocation endpoint (best effort), then deletes the stored
    /// refresh token and cached access tokens. Revocation applies to the whole Google user x project grant, so other
    /// accounts with the same Google identity and registration lose access too; the caller warns before calling.
    /// </summary>
    /// <exception cref="SecretStoreException">The refresh token could not be read or deleted (the grant stays stored).</exception>
    public async Task<GoogleSignOutOutcome> SignOutWithOutcomeAsync(
        OAuthProviderRegistration registration,
        OAuthAccountSettings account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(account);
        var subject = account.ProviderAccountId;
        if (string.IsNullOrWhiteSpace(subject))
        {
            return GoogleSignOutOutcome.NoStoredGrant;
        }

        RemoveCachedTokens(registration.Id, subject);
        var refreshToken = await _refreshTokens.ReadAsync(registration.Id, subject, cancellationToken).ConfigureAwait(false);
        if (refreshToken is null)
        {
            LogSignOut(_logger, registration.Id, GoogleSignOutOutcome.NoStoredGrant);
            return GoogleSignOutOutcome.NoStoredGrant;
        }

        var outcome = GoogleSignOutOutcome.RevocationFailed;
        if (registration.RevocationEndpoint is not null && CanHandle(registration))
        {
            try
            {
                if (await _tokenClient.RevokeAsync(registration, refreshToken, cancellationToken).ConfigureAwait(false))
                {
                    outcome = GoogleSignOutOutcome.Revoked;
                }
            }
            catch (Exception ex) when (ex is OAuthEndpointException or TokenTransportException or TokenAcquisitionException)
            {
                LogRevocationFailed(_logger, registration.Id, ex is OAuthEndpointException endpoint ? endpoint.ErrorCode : ex.GetType().Name);
            }
        }

        await _refreshTokens.DeleteAsync(registration.Id, subject, cancellationToken).ConfigureAwait(false);
        LogSignOut(_logger, registration.Id, outcome);
        return outcome;
    }

    private void EnsureUsable(OAuthProviderRegistration registration)
    {
        if (!CanHandle(registration))
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, "The registration is not a Google sign-in registration.");
        }

        if (!registration.IsConfigured)
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, $"Sign-in with {registration.DisplayName} has no client ID in this build.");
        }
    }

    private void EnsureBroadScopeAllowed(OAuthProviderRegistration registration, OAuthResource resource)
    {
        if (!GoogleBroadScopeConsent.IsBroad(resource))
        {
            return;
        }

        var mode = _broadScopeConsent.TryConsume(registration.Id, resource.Id);
        if (mode != OAuthConfigurationMode.Advanced)
        {
            LogBroadScopeRefused(_logger, registration.Id, resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.ConsentRequired,
                mode is null
                    ? "Gmail IMAP/POP with Google sign-in grants full mailbox access, including permanent deletion. Confirm the warning before signing in."
                    : "Gmail IMAP/POP with Google sign-in is available only in Advanced mode.");
        }
    }

    private LoopbackRedirectListener StartListener()
    {
        try
        {
            return LoopbackRedirectListener.Start(_logger);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            LogListenerFailed(_logger, ex.SocketErrorCode);
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "The sign-in listener could not be started on the loopback interface.", ex);
        }
    }

    internal static Uri BuildAuthorizationUri(
        Uri endpoint,
        string clientId,
        Uri redirectUri,
        IReadOnlyList<string> scopes,
        string state,
        string nonce,
        string codeChallenge,
        string? loginHint)
    {
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId),
            new("redirect_uri", redirectUri.AbsoluteUri),
            new("response_type", "code"),
            new("scope", string.Join(' ', scopes)),
            new("state", state),
            new("nonce", nonce),
            new("code_challenge", codeChallenge),
            new("code_challenge_method", "S256"),

            // A refresh token is needed for background refresh; Google returns one reliably only with offline access
            // and consent (google.md §2.1). select_account lets the user pick among signed-in Google accounts.
            new("access_type", "offline"),
            new("prompt", "select_account consent"),
        };

        if (!string.IsNullOrWhiteSpace(loginHint) && loginHint.Length <= 320)
        {
            parameters.Add(new("login_hint", loginHint));
        }

        var query = new StringBuilder(endpoint.Query.TrimStart('?'));
        foreach (var (name, value) in parameters)
        {
            if (query.Length > 0)
            {
                query.Append('&');
            }

            query.Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return new UriBuilder(endpoint) { Query = query.ToString() }.Uri;
    }

    private static bool IsGoogleEndpoint(Uri? endpoint, string host) =>
        endpoint is { IsAbsoluteUri: true }
        && endpoint.Scheme == Uri.UriSchemeHttps
        && endpoint.IsDefaultPort
        && string.IsNullOrEmpty(endpoint.UserInfo)
        && string.Equals(endpoint.IdnHost, host, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAll(IReadOnlyList<string> granted, IReadOnlyList<string> required) =>
        required.All(r => granted.Contains(r, StringComparer.Ordinal));

    private static string CacheKey(string registrationId, string subject, string resourceId, IReadOnlyList<string> scopes) =>
        string.Join('\n', registrationId.ToLowerInvariant(), subject, resourceId, string.Join(' ', scopes.Order(StringComparer.Ordinal)));

    private void RemoveCachedTokens(string registrationId, string subject)
    {
        var prefix = registrationId.ToLowerInvariant() + "\n" + subject + "\n";
        foreach (var key in _accessTokens.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _accessTokens.TryRemove(key, out _);
            }
        }
    }

    private async Task DeleteDeadRefreshTokenAsync(string registrationId, string subject)
    {
        try
        {
            // Not tied to the caller's token: a cancelled poll must not leave a dead token behind.
            await _refreshTokens.DeleteAsync(registrationId, subject, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SecretStoreException ex)
        {
            LogDeadTokenNotDeleted(_logger, registrationId, ex.GetType().Name);
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or LoopbackCallbackException)
        {
            // The listener was stopped on purpose because the browser did not open.
        }
    }

    private TokenAcquisitionException MapAuthorizationError(string error, string registrationId)
    {
        LogAuthorizationError(_logger, registrationId, GoogleTokenClient.SanitizeErrorCode(error) ?? "invalid");

        // RFC 9207 / checklist M4: the message is generic and never repeats provider-supplied text.
        return error switch
        {
            "access_denied" => new TokenAcquisitionException(TokenFailureKind.Cancelled, "The Google sign-in was cancelled or access was denied."),
            "admin_policy_enforced" or "org_internal" or "client_user_mismatch" => new TokenAcquisitionException(
                TokenFailureKind.PolicyBlocked,
                "The Google account's administrator or the app's audience settings do not allow this sign-in."),
            "consent_required" => new TokenAcquisitionException(TokenFailureKind.ConsentRequired, "Google requires consent for this sign-in."),
            "interaction_required" or "login_required" or "account_selection_required" => new TokenAcquisitionException(
                TokenFailureKind.InteractionRequired,
                "Google requires you to sign in again."),
            "invalid_client" or "unauthorized_client" or "invalid_scope" or "invalid_request" or "unsupported_response_type" or "redirect_uri_mismatch" =>
                new TokenAcquisitionException(TokenFailureKind.NotConfigured, "The Google sign-in registration is not set up correctly (it must be a Desktop app client)."),
            "temporarily_unavailable" or "server_error" => new TokenAcquisitionException(TokenFailureKind.Network, "Google sign-in is temporarily unavailable. Try again later."),
            _ => new TokenAcquisitionException(TokenFailureKind.Unknown, "The Google sign-in did not complete."),
        };
    }

    private TokenAcquisitionException MapTokenEndpointFailure(Exception ex, string registrationId, string operation)
    {
        if (ex is TokenTransportException)
        {
            LogTokenEndpointFailed(_logger, registrationId, operation, "transport");
            return new TokenAcquisitionException(TokenFailureKind.Network, "Google could not be reached. Check the network connection and try again.", ex);
        }

        var code = ((OAuthEndpointException)ex).ErrorCode;
        LogTokenEndpointFailed(_logger, registrationId, operation, code);
        return code switch
        {
            "invalid_grant" => new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "Google rejected the sign-in code. Sign in again.", ex),
            "access_denied" => new TokenAcquisitionException(TokenFailureKind.ConsentRequired, "Google denied access. Sign in again and allow access to Gmail.", ex),
            "admin_policy_enforced" or "org_internal" => new TokenAcquisitionException(
                TokenFailureKind.PolicyBlocked,
                "The Google account's administrator does not allow this app to access Gmail.",
                ex),
            "invalid_client" or "unauthorized_client" or "invalid_scope" or "invalid_request" or "unsupported_grant_type" => new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                "The Google sign-in registration is not set up correctly.",
                ex),
            "temporarily_unavailable" or "server_error" => new TokenAcquisitionException(TokenFailureKind.Network, "Google sign-in is temporarily unavailable. Try again later.", ex),
            _ => new TokenAcquisitionException(TokenFailureKind.Unknown, "Google rejected the token request.", ex),
        };
    }

    [LoggerMessage(EventId = 4410, Level = LogLevel.Information, Message = "Google sign-in for {RegistrationId}/{ResourceId}: browser authorization started.")]
    private static partial void LogInteractiveStarted(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4411, Level = LogLevel.Information, Message = "Google sign-in for {RegistrationId}/{ResourceId} completed (time-limited access: {TimeLimited}).")]
    private static partial void LogInteractiveSucceeded(ILogger logger, string registrationId, string resourceId, bool timeLimited);

    [LoggerMessage(EventId = 4412, Level = LogLevel.Warning, Message = "Google sign-in for {RegistrationId} timed out waiting for the browser.")]
    private static partial void LogInteractiveTimedOut(ILogger logger, string registrationId);

    [LoggerMessage(EventId = 4413, Level = LogLevel.Warning, Message = "The system browser could not be opened for the Google sign-in ({ExceptionType}).")]
    private static partial void LogBrowserFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 4414, Level = LogLevel.Warning, Message = "Google sign-in for {RegistrationId}: authorization response rejected, issuer {Problem}.")]
    private static partial void LogIssuerMismatch(ILogger logger, string registrationId, string problem);

    [LoggerMessage(EventId = 4415, Level = LogLevel.Warning, Message = "Google sign-in for {RegistrationId}: authorization error {Error}.")]
    private static partial void LogAuthorizationError(ILogger logger, string registrationId, string error);

    [LoggerMessage(EventId = 4416, Level = LogLevel.Warning, Message = "Google {Operation} for {RegistrationId} failed: {Error}.")]
    private static partial void LogTokenEndpointFailed(ILogger logger, string registrationId, string operation, string error);

    [LoggerMessage(EventId = 4417, Level = LogLevel.Warning, Message = "Google sign-in for {RegistrationId}: ID token rejected ({Reason}).")]
    private static partial void LogIdTokenRejected(ILogger logger, string registrationId, string reason);

    [LoggerMessage(EventId = 4418, Level = LogLevel.Warning, Message = "Google sign-in for {RegistrationId}: a different Google account was chosen; the result was discarded.")]
    private static partial void LogIdentityMismatch(ILogger logger, string registrationId);

    [LoggerMessage(EventId = 4419, Level = LogLevel.Warning, Message = "Google grant for {RegistrationId}/{ResourceId} lacks the required scopes.")]
    private static partial void LogScopesMissing(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4420, Level = LogLevel.Warning, Message = "Google {RegistrationId}/{ResourceId}: full mailbox scope refused (advanced mode and an explicit acknowledgement are required).")]
    private static partial void LogBroadScopeRefused(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4421, Level = LogLevel.Debug, Message = "Google access token for {RegistrationId}/{ResourceId} refreshed.")]
    private static partial void LogRefreshed(ILogger logger, string registrationId, string resourceId);

    [LoggerMessage(EventId = 4422, Level = LogLevel.Warning, Message = "Google refresh token for {RegistrationId} was rejected (invalid_grant); it is deleted and the account needs a new sign-in.")]
    private static partial void LogRefreshRevoked(ILogger logger, string registrationId);

    [LoggerMessage(EventId = 4423, Level = LogLevel.Error, Message = "The rejected Google refresh token for {RegistrationId} could not be deleted from the secret store ({ExceptionType}).")]
    private static partial void LogDeadTokenNotDeleted(ILogger logger, string registrationId, string exceptionType);

    [LoggerMessage(EventId = 4424, Level = LogLevel.Warning, Message = "Revoking the Google grant for {RegistrationId} failed ({Error}); the local sign-in is removed anyway.")]
    private static partial void LogRevocationFailed(ILogger logger, string registrationId, string error);

    [LoggerMessage(EventId = 4425, Level = LogLevel.Information, Message = "Google sign-out for {RegistrationId}: {Outcome}.")]
    private static partial void LogSignOut(ILogger logger, string registrationId, GoogleSignOutOutcome outcome);

    [LoggerMessage(EventId = 4426, Level = LogLevel.Error, Message = "The Google sign-in listener could not be started ({SocketError}).")]
    private static partial void LogListenerFailed(ILogger logger, System.Net.Sockets.SocketError socketError);
}
