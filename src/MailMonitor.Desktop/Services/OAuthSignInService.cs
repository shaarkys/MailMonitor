using MailMonitor.Authentication;
using MailMonitor.Authentication.Google;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>Provider family of a registration; decides which sign-in implementation and texts apply.</summary>
internal enum OAuthProviderFamily
{
    Microsoft = 0,
    Google = 1,

    /// <summary>Any other (generic) provider; this build has no sign-in implementation for it.</summary>
    Other = 2,
}

/// <summary>A registration that can serve an IMAP/POP3 sign-in, with everything the UI shows before signing in.</summary>
/// <param name="Registration">The registry entry.</param>
/// <param name="Origin">The layer that supplied it (built-in, release file, developer file, user).</param>
/// <param name="Mode">Standard for application-owned registrations, Advanced for developer and user registrations.</param>
/// <param name="Family">Provider family.</param>
/// <param name="Protocol">The protocol the choice was computed for.</param>
/// <param name="Resource">The resource (token audience) for <paramref name="Protocol"/>.</param>
/// <param name="CanSignIn">A client ID is set and this build implements the provider's sign-in.</param>
/// <param name="RequiresBroadScope">The resource needs full mailbox access (Gmail IMAP/POP, ADR 0007).</param>
/// <param name="AuthorizationHost">Host of the sign-in page (receives the sign-in request).</param>
internal sealed record OAuthChoice(
    OAuthProviderRegistration Registration,
    OAuthRegistrationOrigin Origin,
    OAuthConfigurationMode Mode,
    OAuthProviderFamily Family,
    MailProtocol Protocol,
    OAuthResource Resource,
    bool CanSignIn,
    bool RequiresBroadScope,
    string? AuthorizationHost)
{
    public string DisplayName => DisplayTextSanitizer.CleanSingleLine(Registration.DisplayName, 100);

    /// <summary>"Name (source)" for lists and combo boxes.</summary>
    public string Label => UiCulture.Format(Strings.OAuth_ChoiceLabel, DisplayName, OAuthTexts.Origin(Origin));

    /// <summary>Hosts that receive this resource's access tokens (lower case).</summary>
    public IReadOnlyList<string> TokenRecipientHosts => [.. Resource.AllowedHosts.Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal)];

    public override string ToString() => Label;
}

/// <summary>Interactive OAuth sign-in and sign-out for the account wizard and the accounts window.</summary>
internal interface IOAuthSignInService
{
    /// <summary>False when the build registers no token provider (sign-in cannot run at all).</summary>
    bool IsSignInSupported { get; }

    /// <summary>
    /// Registrations of <paramref name="family"/> that serve <paramref name="protocol"/> (IMAP or POP3), application-owned
    /// ones first. Gmail IMAP/POP needs the full-mailbox scope, so only developer or user registrations (advanced mode) are
    /// returned for it (ADR 0007). Unconfigured entries are included with <see cref="OAuthChoice.CanSignIn"/> false.
    /// </summary>
    IReadOnlyList<OAuthChoice> GetChoices(OAuthProviderFamily family, MailProtocol protocol);

    /// <summary>The choice for an existing account's registration and protocol; null when the registry no longer has it.</summary>
    OAuthChoice? Describe(string registrationId, MailProtocol protocol);

    /// <summary>
    /// Runs the interactive sign-in on the calling (UI) thread. For a broad-scope resource the caller must have shown the
    /// full-mailbox warning and obtained the user's confirmation first.
    /// </summary>
    /// <exception cref="TokenAcquisitionException">Sign-in failed, was cancelled or is not available.</exception>
    Task<OAuthSignInResult> SignInAsync(OAuthChoice choice, AccessMode accessMode, string? loginHint, string? expectedProviderAccountId, CancellationToken cancellationToken);

