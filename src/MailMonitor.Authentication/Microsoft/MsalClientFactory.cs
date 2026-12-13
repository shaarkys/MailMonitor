using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using MsalLogLevel = Microsoft.Identity.Client.LogLevel;

namespace MailMonitor.Authentication.Microsoft;

/// <summary>
/// Creates one MSAL public client application per (client ID, authority) and keeps it for the application lifetime
/// (microsoft.md §4). Configuration:
/// <list type="bullet">
/// <item>Redirect URI <c>http://localhost</c> (system-browser loopback; MSAL picks a free port). On Windows the WAM broker
/// is enabled with <see cref="BrokerOptions.OperatingSystems.Windows"/>; it uses the
/// <c>ms-appx-web://microsoft.aad.brokerplugin/{clientId}</c> redirect URI registered in Entra.</item>
/// <item>The parent window comes from <see cref="IParentWindowProvider"/> (WAM requires one).</item>
/// <item>No embedded web view, no ROPC, no device code, no implicit grant; MSAL uses the authorization code flow with
/// PKCE for public clients.</item>
/// <item>MSAL logging is forwarded at warning level with PII logging disabled.</item>
/// <item>The token cache is attached through <see cref="IMsalTokenCachePersistence"/> before the client is published;
/// when that fails, the client is discarded and creation is retried on the next call.</item>
/// </list>
/// </summary>
public sealed partial class MsalClientFactory : IMsalClientFactory, IDisposable
{
    internal const string LoopbackRedirectUri = "http://localhost";

    private readonly MicrosoftAuthenticationOptions _options;
    private readonly IMsalTokenCachePersistence _persistence;
    private readonly IParentWindowProvider _parentWindow;
    private readonly ILogger<MsalClientFactory> _logger;
    private readonly ConcurrentDictionary<MsalClientKey, IMsalClient> _clients = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MsalClientFactory(
        MicrosoftAuthenticationOptions options,
        IMsalTokenCachePersistence persistence,
        IParentWindowProvider parentWindow,
        ILogger<MsalClientFactory> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(parentWindow);
        ArgumentNullException.ThrowIfNull(logger);
        options.Validate();
        _options = options;
        _persistence = persistence;
        _parentWindow = parentWindow;
        _logger = logger;
    }

    /// <summary>Whether interactive sign-in goes through the Windows WAM broker on this machine.</summary>
    public bool UsesWindowsBroker => _options.UseWindowsBroker && OperatingSystem.IsWindows();

    public async Task<IMsalClient> GetClientAsync(MsalClientKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_clients.TryGetValue(key, out var existing))
        {
            return existing;
        }

        // ConfigureAwait(true): this runs on the interactive path, where WAM must stay on the caller's (UI) thread.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (_clients.TryGetValue(key, out existing))
            {
                return existing;
            }

            var application = BuildApplication(key);
            await _persistence.AttachAsync(application.UserTokenCache, key.ClientId, cancellationToken).ConfigureAwait(true);
            var client = new MsalClient(application, _parentWindow);
            _clients[key] = client;
            var tenant = key.Authority.AbsolutePath.Trim('/');
            LogClientCreated(_logger, tenant, UsesWindowsBroker);
            return client;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    internal IPublicClientApplication BuildApplication(MsalClientKey key)
    {
        var builder = PublicClientApplicationBuilder.Create(key.ClientId)
            .WithAuthority(key.Authority.AbsoluteUri)
            .WithRedirectUri(LoopbackRedirectUri)
            .WithClientName(_options.ApplicationName)
            .WithParentActivityOrWindow(_parentWindow.GetParentWindowHandle)
            .WithLogging(ForwardMsalLog, MsalLogLevel.Warning, enablePiiLogging: false, enableDefaultPlatformLogging: false);

        if (UsesWindowsBroker)
        {
            builder = builder.WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows)
            {
                Title = _options.ApplicationName,
                ListOperatingSystemAccounts = false,
            });
        }

        return builder.Build();
    }

    private void ForwardMsalLog(MsalLogLevel level, string message, bool containsPii)
    {
        // PII logging is disabled; anything flagged as PII is dropped regardless.
        if (containsPii)
        {
            return;
        }

        if (level == MsalLogLevel.Error)
        {
            LogMsalError(_logger, message);
        }
        else
        {
            LogMsalWarning(_logger, message);
        }
    }

    [LoggerMessage(EventId = 4110, Level = LogLevel.Information, Message = "MSAL public client created (tenant {Tenant}, WAM broker: {UsesBroker}).")]
    private static partial void LogClientCreated(ILogger logger, string tenant, bool usesBroker);

    [LoggerMessage(EventId = 4111, Level = LogLevel.Warning, Message = "MSAL: {Message}")]
    private static partial void LogMsalWarning(ILogger logger, string message);

    [LoggerMessage(EventId = 4112, Level = LogLevel.Error, Message = "MSAL: {Message}")]
    private static partial void LogMsalError(ILogger logger, string message);
}

