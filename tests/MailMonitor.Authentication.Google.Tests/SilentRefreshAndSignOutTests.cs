using System.Net;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;

namespace MailMonitor.Authentication.Google.Tests;

public sealed class SilentRefreshAndSignOutTests
{
    private const string ReadOnlyScopes = "https://www.googleapis.com/auth/gmail.readonly openid";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpResponseMessage RefreshResponse(string scope = ReadOnlyScopes, string accessToken = Fixtures.AccessTokenValue, string? newRefreshToken = null)
    {
        var body = newRefreshToken is null
            ? $"{{\"access_token\":\"{accessToken}\",\"expires_in\":3599,\"token_type\":\"Bearer\",\"scope\":\"{scope}\"}}"
            : $"{{\"access_token\":\"{accessToken}\",\"expires_in\":3599,\"token_type\":\"Bearer\",\"scope\":\"{scope}\",\"refresh_token\":\"{newRefreshToken}\"}}";
        return FakeHttpHandler.Json(HttpStatusCode.OK, body);
    }

    [Fact]
    public async Task Silent_RefreshesWithStoredToken_AndCachesUntilShortlyBeforeExpiry()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => RefreshResponse();

        var first = await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);
        var second = await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);

        Assert.Same(first, second);
        Assert.Equal("gmail-api", first.ResourceId);
        Assert.Equal(Fixtures.Now + TimeSpan.FromSeconds(3599), first.ExpiresOnUtc);
        var refresh = Assert.Single(h.Http.Requests);
        Assert.Equal(new Uri("https://oauth2.googleapis.com/token"), refresh.Uri);
        Assert.Equal("refresh_token", refresh.Form["grant_type"]);
        Assert.Equal(Fixtures.RefreshTokenValue, refresh.Form["refresh_token"]);
        Assert.Equal(Fixtures.ClientId, refresh.Form["client_id"]);
        Assert.Equal(Fixtures.ClientSecret, refresh.Form["client_secret"]);
        Assert.DoesNotContain("scope", refresh.Form.Keys);

        h.Time.Advance(TimeSpan.FromSeconds(3599) - GoogleOAuthClient.RefreshMargin);
        await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);
        Assert.Equal(2, h.Http.Requests.Count);
    }

    [Fact]
    public async Task Silent_RotatedRefreshToken_IsStored()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => RefreshResponse(newRefreshToken: "CANARY-rotated-refresh");

        await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);

        Assert.Equal("CANARY-rotated-refresh", h.Secrets.Get("google", Fixtures.Subject));
    }

    [Fact]
    public async Task Silent_InvalidGrant_IsRevoked_DeletesTheDeadTokenAndDoesNotRetry()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\",\"error_description\":\"Token has been expired or revoked.\"}");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));

        Assert.Equal(TokenFailureKind.Revoked, ex.Kind);
        Assert.Single(h.Http.Requests);
        Assert.Null(h.Secrets.Get("google", Fixtures.Subject));

        var again = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));
        Assert.Equal(TokenFailureKind.InteractionRequired, again.Kind);
        Assert.Single(h.Http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"admin_policy_enforced\"}", TokenFailureKind.PolicyBlocked)]
    [InlineData(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_client\"}", TokenFailureKind.NotConfigured)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", TokenFailureKind.Network)]
    public async Task Silent_EndpointErrors_AreMapped_AndKeepTheRefreshToken(HttpStatusCode status, string body, TokenFailureKind expected)
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => FakeHttpHandler.Json(status, body);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));

        Assert.Equal(expected, ex.Kind);
        Assert.Equal(Fixtures.RefreshTokenValue, h.Secrets.Get("google", Fixtures.Subject));
    }

    [Fact]
    public async Task Silent_NetworkFailure_IsNetwork()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "fake connection refused");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));

        Assert.Equal(TokenFailureKind.Network, ex.Kind);
    }

    [Fact]
    public async Task Silent_ManageModeWithOnlyReadOnlyGrant_IsConsentRequired()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => RefreshResponse(ReadOnlyScopes);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(mode: AccessMode.Manage), Ct));

        Assert.Equal(TokenFailureKind.ConsentRequired, ex.Kind);
    }

    [Fact]
    public async Task Silent_WithoutProviderAccountIdOrStoredToken_IsInteractionRequired_WithoutNetwork()
    {
        var h = new Harness();

        var noSubject = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(subject: null), Fixtures.TokenRequest(), Ct));
        var noToken = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));

        Assert.Equal(TokenFailureKind.InteractionRequired, noSubject.Kind);
        Assert.Equal(TokenFailureKind.InteractionRequired, noToken.Kind);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task Silent_SecretStoreUnavailable_FailsClosed_WithoutNetwork()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Secrets.Unavailable = true;

        await Assert.ThrowsAsync<SecretStoreException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));

        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task Silent_CallerCancellation_Propagates()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        using var cts = new CancellationTokenSource();
        h.Http.Responder = _ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), cts.Token));
    }

    [Fact]
    public async Task SignOut_RevokesAtGoogle_DeletesSecretAndCachedTokens()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = r => r.Uri.AbsolutePath == "/revoke" ? new HttpResponseMessage(HttpStatusCode.OK) : RefreshResponse();
        await h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct);

        var outcome = await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(), Ct);

        Assert.Equal(GoogleSignOutOutcome.Revoked, outcome);
        var revoke = Assert.Single(h.Http.To("/revoke"));
        Assert.Equal(new Uri("https://oauth2.googleapis.com/revoke"), revoke.Uri);
        Assert.Equal(Fixtures.RefreshTokenValue, revoke.Form["token"]);
        Assert.Null(h.Secrets.Get("google", Fixtures.Subject));
        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(), Ct));
        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
    }

    [Fact]
    public async Task SignOut_AlreadyInvalidToken_CountsAsRevoked()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => FakeHttpHandler.Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_token\"}");

        Assert.Equal(GoogleSignOutOutcome.Revoked, await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(), Ct));
        Assert.Null(h.Secrets.Get("google", Fixtures.Subject));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignOut_RevocationFailure_StillDeletesLocally_AndReportsOutcome(bool networkError)
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => networkError
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "fake")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError);

        var outcome = await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(), Ct);
        await h.Client.SignOutAsync(Fixtures.Google(), Fixtures.Account(), Ct); // interface path does not throw either

        Assert.Equal(GoogleSignOutOutcome.RevocationFailed, outcome);
        Assert.Null(h.Secrets.Get("google", Fixtures.Subject));
    }

    [Fact]
    public async Task SignOut_WithoutStoredGrant_MakesNoRequest()
    {
        var h = new Harness();

        Assert.Equal(GoogleSignOutOutcome.NoStoredGrant, await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(), Ct));
        Assert.Equal(GoogleSignOutOutcome.NoStoredGrant, await h.Client.SignOutWithOutcomeAsync(Fixtures.Google(), Fixtures.Account(subject: null), Ct));
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task SignOut_SecretStoreUnavailable_Throws_AndDoesNotRevoke()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Secrets.Unavailable = true;

        await Assert.ThrowsAsync<SecretStoreException>(() => h.Client.SignOutAsync(Fixtures.Google(), Fixtures.Account(), Ct));

        Assert.Empty(h.Http.Requests);
    }
}
