using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Authentication;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Authentication.Tests;

public sealed class CompositionTests
{
    [Fact]
    public void Registers_the_token_service_microsoft_client_and_uses_the_secrets_directory()
    {
        var secrets = Path.Combine(Path.GetTempPath(), "mm-secrets-" + Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IOAuthProviderRegistry>(new FakeRegistry(Registrations.Microsoft()));
        services.AddSingleton(new SecretStoreOptions { SecretsDirectory = secrets });

        services.AddMailMonitorAuthentication();
        services.AddMailMonitorAuthentication(); // idempotent
        using var provider = services.BuildServiceProvider();

        Assert.IsType<OAuthTokenService>(provider.GetRequiredService<IAccessTokenProvider>());
        Assert.IsType<MicrosoftOAuthClient>(Assert.Single(provider.GetServices<IOAuthProviderClient>()));
        Assert.Equal(secrets, provider.GetRequiredService<MicrosoftAuthenticationOptions>().CacheDirectory);
        Assert.Equal(IntPtr.Zero, provider.GetRequiredService<IParentWindowProvider>().GetParentWindowHandle());
        Assert.NotNull(provider.GetRequiredService<IMsalClientFactory>());
    }

    [Fact]
    public void Desktop_parent_window_provider_registered_later_wins()
    {
        var services = new ServiceCollection();
        services.AddMailMonitorAuthentication(o => o.CacheDirectory = Path.GetTempPath());
        services.AddSingleton<IParentWindowProvider>(new FixedWindow());
        using var provider = services.BuildServiceProvider();

        Assert.Equal((nint)7, provider.GetRequiredService<IParentWindowProvider>().GetParentWindowHandle());
    }

    [Theory]
    [InlineData("https://outlook.office.com/IMAP.AccessAsUser.All", true)]
    [InlineData("https://mail.google.com/", true)]
    [InlineData("https://www.googleapis.com/auth/gmail.modify", true)]
    [InlineData("https://graph.microsoft.com/Mail.Send", false)]
    [InlineData("https://www.googleapis.com/auth/gmail.send", false)]
    [InlineData("https://outlook.office365.com/.default", false)]
    [InlineData("openid", false)]
    [InlineData("two words", false)]
    public void Scope_policy_allows_mail_access_scopes_only(string scope, bool allowed)
    {
        Assert.Equal(allowed, OAuthScopePolicy.Check([scope]) is null);
    }

    private sealed class FixedWindow : IParentWindowProvider
    {
        public nint GetParentWindowHandle() => 7;
    }
}
