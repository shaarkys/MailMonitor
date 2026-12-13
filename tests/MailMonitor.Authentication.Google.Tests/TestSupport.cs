using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Authentication.Google.Tests;

/// <summary>Synthetic fixtures only (reserved example domains, fake client IDs, canary token values).</summary>
internal static class Fixtures
{
    public const string ClientId = "123456789012-fixture.apps.googleusercontent.com";
    public const string ClientSecret = "fixture-desktop-secret-not-confidential";
    public const string Subject = "109876543210987654321";
    public const string Email = "alice.fixture@example.com";
    public const string AuthorizationCode = "CANARY-auth-code-4f1d";
    public const string AccessTokenValue = "CANARY-access-token-9a7c";
    public const string RefreshTokenValue = "CANARY-refresh-token-2b8e";

    public static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    public static OAuthResource GmailApi { get; } = new()
    {
        Id = "gmail-api",
        Protocols = [MailProtocol.GmailApi],
        AllowedHosts = ["gmail.googleapis.com"],
        Scopes = new OAuthScopeSets(
            ["https://www.googleapis.com/auth/gmail.readonly"],
            ["https://www.googleapis.com/auth/gmail.modify"]),
    };

    public static OAuthResource GmailImapPop { get; } = new()
    {
        Id = "gmail-imap-pop",
        Protocols = [MailProtocol.Imap, MailProtocol.Pop3],
        AllowedHosts = ["imap.gmail.com", "pop.gmail.com"],
        Scopes = new OAuthScopeSets(["https://mail.google.com/"], ["https://mail.google.com/"]),
        RequiresBroadScope = true,
    };

    public static OAuthProviderRegistration Google(string id = "google", bool builtIn = true) => new()
    {
        Id = id,
        DisplayName = "Google (Gmail, Google Workspace)",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = ClientId,
        ClientSecret = ClientSecret,
        AuthorizationEndpoint = new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
        TokenEndpoint = new Uri("https://oauth2.googleapis.com/token"),
        RevocationEndpoint = new Uri("https://oauth2.googleapis.com/revoke"),
        RedirectUris = [new Uri("http://127.0.0.1")],
        Resources = [GmailApi, GmailImapPop],
        EmailDomains = ["gmail.com", "googlemail.com"],
        IsBuiltIn = builtIn,
    };

    public static OAuthAccountSettings Account(string? subject = Subject, OAuthConfigurationMode mode = OAuthConfigurationMode.Standard, string registrationId = "google") =>
        new() { RegistrationId = registrationId, Mode = mode, ProviderAccountId = subject };

    public static OAuthTokenRequest TokenRequest(OAuthResource? resource = null, AccessMode mode = AccessMode.ReadOnly) =>
        new(new AccountId(Guid.Parse("11111111-2222-3333-4444-555555555555")), resource ?? GmailApi, mode);

    public static OAuthProviderSignInRequest SignInRequest(OAuthResource? resource = null, AccessMode mode = AccessMode.ReadOnly, string? expectedSubject = null) =>
        new(resource ?? GmailApi, mode, Email, 0, expectedSubject);

    public static string IdToken(
        string nonce,
        DateTimeOffset now,
        string? subject = Subject,
        string issuer = GoogleOAuthConstants.Issuer,
        object? audience = null,
        TimeSpan? lifetime = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["iss"] = issuer,
            ["aud"] = audience ?? ClientId,
            ["azp"] = ClientId,
            ["sub"] = subject,
            ["email"] = Email,
            ["email_verified"] = true,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + (lifetime ?? TimeSpan.FromHours(1))).ToUnixTimeSeconds(),
            ["nonce"] = nonce,
        };
        static string Encode(object value) => System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        return $"{Encode(new { alg = "RS256", kid = "fixture", typ = "JWT" })}.{Encode(payload)}.c2lnbmF0dXJl";
    }

    public static string TokenJson(string? idToken, string scope = "openid https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/gmail.readonly", bool includeRefresh = true, string accessToken = AccessTokenValue)
    {
        var body = new Dictionary<string, object?>
        {
            ["access_token"] = accessToken,
            ["expires_in"] = 3599,
            ["token_type"] = "Bearer",
            ["scope"] = scope,
        };
        if (includeRefresh)
        {
            body["refresh_token"] = RefreshTokenValue;
        }

        if (idToken is not null)
        {
            body["id_token"] = idToken;
        }

        return JsonSerializer.Serialize(body);
    }
}

/// <summary>Recorded outgoing HTTP request (body read eagerly).</summary>
internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Form);

/// <summary>In-process HTTP handler: no network. Each request is answered by <see cref="Responder"/>.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public Func<RecordedRequest, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

    public IEnumerable<RecordedRequest> To(string path) => Requests.Where(r => r.Uri.AbsolutePath == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Content is not null)
        {
            var text = await request.Content.ReadAsStringAsync(cancellationToken);
            foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                form[Uri.UnescapeDataString(parts[0].Replace('+', ' '))] = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
            }
        }

        var recorded = new RecordedRequest(request.Method, request.RequestUri!, form);
        Requests.Enqueue(recorded);
        return Responder(recorded);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> Names { get; } = [];

    public HttpClient CreateClient(string name)
    {
        Names.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}

/// <summary>Secret store fake; can simulate an unavailable OS vault.</summary>
internal sealed class FakeSecretStore : ISecretStore
{
    public ConcurrentDictionary<string, byte[]> Items { get; } = new(StringComparer.Ordinal);

    public bool Unavailable { get; set; }

