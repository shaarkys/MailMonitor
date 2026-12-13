using System.Net;
using System.Security.Cryptography;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;

namespace MailMonitor.Authentication.Google.Tests;

public sealed class InteractiveSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HappyPath_RunsPkceLoopbackFlow_StoresRefreshTokenAndReturnsIdentity()
    {
        var h = new Harness();
        h.RespondWithTokens();

        var result = await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);

        Assert.Equal(Fixtures.Subject, result.ProviderAccountId);
        Assert.Equal(Fixtures.Email, result.EmailAddress);
        Assert.Contains("https://www.googleapis.com/auth/gmail.readonly", result.GrantedScopes);

        // Authorization request (RFC 8252 / RFC 7636 / google.md §2.1).
        var p = h.Browser.Parameters;
        Assert.Equal("https", h.Browser.AuthorizationUri!.Scheme);
        Assert.Equal("accounts.google.com", h.Browser.AuthorizationUri.Host);
        Assert.Equal(Fixtures.ClientId, p["client_id"]);
        Assert.Equal("code", p["response_type"]);
        Assert.Equal("S256", p["code_challenge_method"]);
        Assert.Equal("offline", p["access_type"]);
        Assert.Equal(Fixtures.Email, p["login_hint"]);
        Assert.Equal(["openid", "email", "https://www.googleapis.com/auth/gmail.readonly"], p["scope"].Split(' '));
        Assert.DoesNotContain("include_granted_scopes", p.Keys);
        Assert.True(p["state"].Length >= 43);
        Assert.True(p["nonce"].Length >= 43);
        Assert.NotEqual(p["state"], p["nonce"]);
        var redirect = new Uri(p["redirect_uri"]);
        Assert.Equal("http", redirect.Scheme);
        Assert.Equal("127.0.0.1", redirect.Host);
        Assert.Equal("/", redirect.AbsolutePath);
        Assert.NotEqual(0, redirect.Port);

        // Token request: code, PKCE verifier matching the challenge, identical redirect URI, desktop client secret.
        var tokenRequest = Assert.Single(h.Http.To("/token"));
        Assert.Equal("authorization_code", tokenRequest.Form["grant_type"]);
        Assert.Equal(Fixtures.AuthorizationCode, tokenRequest.Form["code"]);
        Assert.Equal(p["redirect_uri"], tokenRequest.Form["redirect_uri"]);
        Assert.Equal(Fixtures.ClientId, tokenRequest.Form["client_id"]);
        Assert.Equal(Fixtures.ClientSecret, tokenRequest.Form["client_secret"]);
        var verifier = tokenRequest.Form["code_verifier"];
        Assert.InRange(verifier.Length, 43, 128);
        var expectedChallenge = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal(expectedChallenge, p["code_challenge"]);

        // Refresh token only in the secret store, under the per-grant reference.
        Assert.Equal(Fixtures.RefreshTokenValue, h.Secrets.Get("google", Fixtures.Subject));

        // Browser got the static completion page: no code, no external resources, strict CSP.
        await h.Browser.Redirects!;
        var hit = Assert.Single(h.Browser.Hits);
        Assert.Equal(HttpStatusCode.OK, hit.Status);
        Assert.DoesNotContain(Fixtures.AuthorizationCode, hit.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("http", hit.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'none'", string.Join(';', hit.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains("no-store", hit.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HappyPath_AccessTokenIsCachedForSilentUse()
    {
        var h = new Harness();
        h.RespondWithTokens();
        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);

        var token = await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);

        Assert.Equal(Fixtures.AccessTokenValue, token.Value);
        Assert.Equal("gmail-api", token.ResourceId);
        Assert.Single(h.Http.Requests); // Only the code exchange; no refresh needed.
    }

    [Fact]
    public async Task ManageMode_RequestsModifyScopeOnly()
    {
        var h = new Harness();
        h.RespondWithTokens(scope: "openid https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/gmail.modify");

        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(mode: AccessMode.Manage), Ct);

        Assert.Equal(["openid", "email", "https://www.googleapis.com/auth/gmail.modify"], h.Browser.Parameters["scope"].Split(' '));
        Assert.DoesNotContain("mail.google.com", h.Browser.AuthorizationUri!.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StateMismatch_IsRejectedWithoutTokenRequest_AndDoesNotConsumeThePendingFlow()
    {
        var h = new Harness();
        h.RespondWithTokens();
        h.Browser.Script = p =>
        [
            new RedirectStep($"?code=ATTACKER-code&state=forged-state-value"),
            new RedirectStep($"?code={Fixtures.AuthorizationCode}&state={Uri.EscapeDataString(p["state"])}"),
        ];

        var result = await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);
        await h.Browser.Redirects!;

        var hits = h.Browser.Hits.ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, hits[0].Status);
        Assert.Equal(HttpStatusCode.OK, hits[1].Status);
        var tokenRequest = Assert.Single(h.Http.To("/token"));
        Assert.Equal(Fixtures.AuthorizationCode, tokenRequest.Form["code"]);
        Assert.Equal(Fixtures.Subject, result.ProviderAccountId);
    }

    [Fact]
    public async Task OnlyForgedStates_AbortAfterLimit_WithoutTokenRequest()
    {
        var h = new Harness(o => o.MaxInvalidCallbackRequests = 3);
        h.Browser.Script = _ => Enumerable.Range(0, 3).Select(i => new RedirectStep($"?code=x{i}&state=forged{i}")).ToArray();

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
        Assert.Empty(h.Http.Requests);
        Assert.Empty(h.Secrets.Items);
    }

    [Fact]
    public async Task WrongPathMethodHostAndMissingState_AreRejected_ThenValidCallbackSucceeds()
    {
        var h = new Harness();
        h.RespondWithTokens();
        h.Browser.Script = p =>
        {
            var good = $"?code={Fixtures.AuthorizationCode}&state={Uri.EscapeDataString(p["state"])}";
            return
            [
                new RedirectStep("/favicon.ico"),
                new RedirectStep("/other" + good),
                new RedirectStep(good, HttpMethod.Post),
                new RedirectStep(good, Host: "attacker.example.net"),
                new RedirectStep($"?code={Fixtures.AuthorizationCode}"),
                new RedirectStep($"?state={Uri.EscapeDataString(p["state"])}&state=duplicate&code=c"),
                new RedirectStep(good),
            ];
        };

        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);
        await h.Browser.Redirects!;

        Assert.Equal(
            [HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.OK],
            h.Browser.Hits.Select(x => x.Status).ToArray());
        Assert.Single(h.Http.To("/token"));
    }

    [Theory]
    [InlineData("access_denied", TokenFailureKind.Cancelled)]
    [InlineData("admin_policy_enforced", TokenFailureKind.PolicyBlocked)]
    [InlineData("org_internal", TokenFailureKind.PolicyBlocked)]
    [InlineData("invalid_scope", TokenFailureKind.NotConfigured)]
    [InlineData("server_error", TokenFailureKind.Network)]
    [InlineData("something_new", TokenFailureKind.Unknown)]
    public async Task AuthorizationErrorCallback_IsMapped_AndNoTokenRequestIsMade(string error, TokenFailureKind expected)
    {
        var h = new Harness();
        h.Browser.Script = p => [new RedirectStep($"?error={error}&error_description=%3Cscript%3E&state={Uri.EscapeDataString(p["state"])}&iss={Uri.EscapeDataString(GoogleOAuthConstants.Issuer)}")];

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(expected, ex.Kind);
        Assert.DoesNotContain("script", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\",\"error_description\":\"Bad Request\"}", TokenFailureKind.InteractionRequired)]
    [InlineData(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_client\"}", TokenFailureKind.NotConfigured)]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"admin_policy_enforced\"}", TokenFailureKind.PolicyBlocked)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"access_denied\"}", TokenFailureKind.ConsentRequired)]
    [InlineData(HttpStatusCode.BadGateway, "<html>proxy</html>", TokenFailureKind.Network)]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":1}", TokenFailureKind.Network)]
    [InlineData(HttpStatusCode.OK, "not json", TokenFailureKind.Network)]
    [InlineData(HttpStatusCode.Found, "", TokenFailureKind.Network)]
    public async Task TokenEndpointErrors_AreMapped_AndNothingIsStored(HttpStatusCode status, string body, TokenFailureKind expected)
    {
        var h = new Harness();
        h.Http.Responder = _ => FakeHttpHandler.Json(status, body);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(expected, ex.Kind);
        Assert.Empty(h.Secrets.Items);
    }

    [Fact]
    public async Task NetworkFailure_IsMappedToNetwork()
    {
        var h = new Harness();
        h.Http.Responder = _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "fake DNS failure");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Network, ex.Kind);
    }

    [Fact]
    public async Task OversizedTokenResponse_IsRejected()
    {
        var h = new Harness(o => o.MaxResponseBytes = 2048);
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.OK, "{\"access_token\":\"" + new string('a', 4096) + "\"}");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Network, ex.Kind);
    }

    [Fact]
    public async Task Timeout_WhenBrowserNeverRedirects_IsReportedAsCancelled()
    {
        var h = new Harness();
        h.Browser.Script = _ => [];

        var signIn = h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);
        await h.Browser.Opened.WaitAsync(Ct);
        h.Time.Advance(h.Options.InteractiveTimeout + TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => signIn);
        Assert.Equal(TokenFailureKind.Cancelled, ex.Kind);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task CallerCancellation_StopsTheFlow()
    {
        var h = new Harness();
        h.Browser.Script = _ => [];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var signIn = h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), cts.Token);
        await h.Browser.Opened.WaitAsync(Ct);
        var redirect = new Uri(h.Browser.Parameters["redirect_uri"]);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);

        // The loopback port is closed once the flow ends (checklist R3).
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(redirect, Ct));
    }

    [Fact]
    public async Task BrowserCannotBeOpened_FailsWithoutWaiting()
    {
        var h = new Harness();
        h.Browser.OpenResult = false;

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
    }

    [Fact]
    public async Task IssuerMismatch_IsRejectedBeforeTokenRequest()
    {
        var h = new Harness();
        h.Browser.Script = p => [new RedirectStep($"?code=c&state={Uri.EscapeDataString(p["state"])}&iss=https%3A%2F%2Fevil.example.net")];

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task MissingIssuer_IsAcceptedByDefault_AndRejectedWhenRequired()
    {
        var lenient = new Harness();
        lenient.RespondWithTokens();
        lenient.Browser.Script = p => [new RedirectStep($"?code={Fixtures.AuthorizationCode}&state={Uri.EscapeDataString(p["state"])}")];
        await lenient.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);

        var strict = new Harness(o => o.RequireIssuerParameter = true);
        strict.Browser.Script = lenient.Browser.Script;
        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => strict.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));
        Assert.Empty(strict.Http.Requests);
        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
    }

    [Fact]
    public async Task NonceMismatch_DiscardsTokens()
    {
        var h = new Harness();
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.OK, Fixtures.TokenJson(Fixtures.IdToken("other-nonce", h.Time.GetUtcNow())));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
        Assert.Empty(h.Secrets.Items);
        Assert.Empty(h.Http.To("/revoke"));
    }

    [Fact]
    public async Task MissingIdToken_DiscardsTokens()
    {
        var h = new Harness();
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.OK, Fixtures.TokenJson(idToken: null));

        await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Empty(h.Secrets.Items);
    }

    [Fact]
    public async Task DifferentGoogleAccount_IsRejected_WithoutStoringOrRevoking()
    {
        var h = new Harness();
        h.RespondWithTokens(subject: "999999999999999999999");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(expectedSubject: Fixtures.Subject), Ct));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
        Assert.Empty(h.Secrets.Items);
        Assert.Empty(h.Http.To("/revoke"));
    }

    [Fact]
    public async Task GmailScopeUnchecked_OnGranularConsent_IsConsentRequired()
    {
        var h = new Harness();
        h.RespondWithTokens(scope: "openid https://www.googleapis.com/auth/userinfo.email");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.ConsentRequired, ex.Kind);
        Assert.Empty(h.Secrets.Items);
    }

    [Fact]
    public async Task MissingRefreshToken_IsInteractionRequired()
    {
        var h = new Harness();
        h.RespondWithTokens(includeRefresh: false);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
    }

    [Fact]
    public async Task SecretStoreUnavailable_FailsClosed_AndKeepsNothing()
    {
        var h = new Harness();
        h.RespondWithTokens();
        h.Secrets.Unavailable = true;

        await Assert.ThrowsAsync<SecretStoreException>(() => h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct));

        h.Secrets.Unavailable = false;
        Assert.Empty(h.Secrets.Items);

        // No access token was cached either: a silent call needs the (absent) refresh token.
        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));
        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
    }

    [Fact]
    public async Task MultipleGoogleAccounts_KeepSeparateRefreshTokensAndAccessTokens()
    {
        var h = new Harness();
        h.RespondWithTokens(subject: "111");
        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);
        h.RespondWithTokens(subject: "222");
        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);

        Assert.NotEqual(GoogleRefreshTokenStore.GetReference("google", "111"), GoogleRefreshTokenStore.GetReference("google", "222"));
        Assert.NotNull(h.Secrets.Get("google", "111"));
        Assert.NotNull(h.Secrets.Get("google", "222"));
        Assert.Equal(2, h.Secrets.Items.Count);

        // Signing one account out leaves the other one intact.
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.OK, "{}");
        await h.Client.SignOutAsync(Fixtures.Google(), Fixtures.Account("111"), Ct);
        Assert.Null(h.Secrets.Get("google", "111"));
        Assert.NotNull(h.Secrets.Get("google", "222"));
        var token = await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account("222"), Fixtures.TokenRequest(), Ct);
        Assert.Equal(Fixtures.AccessTokenValue, token.Value);
    }

    [Fact]
    public async Task Logs_NeverContainCodesTokensVerifierStateOrEmail()
    {
        var h = new Harness();
        h.RespondWithTokens();
        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(), Ct);
        await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.OK, "{}");
        await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(), Ct);

        var logs = h.Logger.All;
        Assert.NotEmpty(h.Logger.Lines);
        foreach (var secret in new[]
                 {
                     Fixtures.AuthorizationCode, Fixtures.AccessTokenValue, Fixtures.RefreshTokenValue, Fixtures.Email, Fixtures.ClientSecret,
                     h.Browser.Parameters["state"], h.Browser.Parameters["nonce"], h.Browser.Parameters["code_challenge"], h.Http.To("/token").First().Form["code_verifier"],
                 })
        {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task NotConfiguredOrForeignRegistration_IsRefused()
    {
        var h = new Harness();
        var noClient = Fixtures.Google() with { ClientId = null };
        var foreign = Fixtures.Google() with { TokenEndpoint = new Uri("https://auth.example.net/token") };

        Assert.Equal(TokenFailureKind.NotConfigured, (await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(noClient, Fixtures.SignInRequest(), Ct))).Kind);
        Assert.Equal(TokenFailureKind.NotConfigured, (await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.SignInInteractiveAsync(foreign, Fixtures.SignInRequest(), Ct))).Kind);
        Assert.Null(h.Browser.AuthorizationUri);
    }
}