    /// <summary>Removes the account's cached sign-in and revokes the grant where the provider supports it.</summary>
    Task SignOutAsync(AccountSettings account, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IOAuthSignInService"/>
internal sealed partial class OAuthSignInService : IOAuthSignInService
{
    private readonly OAuthProviderRegistry _registry;
    private readonly IAccessTokenProvider? _tokens;
    private readonly IParentWindowProvider _parentWindow;
    private readonly GoogleBroadScopeConsent? _broadScopeConsent;
    private readonly ILogger<OAuthSignInService> _logger;

    public OAuthSignInService(
        OAuthProviderRegistry registry,
        IEnumerable<IAccessTokenProvider> tokenProviders,
        IParentWindowProvider parentWindow,
        IEnumerable<GoogleBroadScopeConsent> broadScopeConsent,
        ILogger<OAuthSignInService> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(tokenProviders);
        ArgumentNullException.ThrowIfNull(parentWindow);
        ArgumentNullException.ThrowIfNull(broadScopeConsent);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _tokens = tokenProviders.LastOrDefault();
        _parentWindow = parentWindow;
        _broadScopeConsent = broadScopeConsent.LastOrDefault();
        _logger = logger;
    }

    public bool IsSignInSupported => _tokens is not null;

    /// <summary>Family of a registration: MSAL entries are Microsoft; native-app entries on Google's endpoints are Google.</summary>
    public static OAuthProviderFamily FamilyOf(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.ClientKind == OAuthClientKind.Msal)
        {
            return OAuthProviderFamily.Microsoft;
        }

        return registration.ClientKind == OAuthClientKind.NativeAppPkce
            && IsHost(registration.AuthorizationEndpoint, GoogleOAuthConstants.AuthorizationHost)
            && IsHost(registration.TokenEndpoint, GoogleOAuthConstants.TokenHost)
            ? OAuthProviderFamily.Google
            : OAuthProviderFamily.Other;
    }

    /// <summary>Advanced for registrations the user or developer supplied, Standard for application-owned ones.</summary>
    public static OAuthConfigurationMode ModeOf(OAuthRegistrationOrigin origin) =>
        origin is OAuthRegistrationOrigin.DeveloperFile or OAuthRegistrationOrigin.User ? OAuthConfigurationMode.Advanced : OAuthConfigurationMode.Standard;

    public IReadOnlyList<OAuthChoice> GetChoices(OAuthProviderFamily family, MailProtocol protocol)
    {
        if (protocol is not (MailProtocol.Imap or MailProtocol.Pop3))
        {
            // Microsoft Graph and the Gmail API have no provider in this build.
            return [];
        }

        var snapshot = _registry.Snapshot;
        var choices = new List<OAuthChoice>();
        foreach (var registration in snapshot.Registrations)
        {
            if (FamilyOf(registration) != family || CreateChoice(registration, snapshot, protocol) is not { } choice)
            {
                continue;
            }

            if (choice.RequiresBroadScope && choice.Mode != OAuthConfigurationMode.Advanced)
            {
                // Full mailbox access is never requested with an application-owned registration (ADR 0007).
                continue;
            }

            choices.Add(choice);
        }

        return [.. choices.OrderBy(c => c.Mode).ThenBy(c => c.CanSignIn ? 0 : 1)];
    }

    public OAuthChoice? Describe(string registrationId, MailProtocol protocol)
    {
        var snapshot = _registry.Snapshot;
        var registration = string.IsNullOrWhiteSpace(registrationId)
            ? null
            : snapshot.Registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase));
        return registration is null ? null : CreateChoice(registration, snapshot, protocol);
    }

    public async Task<OAuthSignInResult> SignInAsync(
        OAuthChoice choice,
        AccessMode accessMode,
        string? loginHint,
        string? expectedProviderAccountId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (_tokens is null)
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, "No OAuth sign-in is available in this build.");
        }

        // Read on the UI thread: WAM needs the handle of the window that owns the sign-in UI.
        var parent = _parentWindow.GetParentWindowHandle();
        var request = new OAuthSignInRequest(choice.Registration.Id, choice.Protocol, accessMode, loginHint, parent)
        {
            ExpectedProviderAccountId = expectedProviderAccountId,
        };

        IDisposable? acknowledgement = null;
        if (choice.RequiresBroadScope)
        {
            if (_broadScopeConsent is null || choice.Mode != OAuthConfigurationMode.Advanced)
            {
                throw new TokenAcquisitionException(TokenFailureKind.ConsentRequired, "Full mailbox access is only available in advanced mode.");
            }

            // The caller showed the full-mailbox warning and the user confirmed it (ADR 0007); single use, 15 minutes.
            acknowledgement = _broadScopeConsent.Acknowledge(choice.Registration.Id, choice.Resource.Id, choice.Mode);
        }

        LogSignInStarted(_logger, choice.Registration.Id, choice.Protocol, choice.Mode);
        try
        {
            // ConfigureAwait(true): the interactive flow (WAM) must stay on the UI thread.
            var result = await _tokens.SignInInteractiveAsync(request, cancellationToken).ConfigureAwait(true);
            LogSignInSucceeded(_logger, choice.Registration.Id, choice.Protocol);
            return result;
        }
        catch (TokenAcquisitionException ex)
        {
            LogSignInFailed(_logger, choice.Registration.Id, ex.Kind);
            throw;
        }
        finally
        {
            acknowledgement?.Dispose();
        }
    }

    public async Task SignOutAsync(AccountSettings account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (_tokens is null)
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, "No OAuth sign-in is available in this build.");
        }

        await _tokens.SignOutAsync(account, cancellationToken).ConfigureAwait(true);
        LogSignedOut(_logger, account.Id);
    }

    /// <summary>True when another account already uses the provider identity with the same registration.</summary>
    public static bool IsBoundToOtherAccount(IEnumerable<AccountSettings> accounts, string registrationId, string providerAccountId, AccountId? except)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        return accounts.Any(a => a.Id != except
            && a.Authentication.Kind == AuthenticationKind.OAuth2
            && a.Authentication.OAuth is { } oauth
            && string.Equals(oauth.RegistrationId, registrationId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(oauth.ProviderAccountId, providerAccountId, StringComparison.Ordinal));
    }

    private OAuthChoice? CreateChoice(OAuthProviderRegistration registration, OAuthRegistrySnapshot snapshot, MailProtocol protocol)
    {
        if (registration.FindResource(protocol) is not { } resource)
        {
            return null;
        }

        var origin = snapshot.Origins.TryGetValue(registration.Id, out var o) ? o : OAuthRegistrationOrigin.BuiltIn;
        var family = FamilyOf(registration);
        var broad = family == OAuthProviderFamily.Google && GoogleBroadScopeConsent.IsBroad(resource);
        return new OAuthChoice(
            registration,
            origin,
            ModeOf(origin),
            family,
            protocol,
            resource,
            CanSignIn: registration.IsConfigured && _tokens is not null && family != OAuthProviderFamily.Other,
            RequiresBroadScope: broad,
            AuthorizationHost: OAuthRegistrationInspector.GetAuthorizationHost(registration));
    }

    private static bool IsHost(Uri? endpoint, string host) =>
        endpoint is { Scheme: "https" } && string.Equals(endpoint.IdnHost, host, StringComparison.OrdinalIgnoreCase) && endpoint.IsDefaultPort;

    [LoggerMessage(Level = LogLevel.Information, Message = "Interactive sign-in requested for registration {RegistrationId} ({Protocol}, {Mode} mode)")]
    private static partial void LogSignInStarted(ILogger logger, string registrationId, MailProtocol protocol, OAuthConfigurationMode mode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Interactive sign-in for registration {RegistrationId} ({Protocol}) completed")]
    private static partial void LogSignInSucceeded(ILogger logger, string registrationId, MailProtocol protocol);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Interactive sign-in for registration {RegistrationId} failed ({Kind})")]
    private static partial void LogSignInFailed(ILogger logger, string registrationId, TokenFailureKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} signed out from the accounts window")]
    private static partial void LogSignedOut(ILogger logger, AccountId accountId);
}

