using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Authentication;
using Microsoft.Identity.Client;

namespace MailMonitor.Authentication.Tests;

public sealed class MsalCacheAndFactoryTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private MicrosoftAuthenticationOptions Options(string? directory = null) => new()
    {
        CacheDirectory = directory ?? _temp.Combine("secrets"),
        ApplicationName = "MailMonitorTests",
        ApplicationId = "app.mailmonitor.tests",
    };

    private static MsalClientKey Key(string authority = "https://login.microsoftonline.com/common/") =>
        new(Registrations.MicrosoftClientId, new Uri(authority));

    [Fact]
    public async Task Persistence_fails_closed_when_the_protected_store_is_unusable()
    {
        // A file where the cache directory should be makes every backend's self-test fail (no directory, no lock file).
        var blocker = _temp.Combine("blocked");
        await File.WriteAllTextAsync(blocker, "x", TestContext.Current.CancellationToken);
        var logger = new ListLogger<MsalTokenCachePersistence>();
        using var persistence = new MsalTokenCachePersistence(Options(Path.Combine(blocker, "secrets")), logger);
        var application = PublicClientApplicationBuilder.Create(Registrations.MicrosoftClientId).Build();

        var ex = await Assert.ThrowsAsync<TokenAcquisitionException>(
            () => persistence.AttachAsync(application.UserTokenCache, Registrations.MicrosoftClientId, TestContext.Current.CancellationToken));

        Assert.Equal(TokenFailureKind.Unknown, ex.Kind);
        Assert.Contains("never stored unprotected", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Registrations.MicrosoftClientId, ex.Message, StringComparison.Ordinal);
        Assert.Contains(logger.Messages, m => m.Contains("no unprotected fallback", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Persistence_attaches_an_os_protected_cache_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI-backed cache is verified on Windows only (no keyring in CI).");
        using var persistence = new MsalTokenCachePersistence(Options(), new ListLogger<MsalTokenCachePersistence>());
        var application = PublicClientApplicationBuilder.Create(Registrations.MicrosoftClientId).Build();

        await persistence.AttachAsync(application.UserTokenCache, Registrations.MicrosoftClientId, TestContext.Current.CancellationToken);

        // The self-test leaves no plaintext behind; the cache file name does not contain the client ID.
        var files = Directory.GetFiles(_temp.Combine("secrets"));
        Assert.All(files, f => Assert.DoesNotContain(Registrations.MicrosoftClientId, Path.GetFileName(f), StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("msal-", MsalTokenCachePersistence.CacheFileName(Registrations.MicrosoftClientId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Factory_does_not_publish_a_client_when_persistence_fails_and_retries_later()
    {
        var persistence = new ScriptedPersistence { Failure = new TokenAcquisitionException(TokenFailureKind.Unknown, "storage unavailable") };
        using var factory = new MsalClientFactory(Options(), persistence, NullParentWindowProvider.Instance, new ListLogger<MsalClientFactory>());

        await Assert.ThrowsAsync<TokenAcquisitionException>(() => factory.GetClientAsync(Key(), TestContext.Current.CancellationToken));
        persistence.Failure = null;
        var client = await factory.GetClientAsync(Key(), TestContext.Current.CancellationToken);

        Assert.NotNull(client);
        Assert.Equal(2, persistence.Attached.Count);
    }

    [Fact]
    public async Task Factory_caches_one_client_per_client_id_and_authority()
    {
        var persistence = new ScriptedPersistence();
        using var factory = new MsalClientFactory(Options(), persistence, NullParentWindowProvider.Instance, new ListLogger<MsalClientFactory>());
        var ct = TestContext.Current.CancellationToken;

        var first = await factory.GetClientAsync(Key(), ct);
        var again = await factory.GetClientAsync(Key(), ct);
        var consumers = await factory.GetClientAsync(Key("https://login.microsoftonline.com/consumers/"), ct);

        Assert.Same(first, again);
        Assert.NotSame(first, consumers);
        Assert.Equal([Registrations.MicrosoftClientId, Registrations.MicrosoftClientId], persistence.Attached);
    }

    [Fact]
    public void Built_application_uses_the_loopback_redirect_and_never_an_embedded_web_view()
    {
        using var factory = new MsalClientFactory(Options(), new ScriptedPersistence(), NullParentWindowProvider.Instance, new ListLogger<MsalClientFactory>());

        var application = factory.BuildApplication(Key());
        var builder = new MsalClient(application, NullParentWindowProvider.Instance)
            .CreateInteractiveBuilder(new MsalInteractiveRequest(["https://outlook.office.com/IMAP.AccessAsUser.All"], "user@example.invalid", null, 0));

        Assert.Equal("http://localhost", application.AppConfig.RedirectUri);
        Assert.Equal(Registrations.MicrosoftClientId, application.AppConfig.ClientId);
        Assert.NotNull(builder);
    }

    private sealed class ScriptedPersistence : IMsalTokenCachePersistence
    {
        public Exception? Failure { get; set; }

        public List<string> Attached { get; } = [];

        public Task AttachAsync(ITokenCache tokenCache, string clientId, CancellationToken cancellationToken)
        {
            Attached.Add(clientId);
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }
}
