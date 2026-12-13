using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace MailMonitor.Authentication.Microsoft;

/// <summary>
/// "Sign in with Microsoft" for registrations of kind <see cref="OAuthClientKind.Msal"/> (Outlook.com, Hotmail, Live,
/// MSN and Microsoft 365 mailboxes, e.g. IMAP/POP3 on outlook.office365.com with XOAUTH2).
/// <list type="bullet">
/// <item>Silent acquisition is keyed by the MSAL <c>HomeAccountId</c> stored in
/// <see cref="OAuthAccountSettings.ProviderAccountId"/>; each MailMonitor account binds its own Microsoft account, so
/// several Microsoft accounts can be used side by side.</item>
/// <item>Interactive sign-in uses <c>prompt=select_account</c>, the known account or the e-mail address as login hint,
/// and verifies that the returned account is the expected one.</item>
/// <item>Sign-out removes the account from the MSAL cache. Microsoft has no token revocation endpoint for public
/// clients; the user revokes the consent in the Microsoft account or My Apps portal.</item>
/// </list>
/// </summary>
public sealed partial class MicrosoftOAuthClient : IOAuthProviderClient
{
    private readonly IMsalClientFactory _factory;
    private readonly MicrosoftAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MicrosoftOAuthClient> _logger;

    public MicrosoftOAuthClient(
        IMsalClientFactory factory,
        MicrosoftAuthenticationOptions options,
        TimeProvider timeProvider,
        ILogger<MicrosoftOAuthClient> logger)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _factory = factory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public bool CanHandle(OAuthProviderRegistration registration) =>
        registration is not null && registration.ClientKind == OAuthClientKind.Msal;

