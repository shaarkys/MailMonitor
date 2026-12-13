using MailMonitor.Core.AccountSetup;
using MailMonitor.Infrastructure.AccountDiscovery;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.DependencyInjection;
using static MailMonitor.Infrastructure.Tests.AccountDiscovery.AutoconfigXml;

namespace MailMonitor.Infrastructure.Tests.AccountDiscovery;

public sealed class AccountDiscoveryRegistrationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Add_account_discovery_registers_the_service_and_a_hardened_http_client()
    {
        var paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));
        var services = new ServiceCollection().AddMailMonitorInfrastructure(paths).AddAccountDiscovery();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.IsType<AccountDiscoveryService>(provider.GetRequiredService<IAccountDiscoveryService>());
        Assert.IsType<DnsClientMxResolver>(provider.GetRequiredService<IMxResolver>());
        Assert.NotEmpty(provider.GetRequiredService<IProviderPresetCatalog>().Presets);

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(AccountDiscoveryService.HttpClientName);
        Assert.Equal("Product", client.DefaultRequestHeaders.UserAgent.ToString());
        Assert.True(client.Timeout > DiscoveryHttpFetcher.RequestTimeout);
        Assert.True(client.Timeout <= TimeSpan.FromSeconds(60));

        // Walk the handler pipeline down to the primary handler and check the redirect/cookie policy.
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(AccountDiscoveryService.HttpClientName);
        HttpMessageHandler? current = handler;
        while (current is DelegatingHandler delegating)
        {
            current = delegating.InnerHandler;
        }

        var primary = Assert.IsType<SocketsHttpHandler>(current);
        Assert.False(primary.AllowAutoRedirect);
        Assert.False(primary.UseCookies);
        Assert.Null(primary.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public async Task Internationalized_domains_are_queried_in_punycode_only()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml("https://autoconfig.xn--bcher-kva.example/mail/config-v1.1.xml",
            Document(Server("imap", "imap.xn--bcher-kva.example", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("jan@BÜCHER.example", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("xn--bcher-kva.example", result.Domain);
        Assert.Equal("jan@xn--bcher-kva.example", result.EmailAddress);
        Assert.Equal(["xn--bcher-kva.example"], harness.Mx.Queries);
        Assert.All(harness.Http.Requests, r => Assert.Contains("xn--bcher-kva.example", r.Host, StringComparison.Ordinal));
        var candidate = result.Candidates[0];
        Assert.Equal("imap.xn--bcher-kva.example", candidate.Server!.Host);
        Assert.False(candidate.IsHostOutsideEmailDomain);
        Assert.True(candidate.Recommended);
    }

    [Fact]
    public async Task Upper_case_preset_domain_is_recognized_without_network_access()
    {
        var harness = new DiscoveryHarness();

        var result = await harness.Service.DiscoverAsync("uzivatel@SEZNAM.CZ", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("seznam", result.RecognizedProviderId);
        Assert.Empty(harness.Http.Requests);
        var imap = Assert.Single(result.Candidates, c => c.Protocol == Core.Accounts.MailProtocol.Imap);
        Assert.Equal("imap.seznam.cz", imap.Server!.Host);
        Assert.Equal("uzivatel@seznam.cz", imap.UserName);
        // The fake registry has no "seznam" entry, so OAuth must not be offered.
        Assert.DoesNotContain(Core.Accounts.AuthenticationKind.OAuth2, imap.SupportedAuthentication);
        Assert.True(imap.Recommended);
        var pop = Assert.Single(result.Candidates, c => c.Protocol == Core.Accounts.MailProtocol.Pop3);
        Assert.Equal(TimeSpan.FromSeconds(300), pop.MinimumPollInterval);
    }
}
