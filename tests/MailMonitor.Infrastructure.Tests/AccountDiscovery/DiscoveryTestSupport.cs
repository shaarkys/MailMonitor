using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Infrastructure.AccountDiscovery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests.AccountDiscovery;

/// <summary>In-memory HTTP handler: routes by absolute URI without query; unknown URIs answer 404. No network.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _routes = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<Uri> Requests { get; } = new();

    public ConcurrentQueue<string> UserAgents { get; } = new();

    public TaskCompletionSource FirstRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Route(string uriWithoutQuery, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        _routes[uriWithoutQuery] = responder;

    public void Xml(string uriWithoutQuery, string xml, string contentType = "text/xml") =>
        Route(uriWithoutQuery, (_, _) => Task.FromResult(XmlResponse(xml, contentType)));

    public void Redirect(string uriWithoutQuery, string location, HttpStatusCode status = HttpStatusCode.Found) =>
        Route(uriWithoutQuery, (_, _) =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        });

    public void Hang(string uriWithoutQuery) =>
        Route(uriWithoutQuery, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });

    public static HttpResponseMessage XmlResponse(string xml, string contentType = "text/xml")
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(xml));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue(uri);
        UserAgents.Enqueue(request.Headers.UserAgent.ToString());
        FirstRequestStarted.TrySetResult();
        var key = uri.GetLeftPart(UriPartial.Path);
        return _routes.TryGetValue(key, out var responder)
            ? responder(request, cancellationToken)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> RequestedNames { get; } = [];

    public HttpClient CreateClient(string name)
    {
        RequestedNames.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}

internal sealed class FakeMxResolver : IMxResolver
{
    public Func<string, CancellationToken, Task<IReadOnlyList<MxHost>>> Resolve { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<MxHost>>([]);

    public ConcurrentQueue<string> Queries { get; } = new();

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Returns(params string[] hosts) =>
        Resolve = (_, _) => Task.FromResult<IReadOnlyList<MxHost>>([.. hosts.Select((h, i) => new MxHost(h, (i + 1) * 10))]);

    public Task<IReadOnlyList<MxHost>> ResolveMxAsync(string asciiDomain, CancellationToken cancellationToken)
    {
        Queries.Enqueue(asciiDomain);
        Started.TrySetResult();
        return Resolve(asciiDomain, cancellationToken);
    }
}

internal sealed class FakeOAuthRegistry(params OAuthProviderRegistration[] registrations) : IOAuthProviderRegistry
{
    public IReadOnlyList<OAuthProviderRegistration> Registrations { get; } = registrations;

    public OAuthProviderRegistration? Find(string registrationId) =>
        Registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase));

    public OAuthProviderRegistration? FindByEmailDomain(string emailAddress)
    {
        var domain = emailAddress[(emailAddress.LastIndexOf('@') + 1)..].ToLowerInvariant();
        return Registrations.FirstOrDefault(r => r.EmailDomains.Contains(domain, StringComparer.OrdinalIgnoreCase));
    }

    public static OAuthProviderRegistration Microsoft(string? clientId = null) => new()
    {
        Id = "microsoft",
        DisplayName = "Microsoft",
        ClientKind = OAuthClientKind.Msal,
        ClientId = clientId,
        IsBuiltIn = true,
        EmailDomains = ["outlook.com", "hotmail.com", "live.com", "msn.com"],
        Resources =
        [
            Resource("graph", MailProtocol.MicrosoftGraph, "graph.microsoft.com"),
            Resource("outlook-imap", MailProtocol.Imap, "outlook.office365.com"),
            Resource("outlook-pop", MailProtocol.Pop3, "outlook.office365.com"),
        ],
    };

    public static OAuthProviderRegistration Google(string? clientId = null) => new()
    {
        Id = "google",
        DisplayName = "Google",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = clientId,
        IsBuiltIn = true,
        EmailDomains = ["gmail.com", "googlemail.com"],
        Resources =
        [
            Resource("gmail-api", MailProtocol.GmailApi, "gmail.googleapis.com"),
            Resource("gmail-imap-pop", MailProtocol.Imap, "imap.gmail.com", broad: true) with { Protocols = [MailProtocol.Imap, MailProtocol.Pop3], AllowedHosts = ["imap.gmail.com", "pop.gmail.com"] },
        ],
    };

    private static OAuthResource Resource(string id, MailProtocol protocol, string host, bool broad = false) => new()
    {
        Id = id,
        Protocols = [protocol],
        AllowedHosts = [host],
        Scopes = new OAuthScopeSets(["read"], ["manage"]),
        RequiresBroadScope = broad,
    };
}

/// <summary>Builds an <see cref="AccountDiscoveryService"/> with fakes and the real embedded presets.</summary>
internal sealed class DiscoveryHarness
{
    public DiscoveryHarness(IOAuthProviderRegistry? registry = null)
    {
        Registry = registry ?? new FakeOAuthRegistry(FakeOAuthRegistry.Microsoft(), FakeOAuthRegistry.Google());
        Factory = new FakeHttpClientFactory(Http);
        Service = new AccountDiscoveryService(Factory, Mx, Presets, Registry, Time, Logger);
    }

    public static ProviderPresetCatalog Presets { get; } = new(new ListLogger<ProviderPresetCatalog>());

    public FakeHttpHandler Http { get; } = new();

    public FakeHttpClientFactory Factory { get; }

    public FakeMxResolver Mx { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public ListLogger<AccountDiscoveryService> Logger { get; } = new();

    public IOAuthProviderRegistry Registry { get; }

    public AccountDiscoveryService Service { get; }
}

internal static class AutoconfigXml
{
    public static string Document(params string[] incomingServers) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <clientConfig version="1.1">
          <emailProvider id="example.com">
            <domain>example.com</domain>
            <displayName>Example</displayName>
            {string.Join("\n", incomingServers)}
          </emailProvider>
        </clientConfig>
        """;

    public static string Server(string type, string host, int port, string socketType, string auth = "password-cleartext", string user = "%EMAILADDRESS%") =>
        $"""
        <incomingServer type="{type}">
          <hostname>{host}</hostname>
          <port>{port}</port>
          <socketType>{socketType}</socketType>
          <authentication>{auth}</authentication>
          <username>{user}</username>
        </incomingServer>
        """;
}

internal static class LoggerExtensions
{
    public static bool Contains(this ListLogger<AccountDiscoveryService> logger, string text) =>
        logger.AllText.Contains(text, StringComparison.OrdinalIgnoreCase);
}
