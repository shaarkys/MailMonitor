using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Infrastructure.AccountDiscovery;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Tests.AccountDiscovery;

public sealed class ProviderPresetCatalogTests
{
    private static ProviderPresetCatalog Embedded => DiscoveryHarness.Presets;

    [Fact]
    public void Embedded_bundle_loads_every_preset_without_rejections()
    {
        var logger = new ListLogger<ProviderPresetCatalog>();
        var catalog = new ProviderPresetCatalog(logger);

        Assert.Equal(
            ["outlook-com", "microsoft-365", "gmail", "google-workspace", "yahoo", "icloud", "gmx", "gmx-com", "fastmail", "seznam"],
            catalog.Presets.Select(p => p.Id));
        Assert.False(logger.HasLevel(LogLevel.Warning), logger.AllText);
        Assert.All(catalog.Presets, p =>
        {
            Assert.True(p.IsVerified);
            Assert.NotEmpty(p.SourceUrls);
            Assert.All(p.SourceUrls, u => Assert.StartsWith("https://", u, StringComparison.Ordinal));
            Assert.All(p.IncomingServers, s => Assert.Equal(TransportSecurity.ImplicitTls, s.Endpoint.Security));
            Assert.All(p.Notes, n => Assert.Contains(n, DiscoveryNoteKeys.All));
        });
    }

    [Theory]
    [InlineData("gmail.com", "gmail")]
    [InlineData("GoogleMail.COM", "gmail")]
    [InlineData("hotmail.com", "outlook-com")]
    [InlineData("seznam.cz", "seznam")]
    [InlineData("email.cz", "seznam")]
    [InlineData("gmx.de", "gmx")]
    [InlineData("gmx.com", "gmx-com")]
    [InlineData("me.com", "icloud")]
    [InlineData("example.com", null)]
    [InlineData("sub.gmail.com", null)]
    public void Finds_presets_by_exact_domain_case_insensitively(string domain, string? expected)
    {
        Assert.Equal(expected, Embedded.FindByDomain(domain)?.Id);
    }

    [Theory]
    [InlineData("contoso-com.mail.protection.outlook.com", "microsoft-365")]
    [InlineData("contoso-com.o-v1.mx.microsoft", "microsoft-365")]
    [InlineData("eur.olc.protection.outlook.com", "outlook-com")]
    [InlineData("smtp.google.com", "google-workspace")]
    [InlineData("aspmx.l.google.com", "google-workspace")]
    [InlineData("alt1.aspmx.l.google.com", "google-workspace")]
    [InlineData("gmail-smtp-in.l.google.com", "gmail")]
    [InlineData("mx1.seznam.cz", "seznam")]
    [InlineData("mx00.emig.gmx.net", "gmx")]
    [InlineData("mx01.gmx.net", "gmx-com")]
    [InlineData("in2-smtp.messagingengine.com", "fastmail")]
    [InlineData("mx02.mail.icloud.com", "icloud")]
    [InlineData("mail.protection.outlook.com", null)]
    [InlineData("mail.protection.outlook.com.evil.example", null)]
    [InlineData("notsmtp.google.com.example", null)]
    [InlineData("mx.example.net", null)]
    public void Finds_presets_by_mx_host(string mxHost, string? expected)
    {
        Assert.Equal(expected, Embedded.FindByMxHost(mxHost)?.Id);
    }

