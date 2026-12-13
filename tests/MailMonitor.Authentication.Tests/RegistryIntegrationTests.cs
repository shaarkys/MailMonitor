using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Infrastructure.Paths;

namespace MailMonitor.Authentication.Tests;

/// <summary>Registry behaviour that the Microsoft sign-in relies on (built-in entry, developer file, advanced mode).</summary>
public sealed class RegistryIntegrationTests : IDisposable
{
    private const string DeveloperClientId = "00000000-1111-2222-3333-444444444444";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppPaths Paths() => new(
        "MailMonitorTests",
        _temp.Combine("exe"),
        isPortable: false,
        _temp.Path,
        _temp.Combine("data"),
        _temp.Combine("logs"),
        _temp.Combine("secrets"));

    private OAuthRegistryLoader Loader() => new(Paths(), new ListLogger<OAuthRegistryLoader>());

    private static OAuthProviderRegistration CustomMicrosoft(string authority = "https://login.microsoftonline.com/common") => new()
    {
        Id = "my-entra-app",
        DisplayName = "My Entra app",
        ClientKind = OAuthClientKind.Msal,
        ClientId = DeveloperClientId,
        Authority = authority,
        RedirectUris = [new Uri("http://localhost"), new Uri("ms-appx-web://microsoft.aad.brokerplugin/{clientId}")],
        Resources =
        [
            Registrations.Resource("outlook-imap", MailProtocol.Imap, "outlook.office365.com", ["https://outlook.office.com/IMAP.AccessAsUser.All"], ["https://outlook.office.com/IMAP.AccessAsUser.All"]),
            Registrations.Resource("outlook-pop", MailProtocol.Pop3, "outlook.office365.com", ["https://outlook.office.com/POP.AccessAsUser.All"], ["https://outlook.office.com/POP.AccessAsUser.All"]),
        ],
    };