/// <summary><see cref="IMsalClient"/> over a real <see cref="IPublicClientApplication"/>.</summary>
internal sealed class MsalClient : IMsalClient
{
    private readonly IPublicClientApplication _application;
    private readonly IParentWindowProvider _parentWindow;

    public MsalClient(IPublicClientApplication application, IParentWindowProvider parentWindow)
    {
        _application = application;
        _parentWindow = parentWindow;
    }

    public async Task<MsalTokenResult> AcquireTokenSilentAsync(IReadOnlyList<string> scopes, string homeAccountId, CancellationToken cancellationToken)
    {
        var account = await _application.GetAccountAsync(homeAccountId).ConfigureAwait(false)
            ?? throw new MsalUiRequiredException(MsalError.UserNullError, "The account is not in the token cache.");
        var result = await _application.AcquireTokenSilent(scopes, account).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return ToResult(result);
    }

    public async Task<MsalTokenResult> AcquireTokenInteractiveAsync(MsalInteractiveRequest request, CancellationToken cancellationToken)
    {
        // ConfigureAwait(true) throughout: WAM requires interactive calls on the caller's (UI) thread (MsalError.WamUiThread).
        var builder = CreateInteractiveBuilder(request);
        if (!string.IsNullOrWhiteSpace(request.HomeAccountId))
        {
            var account = await _application.GetAccountAsync(request.HomeAccountId).ConfigureAwait(true);
            builder = account is not null ? builder.WithAccount(account) : ApplyLoginHint(builder, request.LoginHint);
        }
        else
        {
            builder = ApplyLoginHint(builder, request.LoginHint);
        }

        var result = await builder.ExecuteAsync(cancellationToken).ConfigureAwait(true);
        return ToResult(result);
    }

    public async Task<bool> RemoveAccountAsync(string homeAccountId, CancellationToken cancellationToken)
    {
        var account = await _application.GetAccountAsync(homeAccountId).ConfigureAwait(false);
        if (account is null)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await _application.RemoveAsync(account).ConfigureAwait(false);
        return true;
    }

    /// <summary>Interactive builder without account selection (separate for tests: builds without network access).</summary>
    internal AcquireTokenInteractiveParameterBuilder CreateInteractiveBuilder(MsalInteractiveRequest request)
    {
        var builder = _application.AcquireTokenInteractive(request.Scopes)
            .WithPrompt(Prompt.SelectAccount)
            .WithUseEmbeddedWebView(false);

        var handle = request.ParentWindowHandle != IntPtr.Zero ? request.ParentWindowHandle : _parentWindow.GetParentWindowHandle();
        if (handle != IntPtr.Zero)
        {
            builder = builder.WithParentActivityOrWindow(handle);
        }

        return builder;
    }

    private static AcquireTokenInteractiveParameterBuilder ApplyLoginHint(AcquireTokenInteractiveParameterBuilder builder, string? loginHint) =>
        string.IsNullOrWhiteSpace(loginHint) ? builder : builder.WithLoginHint(loginHint);

    private static MsalTokenResult ToResult(AuthenticationResult result) => new(
        result.AccessToken,
        result.ExpiresOn,
        result.Scopes?.ToArray() ?? [],
        result.Account?.HomeAccountId?.Identifier,
        result.Account?.Username);
}
