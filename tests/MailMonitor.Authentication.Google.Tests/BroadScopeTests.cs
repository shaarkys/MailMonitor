using System.Net;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication.Google.Tests;

/// <summary>ADR 0007: https://mail.google.com/ only in advanced mode with an explicit acknowledgement.</summary>
public sealed class BroadScopeTests
{
    private const string FullMailGrant = "openid https://www.googleapis.com/auth/userinfo.email https://mail.google.com/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Requirement_IsReportedPerProtocol()
    {
        var google = Fixtures.Google();

        Assert.Equal(GoogleBroadScopeRequirement.NotRequired, GoogleBroadScopeConsent.GetRequirement(google, MailProtocol.GmailApi));
        Assert.Equal(GoogleBroadScopeRequirement.AdvancedModeAndAcknowledgementRequired, GoogleBroadScopeConsent.GetRequirement(google, MailProtocol.Imap));
        Assert.Equal(GoogleBroadScopeRequirement.AdvancedModeAndAcknowledgementRequired, GoogleBroadScopeConsent.GetRequirement(google, MailProtocol.Pop3));
    }

    [Fact]
    public void ResourceListingFullMailScope_IsBroadEvenWithoutTheFlag()
    {
        var unflagged = Fixtures.GmailImapPop with { RequiresBroadScope = false };

        Assert.True(GoogleBroadScopeConsent.IsBroad(unflagged));
        Assert.False(GoogleBroadScopeConsent.IsBroad(Fixtures.GmailApi));
    }

    [Fact]
    public async Task WithoutAcknowledgement_SignInIsRefusedBeforeTheBrowserOpens()
    {
        var h = new Harness();

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));

        Assert.Equal(TokenFailureKind.ConsentRequired, ex.Kind);
        Assert.Null(h.Browser.AuthorizationUri);
        Assert.Empty(h.Http.Requests);
    }

    [Fact]
    public async Task AcknowledgementInStandardMode_IsRefused()
    {
        var h = new Harness();
        using var ack = h.Consent.Acknowledge("google", "gmail-imap-pop", OAuthConfigurationMode.Standard);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));

        Assert.Equal(TokenFailureKind.ConsentRequired, ex.Kind);
        Assert.Null(h.Browser.AuthorizationUri);
    }

    [Fact]
    public async Task AcknowledgementForAnotherResourceOrRegistration_IsRefused()
    {
        var h = new Harness();
        using (h.Consent.Acknowledge("my-google", "gmail-imap-pop", OAuthConfigurationMode.Advanced))
        {
            await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
                h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));
        }

        Assert.Null(h.Browser.AuthorizationUri);
    }

    [Fact]
    public async Task AdvancedAcknowledgement_AllowsOneSignInWithFullMailScope()
    {
        var h = new Harness();
        h.RespondWithTokens(scope: FullMailGrant);
        using (h.Consent.Acknowledge("google", "gmail-imap-pop", OAuthConfigurationMode.Advanced))
        {
            var result = await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct);
            Assert.Contains(GoogleOAuthConstants.FullMailScope, result.GrantedScopes);
        }

        Assert.Equal(["openid", "email", GoogleOAuthConstants.FullMailScope], h.Browser.Parameters["scope"].Split(' '));

        // Single use: a second sign-in needs a new confirmation.
        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));
        Assert.Equal(TokenFailureKind.ConsentRequired, ex.Kind);
    }

    [Fact]
    public async Task WithdrawnOrExpiredAcknowledgement_IsRefused()
    {
        var h = new Harness();
        h.Consent.Acknowledge("google", "gmail-imap-pop", OAuthConfigurationMode.Advanced).Dispose();
        await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));

        using var stale = h.Consent.Acknowledge("google", "gmail-imap-pop", OAuthConfigurationMode.Advanced);
        h.Time.Advance(GoogleBroadScopeConsent.AcknowledgementLifetime);
        await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailImapPop), Ct));

        Assert.Null(h.Browser.AuthorizationUri);
    }

    [Fact]
    public async Task GmailApi_NeedsNoAcknowledgement()
    {
        var h = new Harness();
        h.RespondWithTokens();

        await h.Client.SignInInteractiveAsync(Fixtures.Google(), Fixtures.SignInRequest(Fixtures.GmailApi), Ct);

        Assert.DoesNotContain("mail.google.com", h.Browser.Parameters["scope"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Silent_FullMailScope_IsRefusedForStandardAccounts_AndAllowedForAdvanced()
    {
        var h = new Harness();
        await h.StoreRefreshTokenAsync();
        h.Http.Responder = _ => FakeHttpHandler.Json(
            HttpStatusCode.OK,
            "{\"access_token\":\"CANARY-imap-token\",\"expires_in\":3599,\"token_type\":\"Bearer\",\"scope\":\"https://mail.google.com/\"}");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() =>
            h.Client.GetTokenSilentAsync(Fixtures.Google(), Fixtures.Account(), Fixtures.TokenRequest(Fixtures.GmailImapPop), Ct));
        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
        Assert.Empty(h.Http.Requests);

        var token = await h.Client.GetTokenSilentAsync(
            Fixtures.Google(),
            Fixtures.Account(mode: OAuthConfigurationMode.Advanced),
            Fixtures.TokenRequest(Fixtures.GmailImapPop),
            Ct);
        Assert.Equal("gmail-imap-pop", token.ResourceId);
    }
}
