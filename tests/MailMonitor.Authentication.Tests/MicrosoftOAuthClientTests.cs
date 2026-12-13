using System.Net.Sockets;
using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Identity.Client;
using AccountId = MailMonitor.Core.Accounts.AccountId;

namespace MailMonitor.Authentication.Tests;

public sealed class MicrosoftOAuthClientTests
{
    private readonly FakeMsalClient _msal = new();
    private readonly FakeMsalClientFactory _factory;
    private readonly ListLogger<MicrosoftOAuthClient> _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
    private readonly MicrosoftOAuthClient _client;

    public MicrosoftOAuthClientTests()
    {
        _factory = new FakeMsalClientFactory(_msal);
        var options = new MicrosoftAuthenticationOptions { CacheDirectory = Path.GetTempPath(), InteractiveTimeout = TimeSpan.FromMinutes(5) };
        _client = new MicrosoftOAuthClient(_factory, options, _time, _logger);
    }

    private static OAuthResource Imap => Registrations.Microsoft().FindResource(MailProtocol.Imap)!;

    private static OAuthAccountSettings Bound(string? id = "oid-1.tid-1") => new() { RegistrationId = "microsoft", ProviderAccountId = id };

    private static OAuthTokenRequest SilentRequest() => new(AccountId.New(), Imap, AccessMode.ReadOnly);

    private static OAuthProviderSignInRequest SignInRequest(string? expected = null) =>
        new(Imap, AccessMode.ReadOnly, "user@example.invalid", 0, expected);

    [Fact]
    public void Handles_only_msal_registrations()
    {
        Assert.True(_client.CanHandle(Registrations.Microsoft()));
        Assert.False(_client.CanHandle(Registrations.Pkce()));
    }

