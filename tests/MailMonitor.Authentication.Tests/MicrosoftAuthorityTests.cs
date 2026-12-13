using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication.Tests;

public sealed class MicrosoftAuthorityTests
{
    [Theory]
    [InlineData("https://login.microsoftonline.com/common", OAuthAccountTypes.Both, null, "https://login.microsoftonline.com/common/")]
    [InlineData("https://login.microsoftonline.com/common/", OAuthAccountTypes.Personal, null, "https://login.microsoftonline.com/consumers/")]
    [InlineData("https://login.microsoftonline.com/common", OAuthAccountTypes.WorkOrSchool, null, "https://login.microsoftonline.com/organizations/")]
    [InlineData("https://login.microsoftonline.com/common", OAuthAccountTypes.Both, "contoso.example", "https://login.microsoftonline.com/contoso.example/")]
    [InlineData("https://login.microsoftonline.com/AAAA0000-0000-0000-0000-000000000000", OAuthAccountTypes.Both, null, "https://login.microsoftonline.com/aaaa0000-0000-0000-0000-000000000000/")]
    public void Resolves_the_effective_authority(string authority, OAuthAccountTypes types, string? tenant, string expected)
    {
        var registration = Registrations.Microsoft() with { Authority = authority, AccountTypes = types, Tenant = tenant };

        Assert.Equal(new Uri(expected), MicrosoftAuthority.Resolve(registration));
    }

    [Theory]
    [InlineData("https://login.example.net/common")]
    [InlineData("http://login.microsoftonline.com/common")]
    [InlineData("https://login.microsoftonline.com:8443/common")]
    [InlineData("https://login.microsoftonline.com/common/v2.0")]
    [InlineData("https://login.microsoftonline.com/")]
    [InlineData("https://user@login.microsoftonline.com/common")]
    [InlineData("not a uri")]
    public void Rejects_authorities_outside_the_entra_global_cloud(string authority)
    {
        var ex = Assert.Throws<TokenAcquisitionException>(() => MicrosoftAuthority.Resolve(Registrations.Microsoft() with { Authority = authority }));

        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
    }

    [Fact]
    public void Missing_client_id_is_not_configured()
    {
        var ex = Assert.Throws<TokenAcquisitionException>(() => MicrosoftAuthority.CreateKey(Registrations.Microsoft(clientId: null)));

        Assert.Equal(TokenFailureKind.NotConfigured, ex.Kind);
    }
}
