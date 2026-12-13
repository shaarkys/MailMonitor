using MailMonitor.Authentication.Google.Internal;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MailMonitor.Authentication.Google.Tests;

public sealed class ComponentTests
{
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    [Fact]
    public void CanHandle_OnlyGoogleNativeAppRegistrations()
    {
        var client = new Harness().Client;
        var google = Fixtures.Google();

        Assert.True(client.CanHandle(google));
        Assert.True(client.CanHandle(Fixtures.Google("my-google", builtIn: false)));
        Assert.False(client.CanHandle(google with { ClientKind = OAuthClientKind.Msal }));
        Assert.False(client.CanHandle(google with { AuthorizationEndpoint = new Uri("https://auth.example.net/authorize") }));
        Assert.False(client.CanHandle(google with { TokenEndpoint = new Uri("http://oauth2.googleapis.com/token") }));
        Assert.False(client.CanHandle(google with { TokenEndpoint = new Uri("https://oauth2.googleapis.com:8443/token") }));
        Assert.False(client.CanHandle(google with { RevocationEndpoint = new Uri("https://revoke.example.net/") }));
    }

    [Fact]
    public void RefreshTokenReference_IsStablePerRegistrationAndSubject()
    {
        var a = GoogleRefreshTokenStore.GetReference("google", "123");

        Assert.Equal(a, GoogleRefreshTokenStore.GetReference("GOOGLE", "123"));
        Assert.NotEqual(a, GoogleRefreshTokenStore.GetReference("google", "124"));
        Assert.NotEqual(a, GoogleRefreshTokenStore.GetReference("my-google", "123"));
        Assert.True(SecretReference.TryParse(a.Id, out _));
        Assert.DoesNotContain("123", a.Id, StringComparison.Ordinal);
    }