/// <summary>Localized texts shared by the OAuth parts of the wizard, the accounts window and the advanced settings.</summary>
internal static class OAuthTexts
{
    public static string Origin(OAuthRegistrationOrigin origin) => origin switch
    {
        OAuthRegistrationOrigin.BuiltIn => Strings.OAuth_Origin_BuiltIn,
        OAuthRegistrationOrigin.ReleaseFile => Strings.OAuth_Origin_ReleaseFile,
        OAuthRegistrationOrigin.DeveloperFile => Strings.OAuth_Origin_DeveloperFile,
        _ => Strings.OAuth_Origin_User,
    };

    /// <summary>Localized reason of a failed sign-in or sign-out. Never shows the provider's raw message.</summary>
    public static string Failure(Exception exception, string providerName) => exception switch
    {
        TokenAcquisitionException { Kind: TokenFailureKind.Cancelled } or OperationCanceledException => Strings.OAuth_Error_Cancelled,
        TokenAcquisitionException { Kind: TokenFailureKind.PolicyBlocked } => UiCulture.Format(Strings.OAuth_Error_PolicyBlocked, providerName),
        TokenAcquisitionException { Kind: TokenFailureKind.NotConfigured } => UiCulture.Format(Strings.OAuth_Error_NotConfigured, providerName),
        TokenAcquisitionException { Kind: TokenFailureKind.ConsentRequired } => Strings.OAuth_Error_ConsentRequired,
        TokenAcquisitionException { Kind: TokenFailureKind.InteractionRequired } => Strings.OAuth_Error_InteractionRequired,
        TokenAcquisitionException { Kind: TokenFailureKind.Revoked } => Strings.OAuth_Error_Revoked,
        TokenAcquisitionException { Kind: TokenFailureKind.Network } => Strings.OAuth_Error_Network,
        SecretStoreException => Strings.OAuth_Error_SecretStore,
        _ => Strings.OAuth_Error_Unknown,
    };

    /// <summary>What signing out does for the provider (revocation support differs).</summary>
    public static string SignOutExplanation(OAuthProviderFamily family, OAuthProviderRegistration? registration) => family switch
    {
        OAuthProviderFamily.Microsoft => Strings.OAuth_SignOut_Microsoft,
        OAuthProviderFamily.Google => Strings.OAuth_SignOut_Google,
        _ when registration?.RevocationEndpoint is not null => Strings.OAuth_SignOut_GenericRevocation,
        _ => Strings.OAuth_SignOut_Generic,
    };
}
