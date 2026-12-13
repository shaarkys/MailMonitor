using System.Collections.Concurrent;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Authentication.Tests;

public sealed class OAuthTokenServiceTests
{
    private readonly FakeProviderClient _msal = new(OAuthClientKind.Msal);
    private readonly FakeProviderClient _pkce = new(OAuthClientKind.NativeAppPkce);

    private OAuthTokenService CreateService(params OAuthProviderRegistration[] registrations) =>
        new(new FakeRegistry(registrations), [_pkce, _msal], TimeProvider.System);

    [Fact]
    public async Task Dispatches_to_the_client_that_handles_the_registration()
    {
        using var service = CreateService(Registrations.Microsoft(), Registrations.Pkce());

        var microsoftToken = await service.GetTokenSilentAsync(Registrations.Account(), TestContext.Current.CancellationToken);
        var pkceToken = await service.GetTokenSilentAsync(Registrations.Account(registrationId: "example-mail"), TestContext.Current.CancellationToken);

        Assert.Equal("outlook-imap", microsoftToken.ResourceId);
        Assert.Equal("example-imap", pkceToken.ResourceId);
        Assert.Single(_msal.SilentRequests);
        Assert.Single(_pkce.SilentRequests);
    }

    [Theory]
    [InlineData(MailProtocol.Imap, AccessMode.ReadOnly, "outlook-imap", "https://outlook.office.com/IMAP.AccessAsUser.All")]
    [InlineData(MailProtocol.Pop3, AccessMode.Manage, "outlook-pop", "https://outlook.office.com/POP.AccessAsUser.All")]
    [InlineData(MailProtocol.MicrosoftGraph, AccessMode.ReadOnly, "graph", "https://graph.microsoft.com/Mail.Read")]
    [InlineData(MailProtocol.MicrosoftGraph, AccessMode.Manage, "graph", "https://graph.microsoft.com/Mail.ReadWrite")]
    public async Task Selects_resource_by_protocol_and_scopes_exactly_from_the_registry(MailProtocol protocol, AccessMode mode, string resourceId, string scope)
    {
        using var service = CreateService(Registrations.Microsoft());

        await service.GetTokenSilentAsync(Registrations.Account(protocol, accessMode: mode), TestContext.Current.CancellationToken);

        var request = Assert.Single(_msal.SilentRequests);
        Assert.Equal(resourceId, request.Resource.Id);
        Assert.Equal([scope], request.Scopes);
    }