    [Fact]
    public void Built_in_microsoft_entry_serves_outlook_imap_and_pop_with_least_privilege_and_no_client_id()
    {
        var microsoft = Assert.Single(Loader().Load(null), r => r.Id == "microsoft");

        Assert.Null(microsoft.ClientId);
        Assert.False(microsoft.IsConfigured);
        Assert.Equal(OAuthClientKind.Msal, microsoft.ClientKind);
        Assert.Equal(new Uri("https://login.microsoftonline.com/common/"), MicrosoftAuthority.Resolve(microsoft));
        Assert.Equal([new Uri("http://localhost")], microsoft.RedirectUris);

        var imap = microsoft.FindResource(MailProtocol.Imap)!;
        var pop = microsoft.FindResource(MailProtocol.Pop3)!;
        Assert.Equal(["outlook.office365.com"], imap.AllowedHosts);
        Assert.Equal(["outlook.office365.com"], pop.AllowedHosts);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], imap.Scopes.ReadOnly);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], imap.Scopes.Manage);
        Assert.Equal(["https://outlook.office.com/POP.AccessAsUser.All"], pop.Scopes.ReadOnly);
        Assert.Equal(["https://outlook.office.com/POP.AccessAsUser.All"], pop.Scopes.Manage);
        Assert.All(microsoft.Resources, r =>
        {
            Assert.Null(OAuthScopePolicy.Check(r.Scopes.ReadOnly));
            Assert.Null(OAuthScopePolicy.Check(r.Scopes.Manage));
        });
        Assert.Equal(["outlook.com", "hotmail.com", "live.com", "msn.com"], microsoft.EmailDomains);
        Assert.Equal("login.microsoftonline.com", OAuthRegistrationInspector.GetAuthorizationHost(microsoft));
    }

    [Fact]
    public async Task Developer_file_supplies_the_client_id_and_the_broker_redirect()
    {
        await File.WriteAllTextAsync(
            Paths().LocalOAuthOverridesPath,
            $$"""{ "providers": [ { "id": "microsoft", "clientId": "{{DeveloperClientId}}" } ] }""",
            TestContext.Current.CancellationToken);

        var microsoft = Assert.Single(Loader().Load(null), r => r.Id == "microsoft");

        Assert.True(microsoft.IsConfigured);
        Assert.True(microsoft.IsBuiltIn);
        Assert.Contains(new Uri($"ms-appx-web://microsoft.aad.brokerplugin/{DeveloperClientId}"), microsoft.RedirectUris);
    }

    [Fact]
    public async Task Advanced_registration_with_own_client_id_works_end_to_end_without_recompiling()
    {
        var configuration = new AppConfiguration { CustomOAuthRegistrations = [CustomMicrosoft()] };
        var registry = new OAuthProviderRegistry(Loader(), configuration);
        var custom = registry.Find("my-entra-app");
        Assert.NotNull(custom);
        Assert.False(custom.IsBuiltIn);

        var msal = new FakeMsalClient();
        var factory = new FakeMsalClientFactory(msal);
        var client = new MicrosoftOAuthClient(factory, new MicrosoftAuthenticationOptions { CacheDirectory = _temp.Path }, TimeProvider.System, new ListLogger<MicrosoftOAuthClient>());
        using var service = new OAuthTokenService(registry, [client], TimeProvider.System);
        var account = Registrations.Account(MailProtocol.Pop3, "my-entra-app") with
        {
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = "my-entra-app", Mode = OAuthConfigurationMode.Advanced, ProviderAccountId = "oid-1.tid-1" },
            },
        };

        var token = await service.GetTokenSilentAsync(account, TestContext.Current.CancellationToken);

        Assert.Equal("outlook-pop", token.ResourceId);
        Assert.Equal(DeveloperClientId, Assert.Single(factory.Keys).ClientId);
        Assert.Equal(["https://outlook.office.com/POP.AccessAsUser.All"], Assert.Single(msal.SilentCalls).Scopes);
    }

    [Fact]
    public void Custom_entry_for_microsoft_hosts_with_a_foreign_authorization_server_is_rejected()
    {
        var impostor = Registrations.Pkce("fake-microsoft") with
        {
            DisplayName = "Microsoft",
            Resources = [Registrations.Resource("imap", MailProtocol.Imap, "outlook.office365.com", ["mail"], ["mail"])],
        };
        var registry = new OAuthProviderRegistry(Loader(), new AppConfiguration { CustomOAuthRegistrations = [impostor] });

        Assert.Null(registry.Find("fake-microsoft"));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(impostor, registry.Registrations));
    }

    [Theory]
    [InlineData("https://login.example.net/common")]
    [InlineData("https://login.microsoftonline.com/common/oauth2/v2.0")]
    public void Msal_entries_must_use_the_entra_global_authority(string authority)
    {
        var registry = new OAuthProviderRegistry(Loader(), new AppConfiguration { CustomOAuthRegistrations = [CustomMicrosoft(authority)] });

        Assert.Null(registry.Find("my-entra-app"));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(CustomMicrosoft(authority), registry.Registrations));
    }

    [Fact]
    public void Validate_custom_accepts_a_genuine_entry_and_rejects_duplicates_http_and_custom_schemes()
    {
        var existing = Loader().Load(null);

        Assert.Null(OAuthRegistrationInspector.ValidateCustom(CustomMicrosoft(), existing));
        Assert.Null(OAuthRegistrationInspector.ValidateCustom(Registrations.Pkce(), existing));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(CustomMicrosoft() with { Id = "microsoft" }, existing));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(Registrations.Pkce() with { TokenEndpoint = new Uri("http://auth.example.net/token") }, existing));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(Registrations.Pkce() with { RedirectUris = [new Uri("com.example.app:/callback")] }, existing));
        Assert.NotNull(OAuthRegistrationInspector.ValidateCustom(CustomMicrosoft() with { ClientSecret = "not-allowed" }, existing));
    }

    [Fact]
    public void Describe_recipients_lists_every_host_that_receives_requests_or_tokens()
    {
        var pkce = Registrations.Pkce() with { RevocationEndpoint = new Uri("https://revoke.example.net/revoke") };

        var hosts = OAuthRegistrationInspector.DescribeRecipients(pkce);
        var microsoft = OAuthRegistrationInspector.DescribeRecipients(CustomMicrosoft());

        Assert.Equal("auth.example.net", hosts.AuthorizationHost);
        Assert.Equal("auth.example.net", hosts.TokenHost);
        Assert.Equal("revoke.example.net", hosts.RevocationHost);
        Assert.Equal(["imap.example.net"], hosts.ResourceHosts);
        Assert.Equal("login.microsoftonline.com", microsoft.AuthorizationHost);
        Assert.Equal("login.microsoftonline.com", microsoft.TokenHost);
        Assert.Equal(["outlook.office365.com"], microsoft.ResourceHosts);
    }
}
