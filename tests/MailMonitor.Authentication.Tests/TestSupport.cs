using System.Collections.Concurrent;
using MailMonitor.Authentication;
using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Authentication.Tests;

internal static class Registrations
{
    public const string MicrosoftClientId = "11111111-2222-3333-4444-555555555555";

    public static OAuthProviderRegistration Microsoft(string? clientId = MicrosoftClientId) => new()
    {
        Id = "microsoft",
        DisplayName = "Microsoft (Outlook.com, Microsoft 365)",
        ClientKind = OAuthClientKind.Msal,
        ClientId = clientId,
        Authority = "https://login.microsoftonline.com/common",
        RedirectUris = [new Uri("http://localhost")],
        Resources =
        [
            Resource("graph", MailProtocol.MicrosoftGraph, "graph.microsoft.com", ["https://graph.microsoft.com/Mail.Read"], ["https://graph.microsoft.com/Mail.ReadWrite"]),
            Resource("outlook-imap", MailProtocol.Imap, "outlook.office365.com", ["https://outlook.office.com/IMAP.AccessAsUser.All"], ["https://outlook.office.com/IMAP.AccessAsUser.All"]),
            Resource("outlook-pop", MailProtocol.Pop3, "outlook.office365.com", ["https://outlook.office.com/POP.AccessAsUser.All"], ["https://outlook.office.com/POP.AccessAsUser.All"]),
        ],
        EmailDomains = ["outlook.com", "hotmail.com", "live.com", "msn.com"],
        IsBuiltIn = true,
    };

    public static OAuthProviderRegistration Pkce(string id = "example-mail") => new()
    {
        Id = id,
        DisplayName = "Example Mail",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = "example-client",
        AuthorizationEndpoint = new Uri("https://auth.example.net/authorize"),
        TokenEndpoint = new Uri("https://auth.example.net/token"),
        RedirectUris = [new Uri("http://127.0.0.1")],
        Resources = [Resource("example-imap", MailProtocol.Imap, "imap.example.net", ["mail.read"], ["mail.read", "mail.modify"])],
    };

    public static OAuthResource Resource(string id, MailProtocol protocol, string host, string[] readOnly, string[] manage) => new()
    {
        Id = id,
        Protocols = [protocol],
        AllowedHosts = [host],
        Scopes = new OAuthScopeSets(readOnly, manage),
    };

    public static AccountSettings Account(
        MailProtocol protocol = MailProtocol.Imap,
        string registrationId = "microsoft",
        string? providerAccountId = "oid-1.tid-1",
        AccessMode accessMode = AccessMode.ReadOnly,
        AccountId? id = null) => new()
    {
        Id = id ?? AccountId.New(),
        DisplayName = "Test",
        Protocol = protocol,
        EmailAddress = "user@example.invalid",
        Server = new ServerEndpoint("outlook.office365.com", protocol == MailProtocol.Pop3 ? 995 : 993, TransportSecurity.ImplicitTls),
        AccessMode = accessMode,
        Authentication = new AuthenticationSettings
        {
            Kind = AuthenticationKind.OAuth2,
            OAuth = new OAuthAccountSettings { RegistrationId = registrationId, ProviderAccountId = providerAccountId },
        },
    };
}

internal sealed class FakeRegistry(params OAuthProviderRegistration[] registrations) : IOAuthProviderRegistry
{
    public IReadOnlyList<OAuthProviderRegistration> Registrations { get; } = registrations;

    public OAuthProviderRegistration? Find(string registrationId) =>
        Registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase));

    public OAuthProviderRegistration? FindByEmailDomain(string emailAddress) => null;
}

/// <summary>Scriptable provider client that records calls and concurrency.</summary>
internal sealed class FakeProviderClient(OAuthClientKind kind) : IOAuthProviderClient
{
    private int _active;

    public ConcurrentQueue<OAuthTokenRequest> SilentRequests { get; } = new();

    public ConcurrentQueue<OAuthProviderSignInRequest> SignInRequests { get; } = new();

