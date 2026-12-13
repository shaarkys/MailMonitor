using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Providers.MailKit.Imap;
using MailMonitor.Providers.MailKit.Internal;
using MailMonitor.Providers.MailKit.Pop3;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Providers.MailKit;

/// <summary>
/// Creates <see cref="ImapMailProvider"/> and <see cref="Pop3MailProvider"/> instances (ADR 0002). Creation performs no
/// I/O; connections are opened lazily by the provider.
/// </summary>
public sealed class MailKitProviderFactory : IMailProviderFactory
{
    private readonly MailKitProviderOptions _options;
    private readonly ISecretStore? _secretStore;
    private readonly IAccessTokenProvider? _tokenProvider;
    private readonly IOAuthProviderRegistry? _oauthRegistry;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggerFactory;

    /// <param name="options">Provider options; validated here.</param>
    /// <param name="secretStore">Source of passwords; without it password accounts fail with <see cref="ProviderErrorCategory.CredentialStoreUnavailable"/>.</param>
    /// <param name="tokenProvider">OAuth token source; without it OAuth accounts fail with <see cref="ProviderErrorCategory.Configuration"/>.</param>
    /// <param name="oauthRegistry">Registry used for the token-audience guard of OAuth accounts.</param>
    /// <param name="timeProvider">Clock and timers (defaults to <see cref="TimeProvider.System"/>).</param>
    /// <param name="loggerFactory">Logging (defaults to no logging).</param>
    public MailKitProviderFactory(
        MailKitProviderOptions options,
        ISecretStore? secretStore,
        IAccessTokenProvider? tokenProvider = null,
        IOAuthProviderRegistry? oauthRegistry = null,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Validated();
        _secretStore = secretStore;
        _tokenProvider = tokenProvider;
        _oauthRegistry = oauthRegistry;
        _time = timeProvider ?? TimeProvider.System;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    public bool Supports(MailProtocol protocol) => protocol is MailProtocol.Imap or MailProtocol.Pop3;

    /// <summary>
    /// Pre-connection estimate (capabilities.md §2 and §3): the IMAP4rev1 base set, or for POP3 the set of a server with
    /// UIDL and TOP (no deletion for Gmail POP, whose DELE semantics depend on the user's Gmail settings). The provider
    /// corrects the set after its first connection.
    /// </summary>
    public ProviderCapabilities GetExpectedCapabilities(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.Protocol switch
        {
            MailProtocol.Imap => ImapMailProvider.BaseCapabilities,
            MailProtocol.Pop3 => Pop3MailProvider.ExpectedCapabilities(account),
            _ => ProviderCapabilities.None,
        };
    }

    public IMailProvider Create(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.Protocol switch
        {
            MailProtocol.Imap => new ImapMailProvider(CreateContext(account, typeof(ImapMailProvider))),
            MailProtocol.Pop3 => new Pop3MailProvider(CreateContext(account, typeof(Pop3MailProvider))),
            _ => throw new MailProviderException(ProviderErrorCategory.Configuration, $"The protocol {account.Protocol} is not supported by the MailKit providers."),
        };
    }

    private ProviderContext CreateContext(AccountSettings account, Type category) =>
        new(account, _options, _secretStore, _tokenProvider, _oauthRegistry, _time, _loggerFactory.CreateLogger(category.FullName ?? category.Name));
}
