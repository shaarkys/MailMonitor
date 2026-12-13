using System.Net;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Infrastructure.AccountDiscovery;
using MailMonitor.Infrastructure.OAuth;
using static MailMonitor.Infrastructure.Tests.AccountDiscovery.AutoconfigXml;

namespace MailMonitor.Infrastructure.Tests.AccountDiscovery;

public sealed class AccountDiscoveryServiceTests
{
    private const string AutoconfigUrl = "https://autoconfig.example.com/mail/config-v1.1.xml";
    private const string WellKnownUrl = "https://example.com/.well-known/autoconfig/mail/config-v1.1.xml";
    private const string IspdbUrl = "https://autoconfig.thunderbird.net/v1.1/example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DiscoveryStep Step(AccountDiscoveryResult result, DiscoverySource source) =>
        result.Steps.First(s => s.Source == source);

    // ---- Validation ----------------------------------------------------------------------------

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("secret.person@[192.0.2.1]")]
    [InlineData("")]
    public async Task Malformed_addresses_throw_without_echoing_the_input(string input)
    {
        var harness = new DiscoveryHarness();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.DiscoverAsync(input, AccountDiscoveryOptions.Default, Ct));
        Assert.DoesNotContain("secret.person", ex.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(121)]
    public async Task Invalid_timeouts_are_rejected(int seconds)
    {
        var harness = new DiscoveryHarness();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Service.DiscoverAsync(
            "user@example.com", new AccountDiscoveryOptions { Timeout = TimeSpan.FromSeconds(seconds) }, Ct));
    }

    // ---- Presets and registry ------------------------------------------------------------------

    [Fact]
    public async Task Verified_preset_answers_without_any_network_lookup()
    {
        var harness = new DiscoveryHarness(new FakeOAuthRegistry(FakeOAuthRegistry.Microsoft(), FakeOAuthRegistry.Google("client-id")));

        var result = await harness.Service.DiscoverAsync("Someone@GMAIL.com", AccountDiscoveryOptions.Default with { AllowIspdbLookup = true }, Ct);

        Assert.Empty(harness.Http.Requests);
        Assert.Empty(harness.Mx.Queries);
        Assert.Equal("Someone@gmail.com", result.EmailAddress);
        Assert.Equal("gmail.com", result.Domain);
        Assert.Equal("gmail", result.RecognizedProviderId);
        Assert.Equal("google", result.OAuthRegistrationId);
        Assert.Equal(
            [MailProtocol.GmailApi, MailProtocol.Imap, MailProtocol.Pop3],
            result.Candidates.Select(c => c.Protocol));
        Assert.All(result.Candidates, c => Assert.Equal(DiscoverySource.BuiltInPreset, c.Source));
        Assert.All(result.Candidates, c => Assert.True(c.IsVerified));
        Assert.True(result.Candidates[0].Recommended);
        Assert.Single(result.Candidates, c => c.Recommended);

        var imap = result.Candidates[1];
        Assert.Equal(new ServerEndpoint("imap.gmail.com", 993, TransportSecurity.ImplicitTls), imap.Server);
        Assert.Equal([AuthenticationKind.OAuth2, AuthenticationKind.AppPassword], imap.SupportedAuthentication);
        Assert.Equal("google", imap.OAuthRegistrationId);
        Assert.True(imap.RequiresAppPassword);
        Assert.Equal("https://support.google.com/accounts/answer/185833", imap.HelpUrl);
        Assert.Equal("Someone@gmail.com", imap.UserName);
        Assert.Contains(DiscoveryNoteKeys.OAuthBroadScope, imap.Notes);

        Assert.Equal(DiscoveryStepDetails.NotNeededVerifiedPreset, Step(result, DiscoverySource.MxHeuristic).Detail);
        Assert.Equal(DiscoveryStepDetails.NotNeededVerifiedPreset, Step(result, DiscoverySource.DomainAutoconfig).Detail);
        Assert.Equal(DiscoveryStepDetails.NotNeededVerifiedPreset, Step(result, DiscoverySource.Ispdb).Detail);
    }

    [Fact]
    public async Task Oauth_only_provider_without_client_registration_is_not_recommended()
    {
        var harness = new DiscoveryHarness();

        var result = await harness.Service.DiscoverAsync("user@hotmail.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("outlook-com", result.RecognizedProviderId);
        Assert.Equal("microsoft", result.OAuthRegistrationId);
        Assert.Equal([MailProtocol.MicrosoftGraph, MailProtocol.Imap, MailProtocol.Pop3], result.Candidates.Select(c => c.Protocol));
        Assert.All(result.Candidates, c => Assert.Equal([AuthenticationKind.OAuth2], c.SupportedAuthentication));
        Assert.All(result.Candidates, c => Assert.Contains(DiscoveryNoteKeys.OAuthNotConfigured, c.Notes));
        Assert.DoesNotContain(result.Candidates, c => c.Recommended);
    }

    [Fact]
    public async Task Configured_microsoft_registration_recommends_graph()
    {
        var harness = new DiscoveryHarness(new FakeOAuthRegistry(FakeOAuthRegistry.Microsoft("client-id")));

        var result = await harness.Service.DiscoverAsync("user@outlook.com", AccountDiscoveryOptions.Default, Ct);

        var first = result.Candidates[0];
        Assert.Equal(MailProtocol.MicrosoftGraph, first.Protocol);
        Assert.Null(first.Server);
        Assert.True(first.Recommended);
        Assert.Contains(DiscoveryNoteKeys.OutlookEnableImapPop, result.Candidates[1].Notes);
    }

    [Fact]
    public async Task Oauth_is_dropped_when_the_registry_lacks_the_presets_registration()
    {
        // Seznam's preset lists oauth2 with registration "seznam", which the registry does not contain.
        var harness = new DiscoveryHarness();

        var result = await harness.Service.DiscoverAsync("uzivatel@seznam.cz", AccountDiscoveryOptions.Default, Ct);

        Assert.Null(result.OAuthRegistrationId);
        var imap = result.Candidates[0];
        Assert.Equal(MailProtocol.Imap, imap.Protocol);
        Assert.Equal([AuthenticationKind.AppPassword, AuthenticationKind.Password], imap.SupportedAuthentication);
        Assert.Null(imap.OAuthRegistrationId);
        Assert.True(imap.Recommended);
        var pop = result.Candidates[1];
        Assert.Equal(TimeSpan.FromMinutes(5), pop.MinimumPollInterval);
        Assert.False(pop.RequiresAppPassword);
    }

    [Fact]
    public async Task Username_template_uses_the_local_part_for_icloud()
    {
        var harness = new DiscoveryHarness();
        var result = await harness.Service.DiscoverAsync("john.appleseed@icloud.com", AccountDiscoveryOptions.Default, Ct);

        var imap = Assert.Single(result.Candidates);
        Assert.Equal("%EMAILLOCALPART%", imap.UserNameTemplate);
        Assert.Equal("john.appleseed", imap.UserName);
        Assert.Contains(DiscoveryNoteKeys.ICloudNoPop, imap.Notes);
    }

    [Fact]
    public async Task Built_in_registry_email_domains_map_to_registrations()
    {
        var loader = new OAuthRegistryLoader(null, null, new ListLogger<OAuthRegistryLoader>());
        var harness = new DiscoveryHarness(new OAuthProviderRegistry(loader));

        var microsoft = await harness.Service.DiscoverAsync("a@live.com", AccountDiscoveryOptions.Default, Ct);
        var google = await harness.Service.DiscoverAsync("a@googlemail.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("microsoft", microsoft.OAuthRegistrationId);
        Assert.Equal("google", google.OAuthRegistrationId);
        Assert.Equal(DiscoveryStepOutcome.Found, Step(microsoft, DiscoverySource.OAuthRegistry).Outcome);
    }

    [Fact]
    public async Task Registry_only_domain_yields_api_candidates_and_continues_discovery()
    {
        var corp = FakeOAuthRegistry.Microsoft("client-id") with { Id = "corp", EmailDomains = ["example.com"], IsBuiltIn = false };
        var harness = new DiscoveryHarness(new FakeOAuthRegistry(corp));
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("corp", result.OAuthRegistrationId);
        Assert.Null(result.RecognizedProviderId);
        var api = result.Candidates[0];
        Assert.Equal(DiscoverySource.OAuthRegistry, api.Source);
        Assert.Equal(MailProtocol.MicrosoftGraph, api.Protocol);
        Assert.False(api.IsVerified);
        Assert.False(api.Recommended);
        Assert.Contains(result.Candidates, c => c.Source == DiscoverySource.DomainAutoconfig);
    }

    // ---- Domain autoconfig ---------------------------------------------------------------------

    [Fact]
    public async Task Domain_autoconfig_is_https_only_and_sends_no_address_by_default()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(
            Server("pop3", "pop.example.com", 995, "SSL"),
            Server("imap", "imap.example.com", 143, "STARTTLS", user: "%EMAILLOCALPART%"),
            Server("imap", "imap.example.com", 993, "SSL", user: "%EMAILLOCALPART%")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var request = Assert.Single(harness.Http.Requests);
        Assert.Equal(new Uri(AutoconfigUrl), request);
        Assert.Equal(string.Empty, request.Query);
        Assert.All(harness.Factory.RequestedNames, n => Assert.Equal(AccountDiscoveryService.HttpClientName, n));
        Assert.DoesNotContain(harness.Http.Requests, r => r.Host.Contains("thunderbird", StringComparison.Ordinal));

        // IMAP before POP3, implicit TLS before STARTTLS.
        Assert.Collection(result.Candidates,
            c =>
            {
                Assert.Equal(new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls), c.Server);
                Assert.Equal("user", c.UserName);
                Assert.Equal(DiscoverySource.DomainAutoconfig, c.Source);
                Assert.Equal([AuthenticationKind.Password], c.SupportedAuthentication);
                Assert.False(c.IsVerified);
                Assert.True(c.Recommended);
                Assert.Contains(DiscoveryNoteKeys.DomainAsserted, c.Notes);
            },
            c =>
            {
                Assert.Equal(TransportSecurity.StartTlsRequired, c.Server!.Security);
                Assert.Contains(DiscoveryNoteKeys.StartTlsOnly, c.Notes);
                Assert.False(c.Recommended);
            },
            c => Assert.Equal(MailProtocol.Pop3, c.Protocol));

        Assert.Equal(DiscoveryStepOutcome.Found, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
        Assert.Equal(DiscoveryStepDetails.NotNeededEarlierSource, Step(result, DiscoverySource.WellKnownAutoconfig).Detail);
        Assert.Equal(DiscoveryStepDetails.DisabledByOptions, Step(result, DiscoverySource.Ispdb).Detail);
        Assert.Equal(DiscoveryStepOutcome.Skipped, Step(result, DiscoverySource.Guess).Outcome);
    }

    [Fact]
    public async Task Well_known_location_is_tried_after_the_autoconfig_host()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(WellKnownUrl, Document(Server("imap", "mail.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal([new Uri(AutoconfigUrl), new Uri(WellKnownUrl)], harness.Http.Requests);
        Assert.Equal(DiscoveryStepOutcome.NotFound, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
        Assert.Equal("http-status-404", Step(result, DiscoverySource.DomainAutoconfig).Detail);
        Assert.Equal(DiscoverySource.WellKnownAutoconfig, result.Candidates[0].Source);
    }

    [Fact]
    public async Task Email_address_parameter_is_sent_only_when_opted_in()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(WellKnownUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default with { SendEmailAddressToAutoconfig = true }, Ct);

        Assert.All(harness.Http.Requests, r => Assert.Equal("?emailaddress=user%40example.com", r.Query));
        Assert.All(result.Steps, s => Assert.DoesNotContain("user", s.Target, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Plain_only_autoconfig_offers_nothing_but_unrecommended_guesses()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 143, "plain"), Server("pop3", "pop.example.com", 110, "plain")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Contains(result.Steps, s => s.Source == DiscoverySource.DomainAutoconfig && s.Detail == DiscoveryStepDetails.PlainSocketDropped);
        Assert.Contains(result.Steps, s => s.Source == DiscoverySource.DomainAutoconfig && s.Detail == DiscoveryStepDetails.NoUsableServers);
        Assert.All(result.Candidates, c =>
        {
            Assert.Equal(DiscoverySource.Guess, c.Source);
            Assert.False(c.Recommended);
            Assert.Equal(TransportSecurity.ImplicitTls, c.Server!.Security);
            Assert.Contains(DiscoveryNoteKeys.GuessRequiresConnectionTest, c.Notes);
        });
        Assert.Equal(["imap.example.com:993", "pop.example.com:995"], result.Candidates.Select(c => $"{c.Server!.Host}:{c.Server.Port}"));
    }

    [Fact]
    public async Task Autoconfig_oauth_is_offered_only_for_hosts_the_registry_allows()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(
            Server("imap", "outlook.office365.com", 993, "SSL", auth: "OAuth2"),
            Server("imap", "imap.example.com", 993, "SSL", auth: "OAuth2")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var office = Assert.Single(result.Candidates, c => c.Source == DiscoverySource.DomainAutoconfig);
        Assert.Equal("outlook.office365.com", office.Server!.Host);
        Assert.Equal("microsoft", office.OAuthRegistrationId);
        Assert.False(office.IsHostOutsideEmailDomain); // a verified preset host
        Assert.Contains(result.Steps, s => s.Detail == DiscoveryStepDetails.OAuthNotInRegistry);
    }

    [Fact]
    public async Task Hosts_outside_the_email_domain_are_flagged_and_not_recommended()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.hoster.example.net", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var candidate = Assert.Single(result.Candidates);
        Assert.True(candidate.IsHostOutsideEmailDomain);
        Assert.Contains(DiscoveryNoteKeys.HostOutsideEmailDomain, candidate.Notes);
        Assert.False(candidate.Recommended);
    }

    [Theory]
    [InlineData("text/html", DiscoveryStepDetails.NotXml)]
    [InlineData("application/xml; charset=iso-8859-1", DiscoveryStepDetails.InvalidEncoding)]
    public async Task Wrong_content_type_or_charset_is_rejected(string contentType, string detail)
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 993, "SSL")), contentType);

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var step = Step(result, DiscoverySource.DomainAutoconfig);
        Assert.Equal(DiscoveryStepOutcome.Rejected, step.Outcome);
        Assert.Equal(detail, step.Detail);
    }

    [Fact]
    public async Task Oversized_responses_are_rejected_without_content_length()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Route(AutoconfigUrl, (_, _) =>
        {
            var content = new StreamContent(new MemoryStream(new byte[DiscoveryHttpFetcher.MaxResponseBytes + 10]));
            content.Headers.TryAddWithoutValidation("Content-Type", "application/xml");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepDetails.TooLarge, Step(result, DiscoverySource.DomainAutoconfig).Detail);
    }

    [Fact]
    public async Task Dtd_in_response_is_rejected()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><clientConfig>&e;</clientConfig>""");

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepDetails.DtdProhibited, Step(result, DiscoverySource.DomainAutoconfig).Detail);
    }

    [Fact]
    public async Task Invalid_utf8_is_rejected()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Route(AutoconfigUrl, (_, _) =>
        {
            var content = new ByteArrayContent([.. Encoding.UTF8.GetBytes("<clientConfig>"), 0xC3, 0x28, .. Encoding.UTF8.GetBytes("</clientConfig>")]);
            content.Headers.TryAddWithoutValidation("Content-Type", "text/xml");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepDetails.InvalidEncoding, Step(result, DiscoverySource.DomainAutoconfig).Detail);
    }

    // ---- Redirects -----------------------------------------------------------------------------

    [Fact]
    public async Task Https_redirect_within_the_domain_is_followed()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Redirect(AutoconfigUrl, "https://config.example.com/mail/config-v1.1.xml", HttpStatusCode.MovedPermanently);
        harness.Http.Xml("https://config.example.com/mail/config-v1.1.xml", Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepOutcome.Found, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
        Assert.Equal(2, harness.Http.Requests.Count);
    }

    [Fact]
    public async Task Relative_redirect_is_resolved_against_the_current_uri()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Redirect(AutoconfigUrl, "/v2/config.xml", HttpStatusCode.TemporaryRedirect);
        harness.Http.Xml("https://autoconfig.example.com/v2/config.xml", Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepOutcome.Found, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
    }

    [Theory]
    [InlineData("http://autoconfig.example.com/mail/config-v1.1.xml", DiscoveryStepDetails.RedirectNotHttps)]
    [InlineData("https://user:pw@autoconfig.example.com/x.xml", DiscoveryStepDetails.RedirectNotHttps)]
    [InlineData("https://attacker.example.net/config.xml", DiscoveryStepDetails.RedirectForeignHost)]
    [InlineData("https://example.com.attacker.example/config.xml", DiscoveryStepDetails.RedirectForeignHost)]
    public async Task Unsafe_redirects_are_not_followed(string location, string detail)
    {
        var harness = new DiscoveryHarness();
        harness.Http.Redirect(AutoconfigUrl, location);

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var step = Step(result, DiscoverySource.DomainAutoconfig);
        Assert.Equal(DiscoveryStepOutcome.Rejected, step.Outcome);
        Assert.Equal(detail, step.Detail);
        Assert.DoesNotContain(harness.Http.Requests, r => r.Scheme == "http" || r.Host.Contains("attacker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Redirect_chains_are_limited()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Redirect(AutoconfigUrl, "https://autoconfig.example.com/1");
        harness.Http.Redirect("https://autoconfig.example.com/1", "https://autoconfig.example.com/2");
        harness.Http.Redirect("https://autoconfig.example.com/2", "https://autoconfig.example.com/3");
        harness.Http.Redirect("https://autoconfig.example.com/3", "https://autoconfig.example.com/4");
        harness.Http.Xml("https://autoconfig.example.com/4", Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepDetails.TooManyRedirects, Step(result, DiscoverySource.DomainAutoconfig).Detail);
        Assert.DoesNotContain(harness.Http.Requests, r => r.AbsolutePath == "/4");
    }

    // ---- ISPDB ---------------------------------------------------------------------------------

    [Fact]
    public async Task Ispdb_is_off_by_default()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(IspdbUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.DoesNotContain(harness.Http.Requests, r => r.Host == "autoconfig.thunderbird.net");
        Assert.Equal(DiscoveryStepDetails.DisabledByOptions, Step(result, DiscoverySource.Ispdb).Detail);
    }

    [Fact]
    public async Task Ispdb_opt_in_sends_only_the_domain()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(IspdbUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync(
            "user@example.com",
            AccountDiscoveryOptions.Default with { AllowIspdbLookup = true, SendEmailAddressToAutoconfig = true },
            Ct);

        var ispdb = Assert.Single(harness.Http.Requests, r => r.Host == "autoconfig.thunderbird.net");
        Assert.Equal(IspdbUrl, ispdb.AbsoluteUri);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(DiscoverySource.Ispdb, candidate.Source);
        Assert.Contains(DiscoveryNoteKeys.ThirdPartyDatabase, candidate.Notes);
    }

    [Fact]
    public async Task Ispdb_is_skipped_when_the_domain_answered()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default with { AllowIspdbLookup = true }, Ct);

        Assert.DoesNotContain(harness.Http.Requests, r => r.Host == "autoconfig.thunderbird.net");
        Assert.Equal(DiscoveryStepDetails.NotNeededEarlierSource, Step(result, DiscoverySource.Ispdb).Detail);
    }

    // ---- MX ------------------------------------------------------------------------------------

    [Fact]
    public async Task Mx_detects_google_workspace()
    {
        var harness = new DiscoveryHarness(new FakeOAuthRegistry(FakeOAuthRegistry.Google("client-id")));
        harness.Mx.Returns("smtp.google.com.");

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(["example.com"], harness.Mx.Queries);
        Assert.Equal("google-workspace", result.RecognizedProviderId);
        Assert.Equal("google", result.OAuthRegistrationId);
        Assert.Equal([MailProtocol.GmailApi, MailProtocol.Imap, MailProtocol.Pop3], result.Candidates.Select(c => c.Protocol));
        Assert.All(result.Candidates, c =>
        {
            Assert.Equal(DiscoverySource.MxHeuristic, c.Source);
            Assert.Equal("google-workspace", c.PresetId);
            Assert.Contains(DiscoveryNoteKeys.DetectedByMx, c.Notes);
        });
        Assert.True(result.Candidates[0].Recommended);
    }

    [Fact]
    public async Task Mx_detects_microsoft_365_and_outranks_autoconfig()
    {
        var harness = new DiscoveryHarness();
        harness.Mx.Returns("example-com.mail.protection.outlook.com");
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal("microsoft-365", result.RecognizedProviderId);
        Assert.Equal("microsoft", result.OAuthRegistrationId);
        Assert.Equal(
            [DiscoverySource.MxHeuristic, DiscoverySource.MxHeuristic, DiscoverySource.MxHeuristic, DiscoverySource.DomainAutoconfig],
            result.Candidates.Select(c => c.Source));
        // Microsoft is OAuth-only and the build has no client ID, so the domain's own server is the usable recommendation.
        Assert.True(result.Candidates[3].Recommended);
    }

    [Fact]
    public async Task Autoconfig_password_for_a_microsoft_host_is_dropped_and_never_recommended()
    {
        var harness = new DiscoveryHarness();
        harness.Mx.Returns("example-com.mail.protection.outlook.com");
        harness.Http.Xml(AutoconfigUrl, Document(
            Server("imap", "outlook.office365.com", 993, "SSL", auth: "OAuth2</authentication><authentication>password-cleartext"),
            Server("pop3", "outlook.office365.com", 995, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.DoesNotContain(result.Candidates, c =>
            c.Server?.Host == "outlook.office365.com"
            && (c.SupportedAuthentication.Contains(AuthenticationKind.Password) || c.SupportedAuthentication.Contains(AuthenticationKind.AppPassword)));
        Assert.DoesNotContain(result.Candidates, c => c.Recommended && c.Server?.Host == "outlook.office365.com" && !c.SupportedAuthentication.Contains(AuthenticationKind.OAuth2));
        Assert.Contains(result.Steps, s => s.Source == DiscoverySource.DomainAutoconfig && s.Outcome == DiscoveryStepOutcome.Rejected && s.Detail == DiscoveryStepDetails.PasswordRefusedForOAuthOnlyHost);
    }

    [Fact]
    public async Task Ispdb_password_for_a_microsoft_host_is_dropped()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(IspdbUrl, Document(Server("imap", "outlook.office365.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default with { AllowIspdbLookup = true }, Ct);

        Assert.DoesNotContain(result.Candidates, c => c.Server?.Host == "outlook.office365.com");
    }

    [Fact]
    public async Task Unknown_or_invalid_mx_hosts_select_nothing()
    {
        var harness = new DiscoveryHarness();
        harness.Mx.Returns(".", "192.0.2.1", "mx.example.net");

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Null(result.RecognizedProviderId);
        Assert.Equal(DiscoveryStepDetails.MxNoKnownProvider, Step(result, DiscoverySource.MxHeuristic).Detail);
    }

    [Fact]
    public async Task Mx_failure_is_reported_and_discovery_continues()
    {
        var harness = new DiscoveryHarness();
        harness.Mx.Resolve = (_, _) => throw new MxLookupException("MX lookup failed (ServerFailure).");

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        var step = Step(result, DiscoverySource.MxHeuristic);
        Assert.Equal(DiscoveryStepOutcome.Failed, step.Outcome);
        Assert.Equal(DiscoveryStepDetails.DnsError, step.Detail);
        Assert.All(result.Candidates, c => Assert.Equal(DiscoverySource.Guess, c.Source));
    }

    [Fact]
    public async Task Network_lookups_can_be_disabled()
    {
        var harness = new DiscoveryHarness();

        var result = await harness.Service.DiscoverAsync(
            "user@example.com", AccountDiscoveryOptions.Default with { AllowDomainAutoconfig = false, AllowMxLookup = false }, Ct);

        Assert.Empty(harness.Http.Requests);
        Assert.Empty(harness.Mx.Queries);
        Assert.Equal(DiscoveryStepDetails.DisabledByOptions, Step(result, DiscoverySource.MxHeuristic).Detail);
        Assert.Equal(DiscoveryStepDetails.DisabledByOptions, Step(result, DiscoverySource.DomainAutoconfig).Detail);
        Assert.Equal(2, result.Candidates.Count);
    }

    // ---- Network failures, cancellation and timeouts --------------------------------------------

    [Fact]
    public async Task Network_errors_are_reported_as_failed_steps()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Route(AutoconfigUrl, (_, _) => throw new HttpRequestException("The SSL connection could not be established."));
        harness.Http.Route(WellKnownUrl, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(DiscoveryStepDetails.NetworkError, Step(result, DiscoverySource.DomainAutoconfig).Detail);
        Assert.Equal("http-status-500", Step(result, DiscoverySource.WellKnownAutoconfig).Detail);
        Assert.Equal(DiscoveryStepOutcome.Failed, Step(result, DiscoverySource.WellKnownAutoconfig).Outcome);
    }

    [Fact]
    public async Task Caller_cancellation_throws()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Hang(AutoconfigUrl);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var task = harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, cts.Token);
        await harness.Http.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task Already_cancelled_token_throws_before_any_lookup()
    {
        var harness = new DiscoveryHarness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, cts.Token));
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Overall_timeout_returns_partial_results_instead_of_throwing()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Hang(AutoconfigUrl);
        harness.Mx.Resolve = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        };

        var task = harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default with { Timeout = TimeSpan.FromSeconds(3) }, Ct);
        await harness.Http.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await harness.Mx.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        harness.Time.Advance(TimeSpan.FromSeconds(4));

        var result = await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(DiscoveryStepOutcome.TimedOut, Step(result, DiscoverySource.MxHeuristic).Outcome);
        Assert.Equal(DiscoveryStepOutcome.TimedOut, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
        Assert.All(result.Candidates, c => Assert.Equal(DiscoverySource.Guess, c.Source));
    }

    [Fact]
    public async Task Per_request_timeout_moves_on_to_the_next_source()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Hang(AutoconfigUrl);
        harness.Http.Xml(WellKnownUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var task = harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);
        await harness.Http.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        harness.Time.Advance(DiscoveryHttpFetcher.RequestTimeout + TimeSpan.FromSeconds(1));

        var result = await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(DiscoveryStepOutcome.TimedOut, Step(result, DiscoverySource.DomainAutoconfig).Outcome);
        Assert.Equal(DiscoveryStepOutcome.Found, Step(result, DiscoverySource.WellKnownAutoconfig).Outcome);
    }

    // ---- Transparency and privacy ---------------------------------------------------------------

    [Fact]
    public async Task Steps_are_complete_and_logs_never_contain_the_address()
    {
        var harness = new DiscoveryHarness();
        harness.Http.Xml(AutoconfigUrl, Document(Server("imap", "imap.example.com", 993, "SSL")));

        var result = await harness.Service.DiscoverAsync(
            "private.person@example.com", AccountDiscoveryOptions.Default with { SendEmailAddressToAutoconfig = true }, Ct);

        Assert.Equal(
            [DiscoverySource.BuiltInPreset, DiscoverySource.OAuthRegistry, DiscoverySource.MxHeuristic, DiscoverySource.DomainAutoconfig,
             DiscoverySource.WellKnownAutoconfig, DiscoverySource.Ispdb, DiscoverySource.Guess],
            result.Steps.Select(s => s.Source));
        Assert.All(result.Steps, s =>
        {
            Assert.DoesNotContain("private.person", s.Target, StringComparison.Ordinal);
            Assert.DoesNotContain("?", s.Target, StringComparison.Ordinal);
        });
        Assert.DoesNotContain("private.person", harness.Logger.AllText, StringComparison.Ordinal);
        Assert.Contains("example.com", harness.Logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Candidate_count_is_capped_and_duplicates_removed()
    {
        var harness = new DiscoveryHarness();
        var servers = Enumerable.Range(1, 40).Select(i => Server("imap", $"imap{i % 20}.example.com", 993, "SSL")).ToArray();
        harness.Http.Xml(AutoconfigUrl, Document(servers));

        var result = await harness.Service.DiscoverAsync("user@example.com", AccountDiscoveryOptions.Default, Ct);

        Assert.Equal(AccountDiscoveryService.MaxCandidates, result.Candidates.Count);
        Assert.Equal(result.Candidates.Count, result.Candidates.Select(c => c.Server!.Host).Distinct().Count());
        Assert.Contains(result.Steps, s => s.Detail == DiscoveryStepDetails.CandidateLimitReached);
    }

    [Theory]
    [InlineData("%EMAILADDRESS%", "user@example.com")]
    [InlineData("%EMAILLOCALPART%", "user")]
    [InlineData("%EMAILLOCALPART%@%EMAILDOMAIN%", "user@example.com")]
    [InlineData("fixed-login", "fixed-login")]
    [InlineData("%REALNAME%", null)]
    [InlineData("", null)]
    public void Username_templates_are_resolved(string template, string? expected)
    {
        Assert.Equal(expected, AccountDiscoveryService.ResolveUserName(template, new NormalizedEmailAddress("user", "example.com")));
    }
}
