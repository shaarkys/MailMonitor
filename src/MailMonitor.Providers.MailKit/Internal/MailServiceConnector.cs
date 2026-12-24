using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Security;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Security.Tokens;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Providers.MailKit.Internal;

/// <summary>Everything a provider instance needs to open authenticated connections for one account.</summary>
internal sealed record ProviderContext(
    AccountSettings Account,
    MailKitProviderOptions Options,
    ISecretStore? SecretStore,
    IAccessTokenProvider? TokenProvider,
    IOAuthProviderRegistry? OAuthRegistry,
    TimeProvider Time,
    ILogger Logger);

/// <summary>
/// Opens TLS-protected, authenticated MailKit connections according to the transport policy of
/// imap-pop3.md §2 and §3 and ADR 0016:
/// <list type="bullet">
/// <item><see cref="TransportSecurity.ImplicitTls"/> maps to <see cref="SecureSocketOptions.SslOnConnect"/>,
/// <see cref="TransportSecurity.StartTlsRequired"/> to <see cref="SecureSocketOptions.StartTls"/>; the
/// "when available", <c>Auto</c> and <c>None</c> modes are never used.</item>
/// <item>After connecting, the connection must be secure, encrypted and use TLS 1.2 or 1.3, otherwise it is
/// closed before any credential is sent.</item>
/// <item>Certificates are validated by <see cref="TlsCertificateValidator"/>; revocation is checked online by default.</item>
/// <item>Credentials are read only after TLS is established. Passwords use one explicitly chosen SASL
/// mechanism (or the plain LOGIN / USER+PASS command when the server offers none), never MailKit's
/// mechanism auto-negotiation and never APOP. OAuth tokens pass the token-audience guard first.</item>
/// </list>
/// </summary>
internal static partial class MailServiceConnector
{
    /// <summary>User-facing configuration message when no OAuth token provider is registered.</summary>
    internal const string OAuthNotAvailableMessage = "OAuth sign-in for IMAP/POP3 arrives in a later phase.";

    private static readonly string[] PasswordMechanismPreference = ["SCRAM-SHA-256", "SCRAM-SHA-1", "PLAIN", "LOGIN"];