    [Fact]
    public void PkceChallenge_MatchesRfc7636AppendixB()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", PkceGenerator.CreateS256Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
        Assert.NotEqual(PkceGenerator.CreateRandomValue(), PkceGenerator.CreateRandomValue());
    }

    [Theory]
    [InlineData("a=1&a=2")]
    [InlineData("a=%ZZ")]
    public void ParseQuery_RejectsDuplicatesAndBadEncoding(string query) =>
        Assert.Null(LoopbackRedirectListener.ParseQuery(query));

    [Fact]
    public void ParseRequest_RejectsMalformedAndDuplicateHost()
    {
        Assert.Null(LoopbackRedirectListener.ParseRequest("GET / HTTP/2\r\nHost: 127.0.0.1:1"));
        Assert.Null(LoopbackRedirectListener.ParseRequest("GET http://x/ HTTP/1.1\r\nHost: 127.0.0.1:1"));
        Assert.Null(LoopbackRedirectListener.ParseRequest("GET / HTTP/1.1\r\nHost: a\r\nHost: b"));
        Assert.Null(LoopbackRedirectListener.ParseRequest("GET /é HTTP/1.1\r\nHost: a"));
        var ok = LoopbackRedirectListener.ParseRequest("GET /?code=a%2Bb&state=s+t HTTP/1.1\r\nHost: 127.0.0.1:5000\r\nUser-Agent: x");
        Assert.NotNull(ok);
        Assert.Equal("a+b", ok.Query!["code"]);
        Assert.Equal("s t", ok.Query["state"]);
        Assert.Equal("127.0.0.1:5000", ok.Host);
    }

    [Fact]
    public void IdToken_ValidTokenYieldsIdentity()
    {
        var identity = GoogleIdTokenReader.Read(Fixtures.IdToken("n", Fixtures.Now), Fixtures.ClientId, "n", Fixtures.Now, Skew);

        Assert.Equal(Fixtures.Subject, identity.Subject);
        Assert.Equal(Fixtures.Email, identity.Email);
        Assert.True(identity.EmailVerified);
        Assert.DoesNotContain(Fixtures.Email, identity.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void IdToken_LegacyIssuerIsAccepted() =>
        GoogleIdTokenReader.Read(Fixtures.IdToken("n", Fixtures.Now, issuer: "accounts.google.com"), Fixtures.ClientId, "n", Fixtures.Now, Skew);

    public static TheoryData<string> InvalidIdTokens() => new()
    {
        Fixtures.IdToken("n", Fixtures.Now, issuer: "https://evil.example.net"),
        Fixtures.IdToken("n", Fixtures.Now, audience: "other-client"),
        Fixtures.IdToken("n", Fixtures.Now, audience: new[] { "other-client", "third-client" }),
        Fixtures.IdToken("n", Fixtures.Now - TimeSpan.FromHours(2)),
        Fixtures.IdToken("n", Fixtures.Now + TimeSpan.FromHours(1)),
        Fixtures.IdToken("wrong", Fixtures.Now),
        Fixtures.IdToken("n", Fixtures.Now, subject: null),
        "not-a-jwt",
        "a.%%%.c",
        "a.bm90IGpzb24.c",
    };

    [Theory]
    [MemberData(nameof(InvalidIdTokens))]
    public void IdToken_InvalidClaimsAreRejected(string idToken) =>
        Assert.Throws<IdTokenValidationException>(() => GoogleIdTokenReader.Read(idToken, Fixtures.ClientId, "n", Fixtures.Now, Skew));

    [Fact]
    public void TokenResponse_ToStringIsRedacted()
    {
        var response = GoogleTokenClient.ParseTokenResponse(System.Text.Encoding.UTF8.GetBytes(Fixtures.TokenJson("x.y.z")));

        Assert.DoesNotContain(Fixtures.AccessTokenValue, response.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Fixtures.RefreshTokenValue, response.ToString(), StringComparison.Ordinal);
        Assert.Equal(Fixtures.RefreshTokenValue, response.RefreshToken);
    }

    [Theory]
    [InlineData("{\"access_token\":\"a\",\"token_type\":\"mac\",\"expires_in\":10}")]
    [InlineData("{\"access_token\":\"a\",\"token_type\":\"Bearer\"}")]
    [InlineData("{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":-5}")]
    [InlineData("{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":10,\"refresh_token\":5}")]
    [InlineData("[1]")]
    public void TokenResponse_StrictParsingRejectsMalformedBodies(string json) =>
        Assert.Throws<TokenTransportException>(() => GoogleTokenClient.ParseTokenResponse(System.Text.Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void AuthorizationUri_EscapesAllParameters()
    {
        var uri = GoogleOAuthClient.BuildAuthorizationUri(
            new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            "client id&x=1",
            new Uri("http://127.0.0.1:5000/"),
            ["openid", "email"],
            "st",
            "no",
            "ch",
            "user+tag@example.com");

        var p = FakeBrowser.ParseQuery(uri.Query);
        Assert.Equal("client id&x=1", p["client_id"]);
        Assert.Equal("user+tag@example.com", p["login_hint"]);
        Assert.Equal("openid email", p["scope"]);
        Assert.False(p.ContainsKey("x"));
    }

    [Fact]
    public async Task ExternalLauncherBrowser_OpensOnlyHttps()
    {
        var launcher = Substitute.For<IExternalLauncher>();
        launcher.OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(true);
        var browser = new ExternalLauncherBrowserLauncher(launcher);

        Assert.True(await browser.OpenAsync(new Uri("https://accounts.google.com/o/oauth2/v2/auth?x=1"), TestContext.Current.CancellationToken));
        Assert.False(await browser.OpenAsync(new Uri("http://accounts.google.com/"), TestContext.Current.CancellationToken));
        await launcher.Received(1).OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AddGoogleAuthentication_RegistersProviderClient()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ISecretStore>());
        services.AddSingleton(Substitute.For<IExternalLauncher>());
        services.AddGoogleAuthentication(o => o.CallbackPageTitle = "Přihlášení dokončeno");
        services.AddGoogleAuthentication();

        using var provider = services.BuildServiceProvider();
        var clients = provider.GetServices<IOAuthProviderClient>().ToArray();

        var google = Assert.Single(clients);
        Assert.Same(provider.GetRequiredService<GoogleOAuthClient>(), google);
        Assert.Equal("Přihlášení dokončeno", provider.GetRequiredService<GoogleOAuthOptions>().CallbackPageTitle);
        Assert.NotNull(provider.GetRequiredService<GoogleBroadScopeConsent>());
        Assert.IsType<ExternalLauncherBrowserLauncher>(provider.GetRequiredService<IBrowserLauncher>());
        Assert.NotNull(provider.GetRequiredService<IHttpClientFactory>().CreateClient(GoogleOAuthConstants.HttpClientName));
    }

    [Fact]
    public void InvalidOptions_AreRejected() =>
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddGoogleAuthentication(o => o.InteractiveTimeout = TimeSpan.Zero));
}
