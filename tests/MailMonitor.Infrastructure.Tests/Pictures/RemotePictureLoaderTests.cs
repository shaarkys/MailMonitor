using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailMonitor.Core.Messages;
using MailMonitor.Infrastructure.Pictures;
using MailMonitor.Infrastructure.Tests.AccountDiscovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests.Pictures;

public sealed class RemotePictureLoaderTests : IDisposable
{
    private const string Address = "https://p.example/a.png";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private readonly FakeHttpHandler _http = new();
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _http.Dispose();

    private Task<RemotePictureData?> LoadAsync(string address = Address, int maxBytes = 1000, CancellationToken? cancellation = null) =>
        new RemotePictureLoader(new Clients(_http), _time, NullLogger<RemotePictureLoader>.Instance).LoadAsync(new Uri(address), maxBytes, cancellation ?? Ct);

    private void Answer(byte[] data, string type = "image/png", bool withLength = true) =>
        _http.Route(Address, (_, _) =>
        {
            HttpContent content = withLength ? new ByteArrayContent(data) : new StreamContent(new Unseekable(data));
            content.Headers.TryAddWithoutValidation("Content-Type", type);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

    [Fact]
    public async Task The_content_decides_the_type()
    {
        Answer(Png, "text/html");
        var picture = await LoadAsync();
        Assert.Equal("image/png", picture!.MediaType);
        Assert.Equal(Png, picture.Data);

        Answer("<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray());
        Assert.Null(await LoadAsync());
        Answer([]);
        Assert.Null(await LoadAsync());

        Assert.Equal("image/jpeg", RemotePictureLoader.DetectType([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/gif", RemotePictureLoader.DetectType("GIF89a"u8));
        Assert.Equal("image/webp", RemotePictureLoader.DetectType("RIFF1234WEBPVP8 "u8));
        Assert.Null(RemotePictureLoader.DetectType("RIFF1234WAVE"u8));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Too_large_pictures_are_refused(bool withLength)
    {
        Answer([.. Png, .. new byte[200_000]], withLength: withLength);
        Assert.Null(await LoadAsync(maxBytes: 100_000));
        Assert.NotNull(await LoadAsync(maxBytes: 300_000));
    }

    [Fact]
    public async Task Redirects_stay_encrypted_and_are_limited()
    {
        Answer(Png);
        _http.Redirect("https://p.example/1", "http://p.example/2");
        _http.Redirect("https://p.example/2", "/a.png");
        Assert.NotNull(await LoadAsync("https://p.example/1"));
        Assert.All(_http.Requests, r => Assert.Equal("https", r.Scheme));

        foreach (var target in new[] { "https://p.example:8080/a.png", "https://u:p@p.example/a.png", "file:///c:/x.png", "ftp://p.example/a.png" })
        {
            _http.Requests.Clear();
            _http.Redirect("https://p.example/1", target);
            Assert.Null(await LoadAsync("https://p.example/1"));
            Assert.Single(_http.Requests);
        }

        _http.Requests.Clear();
        _http.Redirect("https://p.example/loop", "https://p.example/loop");
        Assert.Null(await LoadAsync("https://p.example/loop"));
        Assert.Equal(6, _http.Requests.Count);
    }

    [Fact]
    public async Task A_slow_server_ends_with_the_time_limit_and_cancelling_throws()
    {
        _http.Hang(Address);
        var slow = LoadAsync();
        await _http.FirstRequestStarted.Task.WaitAsync(Ct);
        _time.Advance(RemotePictureLoader.Timeout);
        Assert.Null(await slow);

        using var cancelled = new CancellationTokenSource();
        var pending = LoadAsync(cancellation: cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void The_client_says_nothing_about_the_application()
    {
        using var services = new ServiceCollection().AddLogging().AddRemotePictures().BuildServiceProvider();
        Assert.NotNull(services.GetRequiredService<IRemotePictureLoader>());
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(RemotePictureLoader.HttpClientName);
        Assert.Equal("Mozilla/5.0", client.DefaultRequestHeaders.UserAgent.ToString());
        Assert.Equal(["Accept", "User-Agent"], client.DefaultRequestHeaders.Select(h => h.Key).Order());

        using var handler = RemotePictureServiceCollectionExtensions.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Credentials);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    /// <summary>The real connection code: neither an address nor a name of this computer is contacted.</summary>
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    public async Task This_computer_is_never_contacted(string host)
    {
        using var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        using var client = new HttpClient(RemotePictureServiceCollectionExtensions.CreateHandler());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri($"https://{host}:{((IPEndPoint)listener.LocalEndpoint).Port}/"), Ct));

        Assert.Contains("no public address", error.Message + error.InnerException?.Message, StringComparison.Ordinal);
        Assert.False(listener.Pending());
    }

    /// <summary>
    /// A certificate names an address for its missing issuer. The operating system would request it itself, so a sender could
    /// reach devices in the local network without any connection of the application.
    /// </summary>
    [Fact]
    public async Task Addresses_in_a_certificate_are_not_requested()
    {
        using var issuer = new TcpListener(IPAddress.Loopback, 0);
        issuer.Start();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var certificate = CertificateWithIssuerAddress($"http://127.0.0.1:{((IPEndPoint)issuer.LocalEndpoint).Port}/{Guid.NewGuid():N}");
        var context = SslStreamCertificateContext.Create(certificate, null, offline: true);
        var serving = Task.Run(
            async () =>
            {
                using var connection = await server.AcceptTcpClientAsync(Ct);
                await using var stream = new SslStream(connection.GetStream());
                await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = context }, Ct);
                    await stream.ReadExactlyAsync(new byte[4096], Ct);
                });
            },
            Ct);
        using var handler = RemotePictureServiceCollectionExtensions.CreateHandler();
        handler.ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(server.LocalEndpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };
        using var client = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("https://p.example/"), Ct));

        Assert.IsType<AuthenticationException>(error.InnerException);
        Assert.False(issuer.Pending());
        await serving;
    }

    private static X509Certificate2 CertificateWithIssuerAddress(string address)
    {
        using var issuerKey = RSA.Create(2048);
        var issuerRequest = new CertificateRequest($"CN=Test {Guid.NewGuid():N}", issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var now = DateTimeOffset.UtcNow;
        using var issuer = issuerRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(5));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=p.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("p.example");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [address]));
        using var signed = request.Create(issuer, now.AddDays(-1), now.AddDays(3), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.15.0.1", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.9.9.9", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("::192.168.1.1", false)]
    [InlineData("64:ff9b::c0a8:101", false)]
    [InlineData("64:ff9b:1::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:c0a8:101::1", false)]
    public void Only_internet_addresses_are_public(string address, bool expected) =>
        Assert.Equal(expected, PublicAddress.IsPublic(IPAddress.Parse(address)));

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Unseekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