    /// <summary>
    /// Validates the account's connection settings without any I/O and returns the OAuth resource the
    /// account's tokens must belong to (null for password accounts). Throws a <see cref="ProviderErrorCategory.Configuration"/>
    /// error for anything that would otherwise fail later or send a credential to the wrong host.
    /// </summary>
    public static OAuthResource? ValidateSettings(ProviderContext context, MailProtocol protocol)
    {
        var account = context.Account;
        if (account.Protocol != protocol)
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, $"The account does not use {protocol}.");
        }

        if (account.Server is not { } server || string.IsNullOrWhiteSpace(server.Host)
            || server.Port < ServerEndpoint.MinPort || server.Port > ServerEndpoint.MaxPort)
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The server host or port is missing or invalid.");
        }

        if (server.Security is not (TransportSecurity.ImplicitTls or TransportSecurity.StartTlsRequired))
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The transport security setting is not supported.");
        }

        if (string.IsNullOrWhiteSpace(UserName(account)))
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The account has no user name or e-mail address.");
        }

        switch (account.Authentication.Kind)
        {
            case AuthenticationKind.Password:
            case AuthenticationKind.AppPassword:
                if (account.Authentication.PasswordReference is null)
                {
                    throw new MailProviderException(ProviderErrorCategory.Configuration, "The account has no stored password.");
                }

                return null;

            case AuthenticationKind.OAuth2:
                return ResolveOAuthResource(context, protocol, server.Host);

            default:
                throw new MailProviderException(ProviderErrorCategory.Configuration, "The account has no supported sign-in method.");
        }
    }

    private static readonly TimeSpan SocketTimeoutMargin = TimeSpan.FromSeconds(5);

    /// <summary>Connects and verifies the TLS state. On failure the client is left disconnected.</summary>
    public static async Task ConnectAsync(MailService client, ProviderContext context, CancellationToken cancellationToken)
    {
        var server = context.Account.Server!;
        var options = context.Options;
        var validator = new TlsCertificateValidator(options.AdditionalTrustedRoots, options.CheckCertificateRevocation);

        // SslProtocols.None lets the OS pick TLS 1.2/1.3 and block insecure versions (imap-pop3.md §2.2);
        // the negotiated version is checked below, so an OS that still allows TLS 1.0/1.1 cannot leak credentials.
        client.SslProtocols = SslProtocols.None;
        client.CheckCertificateRevocation = options.CheckCertificateRevocation;
        client.ServerCertificateValidationCallback = validator.Validate;

        // The token below enforces the limit. With the same socket timeout either could fire first, and a socket timeout
        // during the TLS handshake would be reported as a TLS failure.
        client.Timeout = ToMilliseconds(options.ConnectTimeout + SocketTimeoutMargin);

        var socketOptions = server.Security == TransportSecurity.StartTlsRequired
            ? SecureSocketOptions.StartTls
            : SecureSocketOptions.SslOnConnect;

        using var timeout = new CancellationTokenSource(options.ConnectTimeout, context.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await client.ConnectAsync(server.Host, server.Port, socketOptions, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            await CloseQuietlyAsync(client).ConfigureAwait(false);
            throw new MailProviderException(ProviderErrorCategory.Network, "The connection to the server timed out.", ex);
        }
        catch (NotSupportedException ex) when (socketOptions == SecureSocketOptions.StartTls)
        {
            // MailKit refuses StartTls when the server does not offer STARTTLS/STLS (possibly stripped by an
            // attacker). There is deliberately no fallback to an unencrypted connection.
            await CloseQuietlyAsync(client).ConfigureAwait(false);
            LogStartTlsMissing(context.Logger, context.Account.Id);
            throw new MailProviderException(ProviderErrorCategory.TlsFailure, "The server does not offer STARTTLS, which this account requires. The connection was closed without sending credentials.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            await CloseQuietlyAsync(client).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested && validator.Failure is null)
            {
                // MailKit wraps a TLS handshake aborted by the timeout in SslHandshakeException; it is a timeout, not a
                // certificate problem.
                throw new MailProviderException(ProviderErrorCategory.Network, "The connection to the server timed out.", ex);
            }

            var mapped = ProviderErrors.Map(ex, validator.Failure);
            if (mapped.Category == ProviderErrorCategory.TlsFailure)
            {
                LogTlsRejected(context.Logger, context.Account.Id, server.Host, server.Port, validator.Failure ?? "handshake failed");
            }

            throw mapped;
        }

        // Defence in depth, kept although MailKit 5.1.0 already fails StartTls without STARTTLS/STLS and, for IMAP,
        // requires a successful CAPABILITY over TLS before returning (POP3 re-issues CAPA after STLS). Our check does
        // not depend on MailKit internals and also enforces the negotiated TLS version (imap-pop3.md §1, §2.1).
        if (!client.IsSecure || !client.IsEncrypted || client.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13))
        {
            var negotiated = client.SslProtocol;
            await CloseQuietlyAsync(client).ConfigureAwait(false);
            throw new MailProviderException(
                ProviderErrorCategory.TlsFailure,
                $"The connection is not protected by TLS 1.2 or later (negotiated: {negotiated}). It was closed without sending credentials.");
        }

        client.Timeout = ToMilliseconds(options.OperationTimeout);
        if (context.Logger.IsEnabled(LogLevel.Information))
        {
            var cipherSuite = client.SslCipherSuite?.ToString() ?? "unknown";
            LogConnected(context.Logger, context.Account.Id, server.Host, server.Port, server.Security, client.SslProtocol, cipherSuite, validator.TrustedViaAdditionalRoot);
        }
    }

    /// <summary>Authenticates an already TLS-protected connection.</summary>
    public static async Task AuthenticateAsync(MailService client, ProviderContext context, OAuthResource? oauthResource, CancellationToken cancellationToken)
    {
        // Defence in depth: ConnectAsync already guarantees this.
        if (!client.IsConnected || !client.IsSecure || !client.IsEncrypted)
        {
            throw new MailProviderException(ProviderErrorCategory.TlsFailure, "Refusing to send credentials over a connection that is not protected by TLS.");
        }

        var account = context.Account;
        var userName = UserName(account)!;

        // IMAP servers explain policy blocks ("IMAP is disabled", Exchange "BasicAuthBlocked") in [ALERT] responses;
        // MailKit reports those through the Alert event, not in the AuthenticationException.
        var alerts = new List<string>();
        void OnAlert(object? sender, AlertEventArgs e)
        {
            lock (alerts)
            {
                alerts.Add(e.Message);
            }
        }

        var store = client as MailStore;
        if (store is not null)
        {
            store.Alert += OnAlert;
        }

        try
        {
            if (account.Authentication.Kind == AuthenticationKind.OAuth2)
            {
                await AuthenticateWithTokenAsync(client, context, oauthResource!, userName, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AuthenticateWithPasswordAsync(client, context, userName, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (global::MailKit.Security.AuthenticationException ex)
        {
            string[] serverAlerts;
            lock (alerts)
            {
                serverAlerts = [.. alerts];
            }

            var mapped = ProviderErrors.MapAuthentication(ex, serverAlerts);
            LogAuthenticationRejected(context.Logger, account.Id, mapped.Category);
            throw mapped;
        }
        finally
        {
            if (store is not null)
            {
                store.Alert -= OnAlert;
            }
        }

        if (!client.IsAuthenticated)
        {
            throw new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "The server did not confirm the sign-in.");
        }
    }

    /// <summary>Closes a connection without a protocol goodbye (no LOGOUT/QUIT). Never throws.</summary>
    public static async Task CloseQuietlyAsync(MailService client)
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(quit: false, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ProtocolException or ObjectDisposedException or InvalidOperationException or ServiceNotConnectedException)
        {
            // The connection is being discarded; a failure to close it cleanly changes nothing.
        }
    }

    internal static string? UserName(AccountSettings account) =>
        string.IsNullOrWhiteSpace(account.UserName) ? account.EmailAddress : account.UserName;

    private static OAuthResource ResolveOAuthResource(ProviderContext context, MailProtocol protocol, string host)
    {
        if (context.TokenProvider is null)
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, OAuthNotAvailableMessage);
        }

        var registrationId = context.Account.Authentication.OAuth?.RegistrationId;
        var registration = string.IsNullOrWhiteSpace(registrationId) ? null : context.OAuthRegistry?.Find(registrationId);
        var resource = registration?.FindResource(protocol);
        if (resource is null)
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, $"No OAuth registration for {protocol} is configured for this account.");
        }

        if (!TokenAudienceGuard.IsHostAllowed(resource, host))
        {
            LogAudienceViolation(context.Logger, context.Account.Id, resource.Id);
            throw new MailProviderException(
                ProviderErrorCategory.Configuration,
                "The configured server is not an allowed recipient of this account's OAuth tokens; no token is sent to it.",
                new TokenAudienceViolationException(resource.Id, host));
        }

        return resource;
    }

    private static async Task AuthenticateWithTokenAsync(MailService client, ProviderContext context, OAuthResource resource, string userName, CancellationToken cancellationToken)
    {
        var host = context.Account.Server!.Host;
        AccessToken token;
        try
        {
            token = await context.TokenProvider!.GetTokenSilentAsync(context.Account, cancellationToken).ConfigureAwait(false);
        }
        catch (TokenAcquisitionException ex)
        {
            throw ProviderErrors.Map(ex);
        }

        // The token must belong to the resource whose host list was checked, and the host check is repeated
        // immediately before the token leaves the process (oauth-security-checklist T1/T3).
        if (!string.Equals(token.ResourceId, resource.Id, StringComparison.Ordinal))
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The access token was issued for a different resource; it is not sent.");
        }

        try
        {
            TokenAudienceGuard.EnsureHostAllowed(resource, host);
        }
        catch (TokenAudienceViolationException ex)
        {
            throw ProviderErrors.Map(ex);
        }

        if (!ContainsMechanism(client, "XOAUTH2"))
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The server does not offer OAuth (XOAUTH2) sign-in.");
        }

        await client.AuthenticateAsync(new SaslMechanismOAuth2(userName, token.Value), cancellationToken).ConfigureAwait(false);
        LogAuthenticated(context.Logger, context.Account.Id, "XOAUTH2");
    }

    private static async Task AuthenticateWithPasswordAsync(MailService client, ProviderContext context, string userName, CancellationToken cancellationToken)
    {
        if (context.SecretStore is null)
        {
            throw new MailProviderException(ProviderErrorCategory.CredentialStoreUnavailable, "No credential store is available.");
        }

        byte[]? secret;
        try
        {
            secret = await context.SecretStore.ReadAsync(context.Account.Authentication.PasswordReference!.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreException ex)
        {
            throw new MailProviderException(ProviderErrorCategory.CredentialStoreUnavailable, "The credential store is unavailable.", ex);
        }

        if (secret is null || secret.Length == 0)
        {
            throw new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "No password is stored for this account.");
        }

        try
        {
            // MailKit needs the password as a string; the byte buffer from the store is cleared below. The
            // string itself cannot be wiped (documented limitation in docs/security/credential-storage.md).
            var credential = new NetworkCredential(userName, Encoding.UTF8.GetString(secret));
            var mechanism = SelectPasswordMechanism(client, credential);
            if (mechanism is not null)
            {
                await client.AuthenticateAsync(mechanism, cancellationToken).ConfigureAwait(false);
                LogAuthenticated(context.Logger, context.Account.Id, mechanism.MechanismName);
                return;
            }

            if (client is ImapClient imap && imap.Capabilities.Contains(ImapCapability.LoginDisabled))
            {
                throw new MailProviderException(
                    ProviderErrorCategory.PolicyBlocked,
                    "The server does not accept password sign-in for this account (LOGINDISABLED). Use OAuth or ask the provider to enable password access.");
            }

            // No usable SASL mechanism: the plain IMAP LOGIN / POP3 USER+PASS command. Clearing the mechanism
            // list and disabling APOP makes sure MailKit's auto-negotiation cannot try anything else.
            if (client is Pop3Client pop3)
            {
                pop3.Capabilities.Disable(Pop3Capability.Apop);
            }

            client.AuthenticationMechanisms.Clear();
            await client.AuthenticateAsync(Encoding.UTF8, credential, cancellationToken).ConfigureAwait(false);
            LogAuthenticated(context.Logger, context.Account.Id, client is Pop3Client ? "USER/PASS" : "LOGIN");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static SaslMechanism? SelectPasswordMechanism(MailService client, NetworkCredential credential)
    {
        foreach (var name in PasswordMechanismPreference)
        {
            if (!ContainsMechanism(client, name))
            {
                continue;
            }

            return name switch
            {
                "SCRAM-SHA-256" => new SaslMechanismScramSha256(credential),
                "SCRAM-SHA-1" => new SaslMechanismScramSha1(credential),
                "PLAIN" => new SaslMechanismPlain(Encoding.UTF8, credential),
                _ => new SaslMechanismLogin(Encoding.UTF8, credential),
            };
        }

        return null;
    }

    private static bool ContainsMechanism(MailService client, string name) =>
        client.AuthenticationMechanisms.Any(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase));

    private static int ToMilliseconds(TimeSpan value) => (int)Math.Clamp(value.TotalMilliseconds, 1, int.MaxValue);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: connected to {Host}:{Port} ({Security}, {TlsProtocol}, {CipherSuite}, trusted via additional root: {AdditionalRoot}).")]
    private static partial void LogConnected(ILogger logger, AccountId accountId, string host, int port, TransportSecurity security, SslProtocols tlsProtocol, string cipherSuite, bool additionalRoot);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: the server certificate of {Host}:{Port} was rejected: {Reason}")]
    private static partial void LogTlsRejected(ILogger logger, AccountId accountId, string host, int port, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: the server does not offer STARTTLS; the connection was closed before authentication.")]
    private static partial void LogStartTlsMissing(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: authenticated with {Mechanism}.")]
    private static partial void LogAuthenticated(ILogger logger, AccountId accountId, string mechanism);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: the server rejected the sign-in ({Category}).")]
    private static partial void LogAuthenticationRejected(ILogger logger, AccountId accountId, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Error, Message = "Account {AccountId}: the configured server is not an allowed host of OAuth resource {ResourceId}; no token is requested or sent.")]
    private static partial void LogAudienceViolation(ILogger logger, AccountId accountId, string resourceId);
}
