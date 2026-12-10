using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Security.Tokens;

namespace MailMonitor.Security.Tests;

public sealed class TokenAudienceGuardTests
{
    private static OAuthResource Resource(params string[] hosts) => new()
    {
        Id = "outlook-imap",
        Protocols = [MailProtocol.Imap],
        AllowedHosts = hosts,
        Scopes = new OAuthScopeSets(["scope"], ["scope"]),
    };

    [Theory]
    [InlineData("outlook.office365.com")]
    [InlineData("OUTLOOK.Office365.COM")]
    [InlineData("outlook.office365.com.")]
    [InlineData("  outlook.office365.com ")]
    public void ExactHost_IsAllowed(string host)
    {
        Assert.True(TokenAudienceGuard.IsHostAllowed(Resource("outlook.office365.com"), host));
        TokenAudienceGuard.EnsureHostAllowed(Resource("outlook.office365.com"), host);
    }

    [Theory]
    [InlineData("evil-outlook.office365.com")]
    [InlineData("sub.outlook.office365.com")]
    [InlineData("outlook.office365.com.evil.example")]
    [InlineData("office365.com")]
    [InlineData("outlook.office365.com:993")]
    [InlineData("outlook.office365.com..")]
    [InlineData("оutlook.office365.com")] // Cyrillic "о"
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("52.97.1.1")]
    [InlineData("user@outlook.office365.com")]
    public void OtherHosts_AreRejected(string host)
    {
        var resource = Resource("outlook.office365.com");
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, host));
        var ex = Assert.Throws<TokenAudienceViolationException>(() => TokenAudienceGuard.EnsureHostAllowed(resource, host));
        Assert.Equal("outlook-imap", ex.ResourceId);
    }

    [Fact]
    public void WildcardEntries_NeverMatch()
    {
        var resource = Resource("*.office365.com", ".office365.com");
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, "outlook.office365.com"));
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, "*.office365.com"));
    }

    [Fact]
    public void IdnHosts_MatchInUnicodeOrPunycodeForm()
    {
        var resource = Resource("bücher.example");
        Assert.True(TokenAudienceGuard.IsHostAllowed(resource, "xn--bcher-kva.example"));
        Assert.True(TokenAudienceGuard.IsHostAllowed(resource, "BÜCHER.example"));
        Assert.True(TokenAudienceGuard.IsHostAllowed(Resource("xn--bcher-kva.example"), "bücher.example"));
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, "bucher.example"));
    }

    [Fact]
    public void IpLiterals_AreAllowedOnlyWhenListed()
    {
        var resource = Resource("10.0.0.1", "::1");
        Assert.True(TokenAudienceGuard.IsHostAllowed(resource, "10.0.0.1"));
        Assert.True(TokenAudienceGuard.IsHostAllowed(resource, "[::1]"));
        Assert.True(TokenAudienceGuard.IsHostAllowed(resource, "0:0:0:0:0:0:0:1"));
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, "10.0.0.2"));
        Assert.False(TokenAudienceGuard.IsHostAllowed(resource, "167772161")); // 10.0.0.1 as a single number
        Assert.False(TokenAudienceGuard.IsHostAllowed(Resource("localhost"), "127.0.0.1"));
    }

    [Fact]
    public void ExceptionMessage_EscapesHostileHost()
    {
        var ex = Assert.Throws<TokenAudienceViolationException>(
            () => TokenAudienceGuard.EnsureHostAllowed(Resource("a.example"), "evil‮.example\r\nInjected: header"));
        Assert.DoesNotContain('‮', ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
    }

    [Fact]
    public void NullResource_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => TokenAudienceGuard.IsHostAllowed(null!, "a.example"));
    }
}
