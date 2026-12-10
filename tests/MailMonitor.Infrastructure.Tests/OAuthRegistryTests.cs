using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Tests;

public sealed class OAuthRegistryTests : IDisposable
{
    private const string MicrosoftClientId = "11111111-2222-3333-4444-555555555555";

    private readonly TempDirectory _temp = new();
    private readonly ListLogger<OAuthRegistryLoader> _logger = new();

    public void Dispose() => _temp.Dispose();

    private string ReleasePath => _temp.Combine("oauth-providers.json");

    private string LocalPath => _temp.Combine("oauth-providers.local.json");

    private OAuthRegistryLoader CreateLoader() => new(ReleasePath, LocalPath, _logger);

    private static OAuthProviderRegistration ById(IReadOnlyList<OAuthProviderRegistration> registrations, string id) =>
        Assert.Single(registrations, r => r.Id == id);

    private static OAuthProviderRegistration CustomRegistration(string id = "custom-idp") => new()
    {
        Id = id,
        DisplayName = "Custom",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = "abc",
        AuthorizationEndpoint = new Uri("https://login.example.org/auth"),
        TokenEndpoint = new Uri("https://login.example.org/token"),
        RedirectUris = [new Uri("http://127.0.0.1")],
        Resources =
        [
            new OAuthResource
            {
                Id = "imap",
                Protocols = [MailProtocol.Imap],
                AllowedHosts = ["imap.example.org"],
                Scopes = new OAuthScopeSets(["mail"], ["mail"]),
            },
        ],
        EmailDomains = ["example.org"],
        IsBuiltIn = true, // must be forced to false
    };

