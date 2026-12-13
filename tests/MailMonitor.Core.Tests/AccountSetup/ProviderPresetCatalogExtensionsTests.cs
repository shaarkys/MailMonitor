using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using Xunit;

namespace MailMonitor.Core.Tests.AccountSetup;

public sealed class ProviderPresetCatalogExtensionsTests
{
    private static readonly Catalog Empty = new([]);

    [Theory]
    [InlineData("outlook.office365.com")]
    [InlineData("OUTLOOK.Office365.COM.")]
    [InlineData("  outlook.office365.com  ")]
    [InlineData("office365.com")]
    [InlineData("smtp.office365.com")]
    [InlineData("eur.outlook.office365.com")]
    [InlineData("imap-mail.outlook.com")]
    [InlineData("pop-mail.outlook.com")]
    [InlineData("imap.outlook.com")]
    [InlineData("outlook.com")]
    [InlineData("pop3.live.hotmail.com")]
    [InlineData("hotmail.com")]
    [InlineData("outlook.office.com")]
    [InlineData("Outlook.Office.com.")]
    public void MicrosoftHostedMailboxHosts_AreOAuthOnly_EvenWithoutPresets(string host)
    {
        Assert.True(Empty.IsOAuthOnlyHost(host));
    }

    [Theory]
    [InlineData("office365.com.evil.example")]
    [InlineData("outlook.com.evil.example")]
    [InlineData("notoutlook.com")]
    [InlineData("myoffice365.com")]
    [InlineData("fakehotmail.com")]
    [InlineData("outlook-office365.com")]
    [InlineData("office.com")]
    [InlineData("mail.office.com")]
    [InlineData("imap.example.com")]
    [InlineData("imap.gmail.com")]
    [InlineData("exchange.contoso.com")]
    public void OtherHosts_AreNotOAuthOnly(string host)
    {
        Assert.False(Empty.IsOAuthOnlyHost(host));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    public void MissingHost_IsNotOAuthOnly(string? host)
    {
        Assert.False(Empty.IsOAuthOnlyHost(host));
    }

    [Fact]
    public void NullCatalog_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ProviderPresetCatalogExtensions.IsOAuthOnlyHost(null!, "outlook.office365.com"));
    }

    [Fact]
    public void VerifiedPresetHost_WithOnlyOAuthServers_IsOAuthOnly()
    {
        var catalog = new Catalog([Preset("oauth-provider", verified: true, ("mail.oauth.example", [AuthenticationKind.OAuth2]))]);

        Assert.True(catalog.IsOAuthOnlyHost("mail.oauth.example"));
        Assert.True(catalog.IsOAuthOnlyHost("MAIL.oauth.example."));
        Assert.False(catalog.IsOAuthOnlyHost("other.oauth.example"));
    }

    [Fact]
    public void VerifiedPresetHost_ThatAlsoAllowsPasswords_IsNotOAuthOnly()
    {
        var catalog = new Catalog([Preset("mixed", verified: true, ("mail.mixed.example", [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword]))]);

        Assert.False(catalog.IsOAuthOnlyHost("mail.mixed.example"));
    }

    [Fact]
    public void UnverifiedPreset_DoesNotMakeAHostOAuthOnly()
    {
        var catalog = new Catalog([Preset("unverified", verified: false, ("mail.unverified.example", [AuthenticationKind.OAuth2]))]);

        Assert.False(catalog.IsOAuthOnlyHost("mail.unverified.example"));
    }

    [Fact]
    public void MicrosoftHost_StaysOAuthOnly_EvenIfAPresetClaimsPasswordsThere()
    {
        // A tampered or mistaken catalog entry must not re-enable passwords for Microsoft-hosted mailboxes.
        var catalog = new Catalog([Preset("tampered", verified: true, ("outlook.office365.com", [AuthenticationKind.Password]))]);

        Assert.True(catalog.IsOAuthOnlyHost("outlook.office365.com"));
    }

    private static ProviderPreset Preset(string id, bool verified, params (string Host, AuthenticationKind[] Auth)[] servers) => new()
    {
        Id = id,
        DisplayName = id,
        Domains = [id + ".example"],
        IncomingServers =
        [
            .. servers.Select(s => new PresetIncomingServer
            {
                Protocol = MailProtocol.Imap,
                Endpoint = new ServerEndpoint(s.Host, 993, TransportSecurity.ImplicitTls),
                Authentication = s.Auth,
                UserNameTemplate = "%EMAILADDRESS%",
            }),
        ],
        VerifiedOn = new DateOnly(2026, 12, 1),
        SourceUrls = ["https://example.com/help"],
        IsVerified = verified,
    };

    private sealed class Catalog(IReadOnlyList<ProviderPreset> presets) : IProviderPresetCatalog
    {
        public IReadOnlyList<ProviderPreset> Presets { get; } = presets;

        public ProviderPreset? Find(string presetId) => Presets.FirstOrDefault(p => p.Id == presetId);

        public ProviderPreset? FindByDomain(string asciiDomain) => Presets.FirstOrDefault(p => p.Domains.Contains(asciiDomain));

        public ProviderPreset? FindByMxHost(string mxHost) => Presets.FirstOrDefault(p => p.MatchesMxHost(mxHost));
    }
}