    public ConcurrentQueue<OAuthAccountSettings> SignOuts { get; } = new();

    public int MaxConcurrency { get; private set; }

    public Func<OAuthTokenRequest, CancellationToken, Task<AccessToken>>? OnSilent { get; set; }

    public Func<OAuthProviderSignInRequest, Task<OAuthSignInResult>>? OnSignIn { get; set; }

    public bool CanHandle(OAuthProviderRegistration registration) => registration.ClientKind == kind;

    public async Task<AccessToken> GetTokenSilentAsync(OAuthProviderRegistration registration, OAuthAccountSettings account, OAuthTokenRequest request, CancellationToken cancellationToken)
    {
        SilentRequests.Enqueue(request);
        var active = Interlocked.Increment(ref _active);
        lock (this)
        {
            MaxConcurrency = Math.Max(MaxConcurrency, active);
        }

        try
        {
            return OnSilent is null
                ? new AccessToken("token-value", DateTimeOffset.UtcNow.AddHours(1), request.Resource.Id, request.Scopes)
                : await OnSilent(request, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public Task<OAuthSignInResult> SignInInteractiveAsync(OAuthProviderRegistration registration, OAuthProviderSignInRequest request, CancellationToken cancellationToken)
    {
        SignInRequests.Enqueue(request);
        return OnSignIn is null
            ? Task.FromResult(new OAuthSignInResult("oid-1.tid-1", "user@example.invalid", request.Scopes))
            : OnSignIn(request);
    }

    public Task SignOutAsync(OAuthProviderRegistration registration, OAuthAccountSettings account, CancellationToken cancellationToken)
    {
        SignOuts.Enqueue(account);
        return Task.CompletedTask;
    }
}

/// <summary>Scriptable MSAL client.</summary>
internal sealed class FakeMsalClient : IMsalClient
{
    public List<(IReadOnlyList<string> Scopes, string HomeAccountId)> SilentCalls { get; } = [];

    public List<MsalInteractiveRequest> InteractiveCalls { get; } = [];

    public List<string> Removed { get; } = [];

    public Func<CancellationToken, Task<MsalTokenResult>>? OnSilent { get; set; }

    public Func<CancellationToken, Task<MsalTokenResult>>? OnInteractive { get; set; }

    public static MsalTokenResult Result(string homeAccountId = "oid-1.tid-1", string? username = "user@example.invalid", params string[] scopes) =>
        new("msal-token", DateTimeOffset.UtcNow.AddHours(1), scopes, homeAccountId, username);

    public Task<MsalTokenResult> AcquireTokenSilentAsync(IReadOnlyList<string> scopes, string homeAccountId, CancellationToken cancellationToken)
    {
        SilentCalls.Add((scopes, homeAccountId));
        return OnSilent?.Invoke(cancellationToken) ?? Task.FromResult(Result(homeAccountId, scopes: [.. scopes]));
    }

    public Task<MsalTokenResult> AcquireTokenInteractiveAsync(MsalInteractiveRequest request, CancellationToken cancellationToken)
    {
        InteractiveCalls.Add(request);
        return OnInteractive?.Invoke(cancellationToken) ?? Task.FromResult(Result(scopes: [.. request.Scopes]));
    }

    public Task<bool> RemoveAccountAsync(string homeAccountId, CancellationToken cancellationToken)
    {
        Removed.Add(homeAccountId);
        return Task.FromResult(true);
    }
}

internal sealed class FakeMsalClientFactory(IMsalClient client) : IMsalClientFactory
{
    public List<MsalClientKey> Keys { get; } = [];

    public Exception? Failure { get; set; }

    public Task<IMsalClient> GetClientAsync(MsalClientKey key, CancellationToken cancellationToken)
    {
        Keys.Add(key);
        return Failure is null ? Task.FromResult(client) : Task.FromException<IMsalClient>(Failure);
    }
}

/// <summary>Collects formatted log messages so tests can assert that no secrets are logged.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Enqueue(formatter(state, exception));
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mm-auth-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