    [Fact]
    public void Built_in_entries_match_the_documented_values()
    {
        var registrations = CreateLoader().Load(null);

        Assert.Equal(["microsoft", "google"], registrations.Select(r => r.Id));
        Assert.All(registrations, r => Assert.True(r.IsBuiltIn));
        Assert.All(registrations, r => Assert.False(r.IsConfigured));

        var microsoft = ById(registrations, "microsoft");
        Assert.Equal(OAuthClientKind.Msal, microsoft.ClientKind);
        Assert.Equal("https://login.microsoftonline.com/common", microsoft.Authority);
        Assert.Equal(OAuthAccountTypes.Both, microsoft.AccountTypes);
        Assert.Equal([new Uri("http://localhost")], microsoft.RedirectUris); // broker URI omitted without client ID
        Assert.Equal(["outlook.com", "hotmail.com", "live.com", "msn.com"], microsoft.EmailDomains);
        var graph = microsoft.FindResource(MailProtocol.MicrosoftGraph)!;
        Assert.Equal("graph", graph.Id);
        Assert.Equal(["graph.microsoft.com"], graph.AllowedHosts);
        Assert.Equal(["https://graph.microsoft.com/Mail.Read"], graph.Scopes.For(AccessMode.ReadOnly));
        Assert.Equal(["https://graph.microsoft.com/Mail.ReadWrite"], graph.Scopes.For(AccessMode.Manage));
        var imap = microsoft.FindResource(MailProtocol.Imap)!;
        Assert.Equal("outlook-imap", imap.Id);
        Assert.Equal(["outlook.office365.com"], imap.AllowedHosts);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], imap.Scopes.ReadOnly);
        Assert.Equal(["https://outlook.office.com/IMAP.AccessAsUser.All"], imap.Scopes.Manage);
        var pop = microsoft.FindResource(MailProtocol.Pop3)!;
        Assert.Equal("outlook-pop", pop.Id);
        Assert.Equal(["https://outlook.office.com/POP.AccessAsUser.All"], pop.Scopes.Manage);

        var google = ById(registrations, "google");
        Assert.Equal(OAuthClientKind.NativeAppPkce, google.ClientKind);
        Assert.Equal(new Uri("https://accounts.google.com/o/oauth2/v2/auth"), google.AuthorizationEndpoint);
        Assert.Equal(new Uri("https://oauth2.googleapis.com/token"), google.TokenEndpoint);
        Assert.Equal(new Uri("https://oauth2.googleapis.com/revoke"), google.RevocationEndpoint);
        Assert.Equal([new Uri("http://127.0.0.1")], google.RedirectUris);
        Assert.Equal(["gmail.com", "googlemail.com"], google.EmailDomains);
        var gmailApi = google.FindResource(MailProtocol.GmailApi)!;
        Assert.Equal(["gmail.googleapis.com"], gmailApi.AllowedHosts);
        Assert.Equal(["https://www.googleapis.com/auth/gmail.readonly"], gmailApi.Scopes.ReadOnly);
        Assert.Equal(["https://www.googleapis.com/auth/gmail.modify"], gmailApi.Scopes.Manage);
        Assert.False(gmailApi.RequiresBroadScope);
        var gmailImap = google.FindResource(MailProtocol.Imap)!;
        Assert.Same(gmailImap, google.FindResource(MailProtocol.Pop3));
        Assert.Equal(["imap.gmail.com", "pop.gmail.com"], gmailImap.AllowedHosts);
        Assert.Equal(["https://mail.google.com/"], gmailImap.Scopes.ReadOnly);
        Assert.True(gmailImap.RequiresBroadScope);
    }

    [Fact]
    public void Registry_finds_by_id_and_email_domain()
    {
        var registry = new OAuthProviderRegistry(CreateLoader());

        Assert.Equal("microsoft", registry.Find("MICROSOFT")?.Id);
        Assert.Null(registry.Find("unknown"));
        Assert.Null(registry.Find(""));
        Assert.Equal("microsoft", registry.FindByEmailDomain("Someone@Hotmail.COM")?.Id);
        Assert.Equal("google", registry.FindByEmailDomain(" x@googlemail.com. ")?.Id);
        Assert.Null(registry.FindByEmailDomain("x@example.org"));
        Assert.Null(registry.FindByEmailDomain("not-an-address"));
        Assert.Null(registry.FindByEmailDomain("user@"));
        Assert.Null(registry.FindByEmailDomain(""));
    }

    [Fact]
    public void Release_override_sets_client_id_and_resolves_broker_redirect()
    {
        File.WriteAllText(ReleasePath, $$"""{ "providers": [ { "id": "microsoft", "clientId": "{{MicrosoftClientId}}" }, { "id": "google", "clientId": "g.apps.googleusercontent.com", "clientSecret": "GOCSPX-public" } ] }""");

        var registrations = CreateLoader().Load(null);

        var microsoft = ById(registrations, "microsoft");
        Assert.Equal(MicrosoftClientId, microsoft.ClientId);
        Assert.True(microsoft.IsConfigured);
        Assert.Equal(
            [new Uri("http://localhost"), new Uri("ms-appx-web://microsoft.aad.brokerplugin/" + MicrosoftClientId)],
            microsoft.RedirectUris);
        Assert.Equal("https://login.microsoftonline.com/common", microsoft.Authority);
        var google = ById(registrations, "google");
        Assert.Equal("GOCSPX-public", google.ClientSecret);
        Assert.True(google.IsBuiltIn);
        Assert.DoesNotContain("GOCSPX", string.Join('\n', _logger.Entries.Select(e => e.Message)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "id": "google", "clientId": "x", "tokenEndpoint": "https://evil.example.com/token" }""")]
    [InlineData("""{ "id": "google", "clientId": "x", "redirectUris": [ "http://127.0.0.1" ] }""")]
    [InlineData("""{ "id": "google", "clientId": "x", "resources": [] }""")]
    [InlineData("""{ "id": "google", "clientId": "x", "emailDomains": [ "evil.example" ] }""")]
    [InlineData("""{ "id": "google", "clientId": "bad id with spaces" }""")]
    public void Release_override_cannot_change_anything_but_client_identity(string entry)
    {
        File.WriteAllText(ReleasePath, $$"""{ "providers": [ {{entry}} ] }""");

        var google = ById(CreateLoader().Load(null), "google");

        Assert.Null(google.ClientId);
        Assert.Equal(new Uri("https://oauth2.googleapis.com/token"), google.TokenEndpoint);
        Assert.Equal(["gmail.com", "googlemail.com"], google.EmailDomains);
        Assert.True(_logger.HasLevel(LogLevel.Warning));
    }

    [Fact]
    public void Release_override_cannot_add_entries()
    {
        File.WriteAllText(ReleasePath, """
            { "providers": [ { "id": "extra", "displayName": "Extra", "clientKind": "NativeAppPkce",
              "authorizationEndpoint": "https://a.example.org/auth", "tokenEndpoint": "https://a.example.org/token",
              "redirectUris": [ "http://127.0.0.1" ],
              "resources": [ { "id": "r", "protocols": [ "Imap" ], "allowedHosts": [ "imap.example.org" ], "scopes": { "readOnly": [ "s" ], "manage": [ "s" ] } } ] } ] }
            """);

        Assert.Null(new OAuthProviderRegistry(CreateLoader()).Find("extra"));
    }

    [Fact]
    public void Local_override_can_add_valid_entries_and_override_client_ids()
    {
        File.WriteAllText(ReleasePath, $$"""{ "providers": [ { "id": "microsoft", "clientId": "{{MicrosoftClientId}}" } ] }""");
        File.WriteAllText(LocalPath, """
            { "providers": [
              { "id": "microsoft", "clientId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "tenant": "contoso.onmicrosoft.com" },
              { "id": "dev-idp", "displayName": "Dev", "clientKind": "NativeAppPkce", "clientId": "dev",
                "authorizationEndpoint": "https://a.example.org/auth", "tokenEndpoint": "https://a.example.org/token",
                "redirectUris": [ "http://[::1]", "http://localhost" ],
                "resources": [ { "id": "r", "protocols": [ "Pop3" ], "allowedHosts": [ "pop.example.org" ], "scopes": { "readOnly": [ "s" ], "manage": [ "s", "t" ] } } ],
                "emailDomains": [ "Example.ORG" ] }
            ] }
            """);

        var registry = new OAuthProviderRegistry(CreateLoader());

        var microsoft = registry.Find("microsoft")!;
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", microsoft.ClientId);
        Assert.Equal("contoso.onmicrosoft.com", microsoft.Tenant);
        var dev = registry.Find("dev-idp")!;
        Assert.False(dev.IsBuiltIn);
        Assert.Equal(["example.org"], dev.EmailDomains);
        Assert.Equal("dev-idp", registry.FindByEmailDomain("me@example.org")?.Id);
    }

    [Theory]
    [InlineData("\"authorizationEndpoint\": \"http://a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1\" ]", "\"imap.example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"http://evil.example.org\" ]", "\"imap.example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"https://127.0.0.1\" ]", "\"imap.example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1/a/../../b\" ]", "\"imap.example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1\" ]", "\"*.example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1\" ]", "\"10.0.0.1\"")]
    [InlineData("\"authorizationEndpoint\": \"https://a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1\" ]", "\"IMAP.Example.org\"")]
    [InlineData("\"authorizationEndpoint\": \"https://user:pw@a.example.org/auth\"", "\"redirectUris\": [ \"http://127.0.0.1\" ]", "\"imap.example.org\"")]
    public void Local_override_entries_failing_validation_are_rejected(string endpoint, string redirects, string host)
    {
        File.WriteAllText(LocalPath, $$"""
            { "providers": [ { "id": "dev-idp", "displayName": "Dev", "clientKind": "NativeAppPkce", "clientId": "dev",
              {{endpoint}}, "tokenEndpoint": "https://a.example.org/token", {{redirects}},
              "resources": [ { "id": "r", "protocols": [ "Imap" ], "allowedHosts": [ {{host}} ], "scopes": { "readOnly": [ "s" ], "manage": [ "s" ] } } ] } ] }
            """);

        var registrations = CreateLoader().Load(null);

        Assert.DoesNotContain(registrations, r => r.Id == "dev-idp");
        Assert.Equal(2, registrations.Count);
        Assert.True(_logger.HasLevel(LogLevel.Warning));
    }

    [Theory]
    [InlineData("{ \"providers\": [ /* comment */ ] }")]
    [InlineData("{ \"providers\": [ ], }")]
    [InlineData("not json")]
    [InlineData("{ \"providers\": [ { \"id\": \"google\", \"clientKind\": 1 } ] }")]
    public void Malformed_override_files_are_ignored(string content)
    {
        File.WriteAllText(LocalPath, content);

        var registrations = CreateLoader().Load(null);

        Assert.Equal(["microsoft", "google"], registrations.Select(r => r.Id));
        Assert.True(_logger.HasLevel(LogLevel.Warning));
    }

    [Fact]
    public void Custom_registrations_are_never_built_in_and_cannot_reuse_ids()
    {
        var configuration = new AppConfiguration
        {
            CustomOAuthRegistrations =
            [
                CustomRegistration(),
                CustomRegistration("microsoft"),
                CustomRegistration("custom-idp"), // duplicate of the first
                CustomRegistration("wild") with
                {
                    Resources = [CustomRegistration().Resources[0] with { AllowedHosts = ["*.example.org"] }],
                },
                CustomRegistration("plain-http") with { TokenEndpoint = new Uri("http://login.example.org/token") },
                CustomRegistration("no-scopes") with
                {
                    Resources = [CustomRegistration().Resources[0] with { Scopes = new OAuthScopeSets([], ["x"]) }],
                },
                CustomRegistration("msal-no-authority") with { ClientKind = OAuthClientKind.Msal },
                CustomRegistration("dup-resources") with
                {
                    Resources = [CustomRegistration().Resources[0], CustomRegistration().Resources[0] with { Protocols = [MailProtocol.Pop3] }],
                },
            ],
        };

        var registrations = CreateLoader().Load(configuration);

        Assert.Equal(["microsoft", "google", "custom-idp"], registrations.Select(r => r.Id));
        var custom = ById(registrations, "custom-idp");
        Assert.False(custom.IsBuiltIn);
        Assert.False(ById(registrations, "microsoft").IsConfigured);
    }

    [Fact]
    public void Custom_msal_registration_with_broker_redirect_is_accepted()
    {
        var configuration = new AppConfiguration
        {
            CustomOAuthRegistrations =
            [
                CustomRegistration("my-entra") with
                {
                    ClientKind = OAuthClientKind.Msal,
                    ClientId = MicrosoftClientId,
                    Authority = "https://login.microsoftonline.com/organizations",
                    AuthorizationEndpoint = null,
                    TokenEndpoint = null,
                    RedirectUris = [new Uri("http://localhost"), new Uri("ms-appx-web://microsoft.aad.brokerplugin/{clientId}")],
                },
            ],
        };

        var entra = ById(CreateLoader().Load(configuration), "my-entra");

        Assert.Equal(new Uri("ms-appx-web://microsoft.aad.brokerplugin/" + MicrosoftClientId), entra.RedirectUris[1]);
    }

    [Fact]
    public void Reload_replaces_the_snapshot_and_notifies()
    {
        var registry = new OAuthProviderRegistry(CreateLoader());
        var raised = 0;
        registry.Reloaded += (_, _) => raised++;

        registry.Reload(new AppConfiguration { CustomOAuthRegistrations = [CustomRegistration()] });

        Assert.Equal(1, raised);
        Assert.NotNull(registry.Find("custom-idp"));
        registry.Reload(new AppConfiguration());
        Assert.Null(registry.Find("custom-idp"));
    }

    [Theory]
    [InlineData("http://127.0.0.1", true)]
    [InlineData("http://127.0.0.1/", true)]
    [InlineData("http://[::1]", true)]
    [InlineData("http://localhost", true)]
    [InlineData("http://localhost/callback", false)]
    [InlineData("http://localhost?x=1", false)]
    [InlineData("http://localhost.example.com", false)]
    [InlineData("http://127.0.0.2", false)]
    [InlineData("https://127.0.0.1", false)]
    [InlineData("http://user@127.0.0.1", false)]
    public void Loopback_redirect_rules(string uri, bool expected) =>
        Assert.Equal(expected, OAuthRegistrationValidator.IsLoopbackRedirect(new Uri(uri)));

    [Theory]
    [InlineData("imap.example.org", true)]
    [InlineData("Imap.example.org", false)]
    [InlineData("*.example.org", false)]
    [InlineData("example", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("-bad.example.org", false)]
    [InlineData("imap.example.org:993", false)]
    public void Host_name_rules(string host, bool expected) =>
        Assert.Equal(expected, OAuthRegistrationValidator.IsValidHostName(host));
}
