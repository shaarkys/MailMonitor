using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Provider.Tests.FakeServers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Provider.Tests;

/// <summary>TLS policy, certificate validation, STARTTLS stripping and authentication (provider-contract.md §8 items 6, 7, 9).</summary>
public sealed class ConnectionSecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(MailProtocol.Imap, FakeTlsMode.Implicit)]
    [InlineData(MailProtocol.Imap, FakeTlsMode.StartTls)]
    [InlineData(MailProtocol.Pop3, FakeTlsMode.Implicit)]
    [InlineData(MailProtocol.Pop3, FakeTlsMode.StartTls)]
    public async Task TestConnection_TrustedServer_Succeeds(MailProtocol protocol, FakeTlsMode mode)
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, mode);
        var security = mode == FakeTlsMode.Implicit ? TransportSecurity.ImplicitTls : TransportSecurity.StartTlsRequired;
        await using var provider = harness.Factory().Create(harness.Account(protocol, server.Port, security));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.True(result.Success, result.Detail);
        Assert.Null(result.ErrorCategory);

        // Every credential-bearing command arrived over TLS.
        Assert.All(server.Transcript.Where(IsCredentialCommand), c => Assert.True(c.OverTls));
        Assert.Contains(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap)]
    [InlineData(MailProtocol.Pop3)]
    public async Task StartTlsNotOffered_FailsWithTlsFailure_AndSendsNoCredentials(MailProtocol protocol)
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.StartTlsNotOffered);
        await using var provider = harness.Factory().Create(harness.Account(protocol, server.Port, TransportSecurity.StartTlsRequired));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Equal(ProviderErrorCategory.TlsFailure, result.ErrorCategory);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Fact]
    public async Task Imap_CapabilityRefusedAfterStartTls_FailsAndSendsNoCredentials()
    {
        // MailKit 5.1.0 requires a successful CAPABILITY over TLS after STARTTLS before authentication may use it.
        var harness = await TestHarness.CreateAsync();
        await using var server = new FakeImapServer(FakeTlsMode.StartTls, new FakeImapOptions { RejectCapabilityAfterStartTls = true });
        await using var provider = harness.Factory().Create(harness.Account(MailProtocol.Imap, server.Port, TransportSecurity.StartTlsRequired));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Contains(server.Transcript, c => c.Command.StartsWith("CAPABILITY", StringComparison.OrdinalIgnoreCase) && c.OverTls);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap)]
    [InlineData(MailProtocol.Pop3)]
    public async Task SelfSignedCertificate_WithoutAdditionalRoot_FailsWithFingerprintDetail(MailProtocol protocol)
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit);
        await using var provider = harness.Factory(trustTestRoot: false).Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Equal(ProviderErrorCategory.TlsFailure, result.ErrorCategory);
        var fingerprint = string.Join(':', System.Security.Cryptography.SHA256.HashData(TestCertificates.Loopback.RawData).Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Contains(fingerprint, result.Detail, StringComparison.Ordinal);
        Assert.Contains("CN=MailMonitor Test Server", result.Detail, StringComparison.Ordinal);
        Assert.Contains("RemoteCertificateChainErrors", result.Detail, StringComparison.Ordinal);
        Assert.Contains("Valid from", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap)]
    [InlineData(MailProtocol.Pop3)]
    public async Task SelfSignedCertificate_WithSpoofingSubject_CannotFakeFingerprintIssuerOrValidity(MailProtocol protocol)
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit, TestCertificates.SpoofingName);
        await using var provider = harness.Factory(trustTestRoot: false).Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.TlsFailure, result.ErrorCategory);
        Assert.True(MailMonitor.Security.Text.CertificateRejectionText.TryParse(result.Detail, out var rejection), result.Detail);
        var certificate = TestCertificates.SpoofingName;
        Assert.Equal(Fingerprint(certificate), rejection!.Fingerprint);
        Assert.Equal(certificate.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "Z", rejection.ValidTo);
        Assert.False(rejection.Issuer.StartsWith("CN=Trusted Public CA", StringComparison.Ordinal), rejection.Issuer);
        Assert.Contains("imap.example.com\\u003B Issuer: CN=Trusted Public CA G2", rejection.Subject, StringComparison.Ordinal);
        Assert.Equal(rejection.Subject, rejection.Issuer); // self-signed: the issuer is the same spoofing name
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap, true)]
    [InlineData(MailProtocol.Imap, false)]
    [InlineData(MailProtocol.Pop3, true)]
    [InlineData(MailProtocol.Pop3, false)]
    public async Task LeafOutsideItsValidity_IsRejectedEvenWhenIssuedByATrustedAdditionalRoot(MailProtocol protocol, bool expired)
    {
        var leaf = expired ? TestCertificates.ExpiredLeaf : TestCertificates.NotYetValidLeaf;
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit, leaf);
        // Revocation checking off, so the only remaining problem is the validity period.
        await using var provider = harness.Factory(trustedRoot: TestCertificates.Root, configure: o => o.CheckCertificateRevocation = false).Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Equal(ProviderErrorCategory.TlsFailure, result.ErrorCategory);
        Assert.Contains("NotTimeValid", result.Detail, StringComparison.Ordinal);
        Assert.True(MailMonitor.Security.Text.CertificateRejectionText.TryParse(result.Detail, out var rejection), result.Detail);
        Assert.Equal(Fingerprint(leaf), rejection!.Fingerprint);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap)]
    [InlineData(MailProtocol.Pop3)]
    public async Task ValidLeaf_IssuedByATrustedAdditionalRoot_IsAccepted(MailProtocol protocol)
    {
        // Control for the validity tests above: the same root and chain shape succeed when the leaf is current.
        // The synthetic root publishes no revocation list, so revocation checking is off for this control only.
        using var current = TestCertificates.CreateCurrentLeaf();
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit, current);
        await using var provider = harness.Factory(trustedRoot: TestCertificates.Root, configure: o => o.CheckCertificateRevocation = false).Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.True(result.Success, result.Detail);
    }

    [Theory]
    [InlineData(MailProtocol.Imap)]
    [InlineData(MailProtocol.Pop3)]
    public async Task HostNameMismatch_FailsEvenWhenTheRootIsTrusted(MailProtocol protocol)
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit, TestCertificates.WrongName);
        await using var provider = harness.Factory(trustedRoot: TestCertificates.WrongName).Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Equal(ProviderErrorCategory.TlsFailure, result.ErrorCategory);
        Assert.Contains("RemoteCertificateNameMismatch", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Theory]
    [InlineData(MailProtocol.Imap, true)]
    [InlineData(MailProtocol.Imap, false)]
    [InlineData(MailProtocol.Pop3, true)]
    [InlineData(MailProtocol.Pop3, false)]
    public async Task WrongPassword_FailsWithAuthenticationFailed_WithoutLeakingThePassword(MailProtocol protocol, bool sasl)
    {
        var harness = await TestHarness.CreateAsync("Wrong-Secret-Canary-42");
        await using var server = CreateServer(protocol, FakeTlsMode.Implicit, sasl: sasl);
        await using var provider = harness.Factory().Create(harness.Account(protocol, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.False(result.Success);
        Assert.Equal(ProviderErrorCategory.AuthenticationFailed, result.ErrorCategory);
        Assert.DoesNotContain("Wrong-Secret-Canary-42", result.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrong-Secret-Canary-42", harness.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImapPolicyResponse_IsReportedAsPolicyBlocked()
    {
        var harness = await TestHarness.CreateAsync("wrong");
        await using var server = new FakeImapServer(options: new FakeImapOptions { AuthenticationFailureText = "[ALERT] IMAP is disabled for this account" });
        await using var provider = harness.Factory().Create(harness.Account(MailProtocol.Imap, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.PolicyBlocked, result.ErrorCategory);
    }

    [Fact]
    public async Task SecretStoreFailure_IsCredentialStoreUnavailable_AndNothingIsSent()
    {
        var harness = await TestHarness.CreateAsync();
        var store = Substitute.For<ISecretStore>();
        store.ReadAsync(Arg.Any<SecretReference>(), Arg.Any<CancellationToken>()).ThrowsAsync(new SecretStoreException("locked"));
        await using var server = new FakeImapServer();
        await using var provider = harness.Factory(secretStore: store).Create(harness.Account(MailProtocol.Imap, server.Port));

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.CredentialStoreUnavailable, result.ErrorCategory);
        Assert.DoesNotContain(server.Transcript, IsCredentialCommand);
    }

    [Fact]
    public async Task OAuth_WithoutTokenProvider_IsConfigurationError()
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = new FakeImapServer();
        var account = harness.Account(MailProtocol.Imap, server.Port) with
        {
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.OAuth2, OAuth = new OAuthAccountSettings { RegistrationId = "test" } },
        };
        await using var provider = harness.Factory().Create(account);

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.Configuration, result.ErrorCategory);
        Assert.Contains("later phase", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task OAuth_TokenForForeignHost_IsNeverRequestedOrSent()
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = new FakeImapServer();
        var tokens = Substitute.For<IAccessTokenProvider>();
        var registry = Substitute.For<IOAuthProviderRegistry>();
        registry.Find("test").Returns(Registration(allowedHost: "imap.example.com"));
        var account = harness.Account(MailProtocol.Imap, server.Port) with
        {
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.OAuth2, OAuth = new OAuthAccountSettings { RegistrationId = "test" } },
        };
        await using var provider = harness.Factory(tokenProvider: tokens, registry: registry).Create(account);

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.Configuration, result.ErrorCategory);
        await tokens.DidNotReceiveWithAnyArgs().GetTokenSilentAsync(default!, Ct);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task OAuth_AllowedHost_WithoutXoauth2OnServer_SendsNoToken()
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = new FakeImapServer();
        var tokens = Substitute.For<IAccessTokenProvider>();
        tokens.GetTokenSilentAsync(Arg.Any<AccountSettings>(), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("token-canary-value", DateTimeOffset.UtcNow.AddHours(1), "imap", ["scope"]));
        var registry = Substitute.For<IOAuthProviderRegistry>();
        registry.Find("test").Returns(Registration(allowedHost: TestHarness.Host));
        var account = harness.Account(MailProtocol.Imap, server.Port) with
        {
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.OAuth2, OAuth = new OAuthAccountSettings { RegistrationId = "test" } },
        };
        await using var provider = harness.Factory(tokenProvider: tokens, registry: registry).Create(account);

        var result = await provider.TestConnectionAsync(Ct);

        Assert.Equal(ProviderErrorCategory.Configuration, result.ErrorCategory);
        Assert.DoesNotContain(server.Transcript, c => c.Command.Contains("token-canary-value", StringComparison.Ordinal) || c.Command.StartsWith("AUTHENTICATE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Cancellation_DuringConnect_SurfacesAsOperationCanceled()
    {
        var harness = await TestHarness.CreateAsync();
        await using var server = new FakeImapServer();
        await using var provider = harness.Factory().Create(harness.Account(MailProtocol.Imap, server.Port));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SynchronizeAsync(new SyncRequest(), cancelled.Token));
    }

    [Fact]
    public async Task ConnectTimeout_IsReportedAsNetworkError()
    {
        // A listener that accepts TCP but never sends the TLS handshake/greeting.
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var harness = await TestHarness.CreateAsync();
            await using var provider = harness.Factory(configure: o => o.ConnectTimeout = TimeSpan.FromSeconds(1)).Create(harness.Account(MailProtocol.Pop3, port));

            var result = await provider.TestConnectionAsync(Ct);

            Assert.False(result.Success);
            Assert.Equal(ProviderErrorCategory.Network, result.ErrorCategory);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Factory_SupportsImapAndPop3Only_AndExpectsDocumentedCapabilities()
    {
        var factory = new Providers.MailKit.MailKitProviderFactory(new Providers.MailKit.MailKitProviderOptions(), secretStore: null);
        Assert.True(factory.Supports(MailProtocol.Imap));
        Assert.True(factory.Supports(MailProtocol.Pop3));
        Assert.False(factory.Supports(MailProtocol.MicrosoftGraph));

        var imap = new AccountSettings { Id = AccountId.New(), DisplayName = "x", Protocol = MailProtocol.Imap };
        var pop = imap with { Protocol = MailProtocol.Pop3, Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls) };
        var gmailPop = pop with { Server = new ServerEndpoint("pop.gmail.com", 995, TransportSecurity.ImplicitTls) };
        var imapCaps = factory.GetExpectedCapabilities(imap);
        Assert.True(imapCaps.HasFlag(ProviderCapabilities.Folders | ProviderCapabilities.ServerReadState | ProviderCapabilities.MarkReadUnread));
        Assert.False(imapCaps.HasFlag(ProviderCapabilities.MoveToTrash));
        Assert.False(imapCaps.HasFlag(ProviderCapabilities.PermanentDelete));
        var popCaps = factory.GetExpectedCapabilities(pop);
        Assert.True(popCaps.HasFlag(ProviderCapabilities.PermanentDelete));
        Assert.False(popCaps.HasFlag(ProviderCapabilities.ServerReadState));
        Assert.False(popCaps.HasFlag(ProviderCapabilities.MoveToTrash));
        Assert.False(popCaps.HasFlag(ProviderCapabilities.Folders));
        Assert.False(factory.GetExpectedCapabilities(gmailPop).HasFlag(ProviderCapabilities.PermanentDelete));
    }

    [Fact]
    public void Options_OutOfRange_AreRejected()
    {
        var options = new Providers.MailKit.MailKitProviderOptions { ConnectTimeout = TimeSpan.Zero };
        Assert.Throws<ArgumentOutOfRangeException>(() => new Providers.MailKit.MailKitProviderFactory(options, secretStore: null));
    }

    internal static OAuthProviderRegistration Registration(string allowedHost) => new()
    {
        Id = "test",
        DisplayName = "Test",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = "client",
        Resources =
        [
            new OAuthResource
            {
                Id = "imap",
                Protocols = [MailProtocol.Imap, MailProtocol.Pop3],
                AllowedHosts = [allowedHost],
                Scopes = new OAuthScopeSets(["s"], ["s"]),
            },
        ],
    };

    private static string Fingerprint(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
        string.Join(':', System.Security.Cryptography.SHA256.HashData(certificate.RawData).Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));

    private static bool IsCredentialCommand(ReceivedCommand command) =>
        command.Command.StartsWith("LOGIN", StringComparison.OrdinalIgnoreCase)
        || command.Command.StartsWith("AUTHENTICATE", StringComparison.OrdinalIgnoreCase)
        || command.Command.StartsWith("USER", StringComparison.OrdinalIgnoreCase)
        || command.Command.StartsWith("PASS", StringComparison.OrdinalIgnoreCase)
        || command.Command.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase);

    private static FakeServerBase CreateServer(MailProtocol protocol, FakeTlsMode mode, System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null, bool sasl = true) =>
        protocol == MailProtocol.Imap
            ? new FakeImapServer(mode, new FakeImapOptions { SaslPlain = sasl }, certificate)
            : new FakePop3Server(mode, new FakePop3Options { SaslPlain = sasl }, certificate);
}