    [Fact]
    public async Task Registration_without_client_id_is_not_configured_and_names_both_fixes()
    {
        using var service = CreateService(Registrations.Microsoft(clientId: null));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.GetTokenSilentAsync(Registrations.Account(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
        Assert.Contains("release build", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Advanced mode", ex.Message, StringComparison.Ordinal);
        Assert.Contains("developer-setup.md", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_msal.SilentRequests);

        var signIn = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.SignInInteractiveAsync(new OAuthSignInRequest("microsoft", MailProtocol.Imap, AccessMode.ReadOnly, null, 0), TestContext.Current.CancellationToken));
        Assert.Equal(TokenFailureKind.NotConfigured, signIn.Kind);
        Assert.Empty(_msal.SignInRequests);
    }

    [Fact]
    public async Task Unknown_registration_missing_resource_and_missing_client_are_not_configured()
    {
        var imapOnly = Registrations.Pkce();
        var noClientKind = Registrations.Pkce("other") with { ClientKind = OAuthClientKind.Msal };
        using var service = new OAuthTokenService(new FakeRegistry(imapOnly, noClientKind), [_pkce], TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        var unknown = await Assert.ThrowsAsync<TokenAcquisitionException>(() => service.GetTokenSilentAsync(Registrations.Account(registrationId: "nope"), ct));
        var noResource = await Assert.ThrowsAsync<TokenAcquisitionException>(() => service.GetTokenSilentAsync(Registrations.Account(MailProtocol.Pop3, "example-mail"), ct));
        var noClient = await Assert.ThrowsAsync<TokenAcquisitionException>(() => service.GetTokenSilentAsync(Registrations.Account(registrationId: "other"), ct));
        var notOAuth = await Assert.ThrowsAsync<TokenAcquisitionException>(() => service.GetTokenSilentAsync(
            Registrations.Account() with { Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password } }, ct));

        Assert.All([unknown, noResource, noClient, notOAuth], e => Assert.Equal(TokenFailureKind.NotConfigured, e.Kind));
        Assert.Empty(_pkce.SilentRequests);
    }

    [Fact]
    public async Task Account_that_never_signed_in_requires_interaction()
    {
        using var service = CreateService(Registrations.Microsoft());

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.GetTokenSilentAsync(Registrations.Account(providerAccountId: null), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
        Assert.Empty(_msal.SilentRequests);
    }

    [Fact]
    public async Task Token_for_another_resource_is_rejected()
    {
        using var service = CreateService(Registrations.Microsoft());
        _msal.OnSilent = (request, _) => Task.FromResult(new AccessToken("t", DateTimeOffset.UtcNow.AddHours(1), "graph", ["x"]));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.GetTokenSilentAsync(Registrations.Account(MailProtocol.Imap), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
        Assert.Contains("different resource", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        using var service = new OAuthTokenService(new FakeRegistry(Registrations.Microsoft()), [_msal], time);
        _msal.OnSilent = (request, _) => Task.FromResult(new AccessToken("t", time.GetUtcNow().AddSeconds(-1), request.Resource.Id, ["x"]));

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.GetTokenSilentAsync(Registrations.Account(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
    }

    [Theory]
    [InlineData("https://graph.microsoft.com/Mail.Send")]
    [InlineData("https://outlook.office.com/SMTP.Send")]
    [InlineData("https://graph.microsoft.com/.default")]
    [InlineData("offline_access")]
    public async Task Scope_sets_broader_than_needed_are_refused_before_any_request(string scope)
    {
        var registration = Registrations.Microsoft() with
        {
            Resources = [Registrations.Resource("outlook-imap", MailProtocol.Imap, "outlook.office365.com", [scope], [scope])],
        };
        using var service = CreateService(registration);

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.GetTokenSilentAsync(Registrations.Account(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
        Assert.Empty(_msal.SilentRequests);
    }

    [Fact]
    public async Task Refreshes_are_serialized_per_account_but_not_across_accounts()
    {
        using var service = CreateService(Registrations.Microsoft());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        _msal.OnSilent = async (request, ct) =>
        {
            Interlocked.Increment(ref entered);
            await release.Task.WaitAsync(ct);
            return new AccessToken("t", DateTimeOffset.UtcNow.AddHours(1), request.Resource.Id, request.Scopes);
        };
        var ct = TestContext.Current.CancellationToken;
        var accountA = Registrations.Account();
        var accountB = Registrations.Account();

        var a1 = service.GetTokenSilentAsync(accountA, ct);
        var a2 = service.GetTokenSilentAsync(accountA, ct);
        var b1 = service.GetTokenSilentAsync(accountB, ct);

        // A's second call must wait for the first; B runs in parallel with A's first.
        await WaitUntilAsync(() => Volatile.Read(ref entered) == 2, ct);
        await Task.Delay(50, ct);
        Assert.Equal(2, Volatile.Read(ref entered));
        Assert.False(a2.IsCompleted);

        release.SetResult();
        await Task.WhenAll(a1, a2, b1);
        Assert.Equal(3, _msal.SilentRequests.Count);
        Assert.Equal(2, _msal.MaxConcurrency);
    }

    [Fact]
    public async Task Interactive_sign_in_passes_hint_handle_scopes_and_expected_identity()
    {
        using var service = CreateService(Registrations.Microsoft());
        var request = new OAuthSignInRequest("microsoft", MailProtocol.Pop3, AccessMode.ReadOnly, "  user@example.invalid ", 42)
        {
            ExpectedProviderAccountId = "oid-1.tid-1",
        };

        var result = await service.SignInInteractiveAsync(request, TestContext.Current.CancellationToken);

        var sent = Assert.Single(_msal.SignInRequests);
        Assert.Equal("outlook-pop", sent.Resource.Id);
        Assert.Equal(["https://outlook.office.com/POP.AccessAsUser.All"], sent.Scopes);
        Assert.Equal("user@example.invalid", sent.LoginHint);
        Assert.Equal((nint)42, sent.ParentWindowHandle);
        Assert.Equal("oid-1.tid-1", sent.ExpectedProviderAccountId);
        Assert.Equal("oid-1.tid-1", result.ProviderAccountId);
    }

    [Fact]
    public async Task Waiting_for_a_running_sign_in_resumes_on_the_callers_synchronization_context()
    {
        using var service = CreateService(Registrations.Microsoft());
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<OAuthSignInResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contexts = new ConcurrentQueue<SynchronizationContext?>();
        _msal.OnSignIn = request =>
        {
            contexts.Enqueue(SynchronizationContext.Current);
            if (contexts.Count == 1)
            {
                firstRunning.SetResult();
                return releaseFirst.Task;
            }

            return Task.FromResult(new OAuthSignInResult("oid-1.tid-1", "user@example.invalid", request.Scopes));
        };
        var request = new OAuthSignInRequest("microsoft", MailProtocol.Imap, AccessMode.ReadOnly, null, 0);

        // The first sign-in (e.g. another window) holds the gate.
        var first = Task.Run(() => service.SignInInteractiveAsync(request, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        using var ui = new SingleThreadSynchronizationContext();
        var second = ui.Run(() => service.SignInInteractiveAsync(request, TestContext.Current.CancellationToken));

        // The context runs callbacks in order: once this marker ran, the second sign-in is waiting for the gate.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ => waiting.SetResult(), null);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(contexts);
        releaseFirst.SetResult(new OAuthSignInResult("oid-1.tid-1", "user@example.invalid", []));
        await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(2, contexts.Count);
        Assert.Same(ui, contexts.Last());
    }

    /// <summary>A UI-like context: every continuation runs on one dedicated thread.</summary>
    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;

        public SingleThreadSynchronizationContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    callback(state);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task<T> Run<T>(Func<Task<T>> action)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    completion.SetResult(await action());
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }, null);
            return completion.Task;
        }

        public void Dispose() => _queue.CompleteAdding();
    }

    [Fact]
    public async Task Interactive_result_for_another_identity_is_rejected()
    {
        using var service = CreateService(Registrations.Microsoft());
        _msal.OnSignIn = _ => Task.FromResult(new OAuthSignInResult("someone-else", "other@example.invalid", []));
        var request = new OAuthSignInRequest("microsoft", MailProtocol.Imap, AccessMode.ReadOnly, null, 0) { ExpectedProviderAccountId = "oid-1.tid-1" };

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(() => service.SignInInteractiveAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.InteractionRequired, ex.Kind);
    }

    [Fact]
    public async Task Sign_out_dispatches_to_the_client_and_skips_accounts_that_never_signed_in()
    {
        using var service = CreateService(Registrations.Microsoft());
        var ct = TestContext.Current.CancellationToken;

        await service.SignOutAsync(Registrations.Account(), ct);
        await service.SignOutAsync(Registrations.Account(providerAccountId: null), ct);
        await service.SignOutAsync(Registrations.Account() with { Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password } }, ct);

        var signedOut = Assert.Single(_msal.SignOuts);
        Assert.Equal("oid-1.tid-1", signedOut.ProviderAccountId);
    }

    [Fact]
    public async Task Sign_out_with_a_removed_registration_reports_not_configured()
    {
        using var service = CreateService();

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => service.SignOutAsync(Registrations.Account(), TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
