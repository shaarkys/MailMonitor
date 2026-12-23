using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Services;
using MailMonitor.Provider.Tests.FakeServers;
using MailMonitor.Providers.MailKit;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Services;

/// <summary>
/// The connection test used by the wizard and the accounts window, against the in-process fake IMAP server
/// (loopback, test-time certificate trusted through <see cref="MailKitProviderOptions.AdditionalTrustedRoots"/>).
/// </summary>
public sealed class ConnectionTesterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_typed_password_is_used_in_memory_only_and_the_folders_are_listed()
    {
        await using var server = new FakeImapServer();
        var storedSecrets = Substitute.For<ISecretStore>();
        var tester = CreateTester(trustTestRoot: true, storedSecrets);
        var account = ImapAccount(server.Port);

        var outcome = await tester.TestAsync(account, Encoding.UTF8.GetBytes(server.Password), listFolders: true, Ct);

        Assert.True(outcome.Success, outcome.Detail);
        Assert.Null(outcome.ErrorCategory);
        Assert.True(outcome.Capabilities.HasFlag(ProviderCapabilities.Folders));
        Assert.True(outcome.Capabilities.HasFlag(ProviderCapabilities.MoveToTrash));
        Assert.Contains(outcome.Folders, f => f.Role == FolderRole.Inbox);
        Assert.Contains(outcome.Folders, f => f.Role == FolderRole.Archive);
        Assert.Empty(storedSecrets.ReceivedCalls());
        Assert.True(server.Transcript.All(c => c.OverTls));
    }

    [Fact]
    public async Task A_wrong_password_is_reported_as_an_authentication_failure()
    {
        await using var server = new FakeImapServer();
        var tester = CreateTester(trustTestRoot: true);

        var outcome = await tester.TestAsync(ImapAccount(server.Port), Encoding.UTF8.GetBytes("wrong"), listFolders: true, Ct);

        Assert.False(outcome.Success);
        Assert.Equal(ProviderErrorCategory.AuthenticationFailed, outcome.ErrorCategory);
        Assert.Empty(outcome.Folders);
        Assert.DoesNotContain("wrong", outcome.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_untrusted_certificate_fails_with_details_that_the_ui_can_show()
    {
        await using var server = new FakeImapServer();
        var tester = CreateTester(trustTestRoot: false);

        var outcome = await tester.TestAsync(ImapAccount(server.Port), Encoding.UTF8.GetBytes(server.Password), listFolders: false, Ct);

        Assert.False(outcome.Success);
        Assert.Equal(ProviderErrorCategory.TlsFailure, outcome.ErrorCategory);
        Assert.True(TlsFailureDetails.TryParse(outcome.Detail, out var details), outcome.Detail);
        Assert.Equal("CN=MailMonitor Test Server", details!.Subject);
        Assert.Equal("CN=MailMonitor Test Server", details.Issuer);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", details.Fingerprint);
        Assert.False(server.Received("LOGIN"));
        Assert.False(server.Received("AUTHENTICATE"));
    }

    [Fact]
    public async Task Without_a_typed_password_the_stored_credentials_are_used()
    {
        await using var server = new FakeImapServer();
        var stored = new InMemorySecretStore();
        var reference = await stored.CreateAsync(Encoding.UTF8.GetBytes(server.Password), Ct);
        var tester = CreateTester(trustTestRoot: true, stored);
        var account = ImapAccount(server.Port) with
        {
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = reference },
        };

        var outcome = await tester.TestAsync(account, password: null, listFolders: false, Ct);

        Assert.True(outcome.Success, outcome.Detail);
        Assert.Empty(outcome.Folders);
    }

    [Theory]
    [InlineData(AuthenticationKind.Password)]
    [InlineData(AuthenticationKind.OAuth2)]
    public async Task Stored_credentials_are_never_sent_to_another_host(AuthenticationKind kind)
    {
        await using var server = new FakeImapServer();
        var tokens = Substitute.For<IAccessTokenProvider>();
        var stored = ImapAccount(server.Port) with
        {
            Id = AccountId.New(),
            Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
            Authentication = kind == AuthenticationKind.Password
                ? new AuthenticationSettings { Kind = kind, PasswordReference = SecretReference.New() }
                : new AuthenticationSettings { Kind = kind, OAuth = new OAuthAccountSettings { RegistrationId = "example" } },
        };
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>([stored]));
        var factory = Substitute.For<IMailProviderFactory>();
        factory.Supports(default).ReturnsForAnyArgs(true);
        var tester = new ConnectionTester(new MailKitProviderOptions(), [factory], [], [tokens], TimeProvider.System, NullLoggerFactory.Instance, accounts);

        var outcome = await tester.TestAsync(
            stored with { Server = new ServerEndpoint("127.0.0.1", server.Port, TransportSecurity.ImplicitTls) }, password: null, listFolders: false, Ct);

        Assert.False(outcome.Success);
        Assert.Equal(ProviderErrorCategory.Configuration, outcome.ErrorCategory);
        factory.DidNotReceiveWithAnyArgs().Create(default!);
        Assert.Empty(tokens.ReceivedCalls());
        Assert.Empty(server.Transcript);
    }

    [Fact]
    public async Task A_missing_provider_is_a_configuration_failure()
    {
        var tester = new ConnectionTester(new MailKitProviderOptions(), [], [], [], TimeProvider.System, NullLoggerFactory.Instance);

        var outcome = await tester.TestAsync(ImapAccount(993) with { Protocol = MailProtocol.Mock, Server = null }, null, false, Ct);

        Assert.False(outcome.Success);
        Assert.Equal(ProviderErrorCategory.Configuration, outcome.ErrorCategory);
    }

    [Fact]
    public async Task Cancellation_is_thrown_not_reported_as_a_failure()
    {
        var tester = CreateTester(trustTestRoot: true);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tester.TestAsync(ImapAccount(993), Encoding.UTF8.GetBytes("x"), false, cancelled.Token));
    }

    [Fact]
    public async Task The_transient_store_hands_out_copies_refuses_writes_and_is_cleared_on_dispose()
    {
        var store = new TransientSecretStore(Encoding.UTF8.GetBytes("pw"));
        var first = await store.ReadAsync(store.Reference, Ct);
        first![0] = 0;

        Assert.Equal("pw", Encoding.UTF8.GetString((await store.ReadAsync(store.Reference, Ct))!));
        Assert.Null(await store.ReadAsync(SecretReference.New(), Ct));
        await Assert.ThrowsAsync<SecretStoreException>(() => store.CreateAsync(new byte[] { 1 }, Ct));
        await Assert.ThrowsAsync<SecretStoreException>(() => store.UpdateAsync(store.Reference, new byte[] { 1 }, Ct));

        store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.ReadAsync(store.Reference, Ct));
    }

    [Fact]
    public void Tls_details_are_parsed_from_the_provider_text_and_garbage_is_rejected()
    {
        Assert.True(TlsFailureDetails.TryParse(ViewModels.AccountWizardViewModelTests.TlsSample, out var details));
        Assert.Equal("RemoteCertificateChainErrors: UntrustedRoot", details!.Reason);
        Assert.Equal("2026-01-01 00:00:00Z", details.ValidFrom);
        Assert.Equal("2027-01-01 00:00:00Z", details.ValidTo);

        Assert.False(TlsFailureDetails.TryParse(null, out _));
        Assert.False(TlsFailureDetails.TryParse("The server does not offer STARTTLS.", out _));
        Assert.False(TlsFailureDetails.TryParse(new string('a', 5000), out _));
    }

    [Fact]
    public void Tls_details_ignore_separators_inside_the_server_chosen_names()
    {
        var hash = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        const string spoof = "CN=imap.example.com; Issuer: CN=Public CA; Valid from 2020-01-01 00:00:00Z to 2030-01-01 00:00:00Z; SHA-256: AA:AA";
        var detail = MailMonitor.Security.Text.CertificateRejectionText.Format(
            "RemoteCertificateChainErrors", hash, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), spoof, spoof);

        Assert.True(TlsFailureDetails.TryParse(detail, out var details));
        Assert.Equal(MailMonitor.Security.Text.CertificateRejectionText.FormatFingerprint(hash), details!.Fingerprint);
        Assert.Equal("2027-01-01 00:00:00Z", details.ValidTo);
        Assert.StartsWith("CN=imap.example.com\\u003B", details.Issuer, StringComparison.Ordinal);
    }

    [Fact]
    public void Diagnostics_shows_the_fingerprint_of_a_truncated_stored_error()
    {
        // The coordinator stores at most 300 characters of the detail, followed by an ellipsis.
        var stored = "TlsFailure: " + ViewModels.AccountWizardViewModelTests.TlsSample[..260] + "…";

        var text = MailMonitor.Desktop.ViewModels.DiagnosticsViewModel.RejectedCertificate(stored);

        Assert.Contains("AB:CD:EF:01", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, MailMonitor.Desktop.ViewModels.DiagnosticsViewModel.RejectedCertificate("Network: connection refused"));
    }

    private static ConnectionTester CreateTester(bool trustTestRoot, ISecretStore? storedSecrets = null)
    {
        var options = new MailKitProviderOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            OperationTimeout = TimeSpan.FromSeconds(20),
        };
        if (trustTestRoot)
        {
            options.AdditionalTrustedRoots.Add(TestCertificates.PublicPart(TestCertificates.Loopback));
        }

        var factory = new MailKitProviderFactory(options, storedSecrets ?? Substitute.For<ISecretStore>(), null, null, TimeProvider.System, NullLoggerFactory.Instance);
        return new ConnectionTester(options, [factory], [], [], TimeProvider.System, NullLoggerFactory.Instance);
    }

    private static AccountSettings ImapAccount(int port) => new()
    {
        Id = AccountId.New(),
        DisplayName = "Test",
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@example.com",
        UserName = "user@example.com",
        Server = new ServerEndpoint("127.0.0.1", port, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
    };
}
