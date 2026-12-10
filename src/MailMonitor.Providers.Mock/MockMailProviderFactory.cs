using MailMonitor.Core.Accounts;
using MailMonitor.Core.Providers;

namespace MailMonitor.Providers.Mock;

/// <summary>Creates <see cref="MockMailProvider"/> instances for <see cref="MailProtocol.Mock"/> accounts.</summary>
public sealed class MockMailProviderFactory : IMailProviderFactory
{
    private readonly TimeProvider _time;
    private readonly MockProviderOptions _options;

    public MockMailProviderFactory(TimeProvider timeProvider, MockProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _options = options ?? new MockProviderOptions();
    }

    public bool Supports(MailProtocol protocol) => protocol == MailProtocol.Mock;

    public ProviderCapabilities GetExpectedCapabilities(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.Protocol == MailProtocol.Mock ? MockMailProvider.SupportedCapabilities : ProviderCapabilities.None;
    }

    public IMailProvider Create(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new MockMailProvider(account, _time, _options);
    }
}