    [Fact]
    public async Task Silent_acquisition_uses_home_account_id_and_registry_scopes()
    {
        var token = await _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), TestContext.Current.CancellationToken);

        var (scopes, home) = Assert.Single(_msal.SilentCalls);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], scopes);
        Assert.Equal("oid-1.tid-1", home);
        Assert.Equal("outlook-imap", token.ResourceId);
        Assert.Equal("msal-token", token.Value);
        Assert.DoesNotContain("msal-token", token.ToString(), StringComparison.Ordinal);

        var key = Assert.Single(_factory.Keys);
        Assert.Equal(Registrations.MicrosoftClientId, key.ClientId);
        Assert.Equal(new Uri("https://login.microsoftonline.com/common/"), key.Authority);
    }

    [Fact]
    public async Task Silent_token_for_a_different_account_is_discarded()
    {
        _msal.OnSilent = _ => Task.FromResult(FakeMsalClient.Result("someone-else"));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
    }

    public static TheoryData<Exception, TokenFailureKind> ErrorCases() => new()
    {
        { new MsalUiRequiredException("user_null", "No account."), TokenFailureKind.InteractionRequired },
        { new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired due to inactivity."), TokenFailureKind.InteractionRequired },
        { new MsalUiRequiredException("invalid_grant", "AADSTS50173: The provided grant has expired due to it being revoked."), TokenFailureKind.Revoked },
        { new MsalUiRequiredException("invalid_grant", "The grant is invalid."), TokenFailureKind.Revoked },
        { new MsalUiRequiredException("invalid_grant", "AADSTS65001: The user or administrator has not consented."), TokenFailureKind.ConsentRequired },
        { new MsalUiRequiredException("invalid_grant", "AADSTS53003: Access has been blocked by Conditional Access policies."), TokenFailureKind.PolicyBlocked },
        { new MsalUiRequiredException("invalid_grant", "AADSTS50076: Due to a configuration change you must use MFA."), TokenFailureKind.InteractionRequired },
        { new MsalServiceException("access_denied", "AADSTS53003: Blocked by Conditional Access."), TokenFailureKind.PolicyBlocked },
        { new MsalServiceException("invalid_request", "AADSTS90094: Admin consent required."), TokenFailureKind.ConsentRequired },
        { new MsalServiceException("unauthorized_client", "AADSTS700016: Application not found in the directory."), TokenFailureKind.NotConfigured },
        { new MsalServiceException("invalid_request", "AADSTS50011: The redirect URI does not match."), TokenFailureKind.NotConfigured },
        { new MsalServiceException("invalid_client", "AADSTS7000218: client_assertion or client_secret required."), TokenFailureKind.NotConfigured },
        { new MsalServiceException("invalid_grant", "AADSTS50057: The user account is disabled."), TokenFailureKind.PolicyBlocked },
        { new MsalServiceException("invalid_grant", "Bad grant."), TokenFailureKind.Revoked },
        { new MsalServiceException("temporarily_unavailable", "Try again later.", 503), TokenFailureKind.Network },
        { new MsalServiceException("request_throttled", "Slow down.", 429), TokenFailureKind.Network },
        { new MsalServiceException("something_else", "Unexpected.", 400), TokenFailureKind.Unknown },
        { new MsalClientException("authentication_canceled", "User canceled authentication."), TokenFailureKind.Cancelled },
        { new MsalClientException("request_timeout", "Timeout."), TokenFailureKind.Network },
        { new MsalClientException("unknown_error", "Something."), TokenFailureKind.Unknown },
        { new HttpRequestException("No such host is known."), TokenFailureKind.Network },
        { new SocketException(), TokenFailureKind.Network },
        { new TaskCanceledException("HTTP timeout"), TokenFailureKind.Network },
        { new InvalidOperationException("boom"), TokenFailureKind.Unknown },
    };

    [Theory]
    [MemberData(nameof(ErrorCases))]
    public async Task Msal_errors_are_mapped_to_token_failure_kinds(Exception error, TokenFailureKind expected)
    {
        _msal.OnSilent = _ => Task.FromException<MsalTokenResult>(error);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(expected, ex.Kind);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task Error_messages_and_logs_contain_the_aadsts_code_but_no_user_data()
    {
        _msal.OnSilent = _ => Task.FromException<MsalTokenResult>(
            new MsalUiRequiredException("invalid_grant", "AADSTS50173: The grant for user alice@contoso.example was revoked."));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), TestContext.Current.CancellationToken));

        Assert.Contains("AADSTS50173", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(_logger.Messages);
        Assert.All(_logger.Messages, m => Assert.DoesNotContain("alice", m, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Caller_cancellation_of_silent_acquisition_propagates()
    {
        using var cts = new CancellationTokenSource();
        _msal.OnSilent = ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(FakeMsalClient.Result());
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), cts.Token));
    }

    [Fact]
    public async Task Storage_failure_from_the_factory_is_reported_unchanged()
    {
        _factory.Failure = new TokenAcquisitionException(TokenFailureKind.Unknown, "Secure storage for Microsoft sign-in tokens is unavailable.");

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound(), SilentRequest(), TestContext.Current.CancellationToken));

        Assert.Same(_factory.Failure, ex);
        Assert.Empty(_msal.SilentCalls);
    }

    [Fact]
    public async Task Interactive_sign_in_returns_the_home_account_identity()
    {
        _msal.OnInteractive = _ => Task.FromResult(FakeMsalClient.Result("oid-9.tid-9", "user@example.invalid", "https://outlook.office.com/IMAP.AccessAsUser.All"));

        var result = await _client.SignInInteractiveAsync(Registrations.Microsoft(), SignInRequest(), TestContext.Current.CancellationToken);

        var call = Assert.Single(_msal.InteractiveCalls);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], call.Scopes);
        Assert.Equal("user@example.invalid", call.LoginHint);
        Assert.Null(call.HomeAccountId);
        Assert.Equal("oid-9.tid-9", result.ProviderAccountId);
        Assert.Equal("user@example.invalid", result.EmailAddress);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], result.GrantedScopes);
    }

    [Fact]
    public async Task Interactive_reauthentication_rejects_another_account()
    {
        _msal.OnInteractive = _ => Task.FromResult(FakeMsalClient.Result("someone-else"));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.SignInInteractiveAsync(Registrations.Microsoft(), SignInRequest("oid-1.tid-1"), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
        Assert.Equal("oid-1.tid-1", Assert.Single(_msal.InteractiveCalls).HomeAccountId);
        Assert.Empty(_msal.Removed);
    }

    [Fact]
    public async Task Interactive_sign_in_times_out_as_cancelled()
    {
        _msal.OnInteractive = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FakeMsalClient.Result();
        };

        var pending = _client.SignInInteractiveAsync(Registrations.Microsoft(), SignInRequest(), TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(6));
        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => pending);

        Assert.Equal(TokenFailureKind.Cancelled, ex.Kind);
        Assert.Contains("not completed in time", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task User_cancel_in_the_broker_or_browser_is_cancelled()
    {
        _msal.OnInteractive = _ => Task.FromException<MsalTokenResult>(new MsalClientException("authentication_canceled", "User canceled authentication."));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => _client.SignInInteractiveAsync(Registrations.Microsoft(), SignInRequest(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.Cancelled, ex.Kind);
    }

    [Fact]
    public async Task Sign_out_removes_the_cached_account()
    {
        await _client.SignOutAsync(Registrations.Microsoft(), Bound(), TestContext.Current.CancellationToken);
        await _client.SignOutAsync(Registrations.Microsoft(), Bound(null), TestContext.Current.CancellationToken);

        Assert.Equal(["oid-1.tid-1"], _msal.Removed);
    }

    [Fact]
    public async Task Each_account_uses_its_own_home_account_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound("a.t"), SilentRequest(), ct);
        await _client.GetTokenSilentAsync(Registrations.Microsoft(), Bound("b.t"), SilentRequest(), ct);

        Assert.Equal(["a.t", "b.t"], _msal.SilentCalls.Select(c => c.HomeAccountId));
    }
}