    public async Task<AccessToken> GetTokenSilentAsync(
        OAuthProviderRegistration registration,
        OAuthAccountSettings account,
        OAuthTokenRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request);
        var homeAccountId = account.ProviderAccountId;
        if (string.IsNullOrWhiteSpace(homeAccountId))
        {
            throw new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "The account has not been signed in with Microsoft yet.");
        }

        var key = MicrosoftAuthority.CreateKey(registration);
        MsalTokenResult result;
        try
        {
            var client = await _factory.GetClientAsync(key, cancellationToken).ConfigureAwait(false);
            result = await client.AcquireTokenSilentAsync(request.Scopes, homeAccountId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw Fail(ex, request.AccountId.ToString(), request.Resource.Id, interactive: false);
        }

        if (!string.Equals(result.HomeAccountId, homeAccountId, StringComparison.Ordinal))
        {
            LogAccountMismatch(_logger, request.Resource.Id);
            throw new TokenAcquisitionException(TokenFailureKind.InteractionRequired, "Microsoft returned a token for a different account; it is not used. Sign in again.");
        }

        return CreateToken(result, request.Resource);
    }

    public async Task<OAuthSignInResult> SignInInteractiveAsync(
        OAuthProviderRegistration registration,
        OAuthProviderSignInRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(request);
        var key = MicrosoftAuthority.CreateKey(registration);

        using var timeout = new CancellationTokenSource(_options.InteractiveTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        MsalTokenResult result;
        try
        {
            // ConfigureAwait(true) on the whole interactive path: WAM must be invoked on the caller's (UI) thread.
            var client = await _factory.GetClientAsync(key, linked.Token).ConfigureAwait(true);
            result = await client.AcquireTokenInteractiveAsync(
                new MsalInteractiveRequest(request.Scopes, request.LoginHint, request.ExpectedProviderAccountId, request.ParentWindowHandle),
                linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogInteractiveCancelled(_logger, request.Resource.Id, timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested);
            throw new TokenAcquisitionException(
                TokenFailureKind.Cancelled,
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                    ? "The Microsoft sign-in was not completed in time and was cancelled."
                    : "The sign-in was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw Fail(ex, "interactive", request.Resource.Id, interactive: true);
        }

        if (string.IsNullOrWhiteSpace(result.HomeAccountId))
        {
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "Microsoft did not return an account identifier.");
        }

        if (request.ExpectedProviderAccountId is { } expected && !string.Equals(expected, result.HomeAccountId, StringComparison.Ordinal))
        {
            // The picker does not force the account. The other account's cache entry is left alone: it may belong to
            // another configured MailMonitor account (microsoft.md §7.1).
            LogAccountMismatch(_logger, request.Resource.Id);
            throw new TokenAcquisitionException(
                TokenFailureKind.InteractionRequired,
                "You signed in with a different Microsoft account than the one configured for this mailbox. Sign in again and choose the configured account.");
        }

        // Validates the token shape (non-empty value) even though the token itself is not handed out here.
        _ = CreateToken(result, request.Resource);
        LogSignedIn(_logger, request.Resource.Id, result.Scopes.Count);
        return new OAuthSignInResult(result.HomeAccountId, result.Username ?? request.LoginHint ?? string.Empty, result.Scopes);
    }

    public async Task SignOutAsync(OAuthProviderRegistration registration, OAuthAccountSettings account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(account);
        if (string.IsNullOrWhiteSpace(account.ProviderAccountId))
        {
            return;
        }

        var key = MicrosoftAuthority.CreateKey(registration);
        bool removed;
        try
        {
            var client = await _factory.GetClientAsync(key, cancellationToken).ConfigureAwait(false);
            removed = await client.RemoveAccountAsync(account.ProviderAccountId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw Fail(ex, "sign-out", registration.Id, interactive: false);
        }

        LogSignedOut(_logger, removed);
    }

    private static AccessToken CreateToken(MsalTokenResult result, OAuthResource resource)
    {
        if (string.IsNullOrEmpty(result.AccessToken))
        {
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, "Microsoft returned an empty access token.");
        }

        return new AccessToken(result.AccessToken, result.ExpiresOn, resource.Id, result.Scopes ?? []);
    }

    private TokenAcquisitionException Fail(Exception exception, string context, string resourceId, bool interactive)
    {
        var mapped = MicrosoftErrorMapper.Map(exception);
        var code = MicrosoftErrorMapper.ExtractAadstsCode(exception);
        LogFailure(
            _logger,
            context,
            resourceId,
            interactive,
            mapped.Kind,
            exception.GetType().Name,
            (exception as MsalException)?.ErrorCode ?? "-",
            code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-",
            (exception as MsalException)?.CorrelationId ?? "-");
        return mapped;
    }

    [LoggerMessage(EventId = 4120, Level = LogLevel.Warning, Message = "Microsoft token operation ({Context}, resource {ResourceId}, interactive {Interactive}) failed: {Kind} ({ExceptionType}, error {ErrorCode}, AADSTS {Aadsts}, correlation {CorrelationId}).")]
    private static partial void LogFailure(ILogger logger, string context, string resourceId, bool interactive, TokenFailureKind kind, string exceptionType, string errorCode, string aadsts, string correlationId);

    [LoggerMessage(EventId = 4121, Level = LogLevel.Warning, Message = "Microsoft returned a different account than the one bound to the mailbox (resource {ResourceId}); the result was discarded.")]
    private static partial void LogAccountMismatch(ILogger logger, string resourceId);

    [LoggerMessage(EventId = 4122, Level = LogLevel.Information, Message = "Microsoft interactive sign-in cancelled (resource {ResourceId}, timed out {TimedOut}).")]
    private static partial void LogInteractiveCancelled(ILogger logger, string resourceId, bool timedOut);

    [LoggerMessage(EventId = 4123, Level = LogLevel.Information, Message = "Microsoft interactive sign-in completed (resource {ResourceId}, {ScopeCount} scope(s) granted).")]
    private static partial void LogSignedIn(ILogger logger, string resourceId, int scopeCount);

    [LoggerMessage(EventId = 4124, Level = LogLevel.Information, Message = "Microsoft sign-out: cached account removed: {Removed}.")]
    private static partial void LogSignedOut(ILogger logger, bool removed);
}