    public int Writes { get; private set; }

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SecretStoreStatus(Unavailable ? SecretStoreAvailability.Unavailable : SecretStoreAvailability.Available, "fake", null));

    public Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        Throw();
        var reference = SecretReference.New();
        Items[reference.Id] = secret.ToArray();
        Writes++;
        return Task.FromResult(reference);
    }

    public Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        Throw();
        Items[reference.Id] = secret.ToArray();
        Writes++;
        return Task.CompletedTask;
    }

    public Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        Throw();
        return Task.FromResult(Items.TryGetValue(reference.Id, out var value) ? (byte[]?)value.ToArray() : null);
    }

    public Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        Throw();
        Items.TryRemove(reference.Id, out _);
        return Task.CompletedTask;
    }

    public string? Get(string registrationId, string subject) =>
        Items.TryGetValue(GoogleRefreshTokenStore.GetReference(registrationId, subject).Id, out var v) ? Encoding.UTF8.GetString(v) : null;

    private void Throw()
    {
        if (Unavailable)
        {
            throw new SecretStoreException("The fake credential vault is unavailable.");
        }
    }
}

/// <summary>Response the fake browser got from the loopback listener.</summary>
internal sealed record BrowserHit(HttpStatusCode Status, string Body, HttpResponseHeaders Headers);

/// <summary>
/// Plays the system browser: captures the authorization URL and then sends redirect requests to the loopback listener
/// over the real loopback interface, as Google's redirect would.
/// </summary>
internal sealed class FakeBrowser : IBrowserLauncher
{
    private readonly TaskCompletionSource<Uri> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Builds the redirect requests (relative to the redirect URI) from the authorization parameters; empty = never redirect.</summary>
    public Func<IReadOnlyDictionary<string, string>, IReadOnlyList<RedirectStep>> Script { get; set; } =
        p => [new RedirectStep($"?code={Fixtures.AuthorizationCode}&state={Uri.EscapeDataString(p["state"])}&iss={Uri.EscapeDataString(GoogleOAuthConstants.Issuer)}")];

    public bool OpenResult { get; set; } = true;

    public Uri? AuthorizationUri { get; private set; }

    public IReadOnlyDictionary<string, string> Parameters { get; private set; } = new Dictionary<string, string>();

    public ConcurrentQueue<BrowserHit> Hits { get; } = new();

    public Task<Uri> Opened => _opened.Task;

    public Task? Redirects { get; private set; }

    public Task<bool> OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
    {
        AuthorizationUri = authorizationUri;
        Parameters = ParseQuery(authorizationUri.Query);
        _opened.TrySetResult(authorizationUri);
        if (!OpenResult)
        {
            return Task.FromResult(false);
        }

        var steps = Script(Parameters);
        var redirect = new Uri(Parameters["redirect_uri"]);
        Redirects = Task.Run(async () =>
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            foreach (var step in steps)
            {
                using var message = new HttpRequestMessage(step.Method ?? HttpMethod.Get, new Uri(redirect, step.RelativeUri));
                if (step.Host is not null)
                {
                    message.Headers.Host = step.Host;
                }

                using var response = await client.SendAsync(message);
                Hits.Enqueue(new BrowserHit(response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers));
            }
        }, CancellationToken.None);
        return Task.FromResult(true);
    }

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            result[Uri.UnescapeDataString(parts[0])] = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        return result;
    }
}

internal sealed record RedirectStep(string RelativeUri, HttpMethod? Method = null, string? Host = null);

/// <summary>Captures formatted log messages and exception texts for canary checks.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Lines.Enqueue($"{logLevel} {eventId.Id} {formatter(state, exception)} {exception}");
    }

    public string All => string.Join('\n', Lines);
}

/// <summary>Builds a <see cref="GoogleOAuthClient"/> with fakes for every dependency.</summary>
internal sealed class Harness
{
    public Harness(Action<GoogleOAuthOptions>? configure = null)
    {
        Time = new FakeTimeProvider(Fixtures.Now);
        Options = new GoogleOAuthOptions();
        configure?.Invoke(Options);
        Consent = new GoogleBroadScopeConsent(Time);
        Client = new GoogleOAuthClient(
            new FakeHttpClientFactory(Http),
            new GoogleRefreshTokenStore(Secrets),
            Browser,
            Consent,
            Options,
            Time,
            Logger);
    }

    public FakeTimeProvider Time { get; }

    public GoogleOAuthOptions Options { get; }

    public FakeHttpHandler Http { get; } = new();

    public FakeSecretStore Secrets { get; } = new();

    public FakeBrowser Browser { get; } = new();

    public GoogleBroadScopeConsent Consent { get; }

    public CapturingLogger<GoogleOAuthClient> Logger { get; } = new();

    public GoogleOAuthClient Client { get; }

    /// <summary>Answers the token endpoint with a valid response carrying the nonce of the last authorization request.</summary>
    public void RespondWithTokens(string scope = "openid https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/gmail.readonly", string? subject = Fixtures.Subject, bool includeRefresh = true)
    {
        Http.Responder = request => request.Uri.AbsolutePath switch
        {
            "/token" => FakeHttpHandler.Json(
                HttpStatusCode.OK,
                Fixtures.TokenJson(Fixtures.IdToken(Browser.Parameters["nonce"], Time.GetUtcNow(), subject), scope, includeRefresh)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    public async Task StoreRefreshTokenAsync(string registrationId = "google", string subject = Fixtures.Subject) =>
        await new GoogleRefreshTokenStore(Secrets).SaveAsync(registrationId, subject, Fixtures.RefreshTokenValue, CancellationToken.None);
}