    [Fact]
    public void Preset_details_match_the_verified_documentation()
    {
        var seznam = Embedded.Find("seznam")!;
        var pop = Assert.Single(seznam.IncomingServers, s => s.Protocol == MailProtocol.Pop3);
        Assert.Equal(new ServerEndpoint("pop3.seznam.cz", 995, TransportSecurity.ImplicitTls), pop.Endpoint);
        Assert.Equal(TimeSpan.FromSeconds(300), pop.MinimumPollInterval);
        Assert.DoesNotContain(AuthenticationKind.OAuth2, pop.Authentication);
        Assert.Equal(MailProtocol.Imap, seznam.IncomingServers[0].Protocol);

        var icloud = Embedded.Find("icloud")!;
        var imap = Assert.Single(icloud.IncomingServers);
        Assert.Equal("%EMAILLOCALPART%", imap.UserNameTemplate);
        Assert.Equal([AuthenticationKind.AppPassword], imap.Authentication);

        var outlook = Embedded.Find("outlook-com")!;
        Assert.All(outlook.IncomingServers, s => Assert.Equal([AuthenticationKind.OAuth2], s.Authentication));
        Assert.Equal("microsoft", outlook.OAuthRegistrationId);
        Assert.Equal(new DateOnly(2026, 12, 9), outlook.VerifiedOn);
    }

    private static ProviderPresetCatalog Load(string json, ListLogger<ProviderPresetCatalog> logger) =>
        new(new MemoryStream(Encoding.UTF8.GetBytes(json)), logger);

    private static string Bundle(string provider) => $$"""{ "schemaVersion": 1, "bundleVersion": 1, "providers": [ {{provider}} ] }""";

    private static string Provider(string id = "gmx", string host = "imap.gmx.net", string security = "tls", string auth = "\"password\"", string extra = "") => $$"""
        {
          "id": "{{id}}", "displayName": "X", "domains": [ "gmx.net" ], "mxSuffixes": [],
          "incoming": [ { "protocol": "imap", "host": "{{host}}", "port": 993, "security": "{{security}}", "auth": [ {{auth}} ], "username": "%EMAILADDRESS%", "default": true } ],
          "requiresAppPassword": false, "notes": [], "sources": [ "https://example.org/source" ], "verifiedOn": "2026-12-09", "verified": true{{extra}}
        }
        """;

    [Fact]
    public void Valid_custom_bundle_loads()
    {
        var logger = new ListLogger<ProviderPresetCatalog>();
        var catalog = Load(Bundle(Provider()), logger);
        Assert.Equal("gmx", Assert.Single(catalog.Presets).Id);
    }

    [Theory]
    [InlineData("gmx", "imap.attacker.example", "tls", "\"password\"")]
    [InlineData("gmx", "192.0.2.1", "tls", "\"password\"")]
    [InlineData("gmx", "imap.gmx.net", "none", "\"password\"")]
    [InlineData("gmx", "imap.gmx.net", "auto", "\"password\"")]
    [InlineData("gmx", "imap.gmx.net", "tls", "\"oauth2\"")]
    [InlineData("gmx", "imap.gmx.net", "tls", "\"ntlm\"")]
    [InlineData("unknown-provider", "imap.gmx.net", "tls", "\"password\"")]
    public void Tampered_entries_are_rejected_and_logged(string id, string host, string security, string auth)
    {
        var logger = new ListLogger<ProviderPresetCatalog>();
        var catalog = Load(Bundle(Provider(id, host, security, auth)), logger);
        Assert.Empty(catalog.Presets);
        Assert.True(logger.HasLevel(LogLevel.Warning));
    }

    [Theory]
    [InlineData("{ \"schemaVersion\": 2, \"providers\": [] }")]
    [InlineData("{ \"schemaVersion\": 1, \"providers\": [] /* comment */ }")]
    [InlineData("{ \"schemaVersion\": 1, \"providers\": [], \"unexpected\": true }")]
    [InlineData("not json")]
    public void Invalid_bundles_fail_closed(string json)
    {
        Assert.Throws<InvalidDataException>(() => Load(json, new ListLogger<ProviderPresetCatalog>()));
    }

    [Fact]
    public void Unverified_flag_is_preserved()
    {
        var catalog = Load(Bundle(Provider().Replace("\"verified\": true", "\"verified\": false", StringComparison.Ordinal)), new ListLogger<ProviderPresetCatalog>());
        Assert.False(Assert.Single(catalog.Presets).IsVerified);
    }
}
