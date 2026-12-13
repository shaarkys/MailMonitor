using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Provider.Tests.FakeServers;
using MailMonitor.Providers.MailKit;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Provider.Tests;

/// <summary>Builds accounts and providers that talk to the fake servers.</summary>
internal sealed class TestHarness
{
    public const string Host = "127.0.0.1";

    private TestHarness(InMemorySecretStore secrets, SecretReference passwordReference)
    {
        Secrets = secrets;
        PasswordReference = passwordReference;
    }

    public InMemorySecretStore Secrets { get; }

    public SecretReference PasswordReference { get; }

    public CapturingLoggerProvider Logs { get; } = new();

    public static async Task<TestHarness> CreateAsync(string password = "correct horse")
    {
        var secrets = new InMemorySecretStore();
        var reference = await secrets.CreateAsync(Encoding.UTF8.GetBytes(password), CancellationToken.None);
        return new TestHarness(secrets, reference);
    }

    public AccountSettings Account(MailProtocol protocol, int port, TransportSecurity security = TransportSecurity.ImplicitTls, AccessMode accessMode = AccessMode.Manage, string host = Host) => new()
    {
        Id = AccountId.New(),
        DisplayName = "Test",
        Protocol = protocol,
        EmailAddress = "user@example.com",
        Server = new ServerEndpoint(host, port, security),
        AccessMode = accessMode,
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = PasswordReference },
    };

    /// <summary>A factory that trusts the test certificate as an additional root (unless <paramref name="trustTestRoot"/> is false).</summary>
    public MailKitProviderFactory Factory(
        bool trustTestRoot = true,
        Action<MailKitProviderOptions>? configure = null,
        ISecretStore? secretStore = null,
        IAccessTokenProvider? tokenProvider = null,
        IOAuthProviderRegistry? registry = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? trustedRoot = null)
    {
        var options = new MailKitProviderOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            OperationTimeout = TimeSpan.FromSeconds(20),
        };
        if (trustTestRoot)
        {
            options.AdditionalTrustedRoots.Add(TestCertificates.PublicPart(trustedRoot ?? TestCertificates.Loopback));
        }

        configure?.Invoke(options);
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        return new MailKitProviderFactory(options, secretStore ?? Secrets, tokenProvider, registry, TimeProvider.System, loggerFactory);
    }

    public static MessageOperationRequest Operation(IMailProvider provider, MessageOperationKind kind, IEnumerable<MessageKey> keys, string? target = null) => new()
    {
        OperationId = Guid.NewGuid(),
        AccountId = provider.AccountId,
        Kind = kind,
        Messages = [.. keys],
        TargetFolderId = target,
    };

    public static string Message(string subject, string from = "Alice <alice@example.com>", string to = "user@example.com", string? messageId = null, string body = "Hello.") =>
        $"From: {from}\r\nTo: {to}\r\nSubject: {subject}\r\nDate: Mon, 07 Dec 2026 10:00:00 +0000\r\nMessage-ID: <{messageId ?? Guid.NewGuid().ToString("N")}@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\n{body}\r\n";

    public static string MessageWithAttachment(string subject) =>
        "From: Alice <alice@example.com>\r\nTo: user@example.com\r\nSubject: " + subject + "\r\nDate: Mon, 07 Dec 2026 10:00:00 +0000\r\n" +
        "Message-ID: <att@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b1\"\r\n\r\n" +
        "--b1\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\nSee attachment.\r\n" +
        "--b1\r\nContent-Type: application/octet-stream; name=\"data.bin\"\r\nContent-Disposition: attachment; filename=\"data.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\nAAECAwQ=\r\n--b1--\r\n";
}

/// <summary>Collects formatted log messages (and exception texts) for redaction assertions.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => [.. _entries];

    public string AllText => string.Join('\n', _entries);

    public ILogger CreateLogger(string categoryName) => new Logger(_entries);

    public void Dispose()
    {
    }

    private sealed class Logger(System.Collections.Concurrent.ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
    }
}
