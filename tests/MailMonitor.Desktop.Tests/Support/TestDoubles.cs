using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Support;

/// <summary>Adds one demo account without any dialog (the behaviour of the former Phase 1 launcher).</summary>
internal sealed class DemoWizardLauncher(IAccountService accounts) : IAccountWizardLauncher
{
    public async Task<AccountSettings?> AddAccountAsync(CancellationToken cancellationToken) =>
        await DemoAccountSeeder.AddDemoAccountAsync(accounts, cancellationToken);
}

/// <summary>Runs posted work immediately on the calling thread.</summary>
internal sealed class ImmediateDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;

    public void Post(Action action) => action();
}

/// <summary>In-memory configuration store that can simulate concurrent writers.</summary>
internal sealed class InMemoryConfigurationStore : IConfigurationStore
{
    public AppConfiguration Current { get; set; } = new();

    public int SaveCount { get; private set; }

    /// <summary>Runs after each load (simulates another writer changing the file before the save).</summary>
    public Action<InMemoryConfigurationStore>? AfterLoad { get; set; }

    public Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken)
    {
        var loaded = Current;
        AfterLoad?.Invoke(this);
        return Task.FromResult(loaded);
    }

    public Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        Current = configuration;
        SaveCount++;
        return Task.CompletedTask;
    }
}

/// <summary>Builds a <see cref="MainWindowViewModel"/> over substitutes.</summary>
internal sealed class MainViewModelFixture
{
    public MainViewModelFixture(params AccountSettings[] accounts)
    {
        AccountList = [.. accounts];
        Accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>(AccountList));
        Cache.QueryAsync(Arg.Any<MessageQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<MessageQuery>();
                Queries.Add(query);
                return Task.FromResult<IReadOnlyList<CachedMessage>>([.. Messages.Where(m => Matches(query, m))]);
            });
        Cache.CountAsync(Arg.Any<MessageQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<MessageQuery>();
            return Task.FromResult(Messages.Count(m => Matches(query, m)));
        });
        // Local read state and "new" flags change the fixture's messages like the real cache does.
        Cache.SetLocalReadAsync(Arg.Any<IReadOnlyList<MessageKey>>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var keys = call.Arg<IReadOnlyList<MessageKey>>().ToHashSet();
                var read = call.Arg<bool?>();
                return Task.FromResult(UpdateMessages(m => keys.Contains(m.Summary.Key), m =>
                {
                    var local = m.Local with { LocalRead = read };
                    var updated = m with { Local = local };
                    return updated.IsEffectivelyRead ? updated with { Local = local with { IsNew = false } } : updated;
                }));
            });
        // Marks for deletion behave like the real cache: only present messages, the count is the number of marked keys.
        Cache.SetMarkedForDeleteAsync(Arg.Any<IReadOnlyList<MessageKey>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var keys = call.Arg<IReadOnlyList<MessageKey>>().ToHashSet();
                var marked = call.Arg<bool>();
                return Task.FromResult(UpdateMessages(
                    m => keys.Contains(m.Summary.Key) && m.Local.MarkedForDelete != marked,
                    m => m with { Local = m.Local with { MarkedForDelete = marked } }));
            });
        Cache.GetMarkedForDeleteAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<MessageKey>>([.. Messages.Where(m => m.Local.MarkedForDelete).Select(m => m.Summary.Key)]));
        Cache.ClearAllNewAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(UpdateMessages(m => m.Local.IsNew, m => m with { Local = m.Local with { IsNew = false } })));
        Cache.GetStatisticsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new CacheStatistics(Messages.Count, 4096, 1, "3.0")));
        Cache.GetStatusAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<AccountRuntimeStatus?>(null));
        SecretStore.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        Providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(call =>
        {
            var provider = Substitute.For<IMailProvider>();
            provider.Capabilities.Returns(Capabilities);
            provider.GetFoldersAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<MailFolder>>([.. Folders]));
            return new MailProviderLease(provider);
        });
        Operations.ExecuteAsync(Arg.Any<MessageOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<MessageOperationRequest>();
                return Task.FromResult(new MessageOperationResult(
                    request.OperationId,
                    [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Confirmed))]));
            });
    }

    /// <summary>Folders every provider returns from <see cref="IMailProvider.GetFoldersAsync"/>.</summary>
    public List<MailFolder> Folders { get; } = [new MailFolder("INBOX", "Inbox", FolderRole.Inbox, FolderKind.Folder)];

    /// <summary>Every query the view model sent to the cache, in order.</summary>
    public List<MessageQuery> Queries { get; } = [];

    public List<AccountSettings> AccountList { get; set; }

    /// <summary>Mirrors the SQLite filter semantics of the real cache for the properties the view model uses.</summary>
    public static bool Matches(MessageQuery query, CachedMessage message)
    {
        var summary = message.Summary;
        return (query.Accounts.Count == 0 || query.Accounts.Contains(summary.Key.AccountId))
            && (string.IsNullOrEmpty(query.FolderId) || summary.FolderIds.Contains(query.FolderId))
            && (!query.UnreadOnly || !message.IsEffectivelyRead)
            && (!query.ReadMessagesOnly || message.IsEffectivelyRead)
            && (!query.NewOnly || message.Local.IsNew)
            && (!query.FlaggedOnly || summary.IsFlagged == true);
    }

    public List<CachedMessage> Messages { get; } = [];

    private int UpdateMessages(Func<CachedMessage, bool> predicate, Func<CachedMessage, CachedMessage> update)
    {
        var count = 0;
        for (var i = 0; i < Messages.Count; i++)
        {
            if (predicate(Messages[i]))
            {
                Messages[i] = update(Messages[i]);
                count++;
            }
        }

        return count;
    }

    public ProviderCapabilities Capabilities { get; set; } = (ProviderCapabilities)long.MaxValue & ~ProviderCapabilities.None;

    public IAccountService Accounts { get; } = Substitute.For<IAccountService>();

    public ISyncCoordinator Sync { get; } = Substitute.For<ISyncCoordinator>();

    public IMessageOperationService Operations { get; } = Substitute.For<IMessageOperationService>();

    public IMailProviderRegistry Providers { get; } = Substitute.For<IMailProviderRegistry>();

    public IMailboxCache Cache { get; } = Substitute.For<IMailboxCache>();

    public ISecretStore SecretStore { get; } = Substitute.For<ISecretStore>();

    public InMemoryConfigurationStore ConfigurationStore { get; } = new();

    /// <summary>The configuration updater shared with other view models (one instance per application, as in DI).</summary>
    public ConfigurationUpdater Configuration => field ??= new ConfigurationUpdater(ConfigurationStore);

    public IDialogService Dialogs { get; } = Substitute.For<IDialogService>();

    public IClipboardService Clipboard { get; } = Substitute.For<IClipboardService>();

    public IWindowNavigator Navigator { get; } = Substitute.For<IWindowNavigator>();

    public IAccountWizardLauncher Wizard { get; } = Substitute.For<IAccountWizardLauncher>();

    public IUserNotifier Notifier { get; } = Substitute.For<IUserNotifier>();

    public IExternalLauncher Launcher { get; } = Substitute.For<IExternalLauncher>();

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));

    public UpdateMonitor? Updates { get; set; }

    public IRemotePictureLoader? Pictures { get; set; }

    /// <summary>Tests that change the list while a real window shows it need the UI thread's dispatcher.</summary>
    public IUiDispatcher Dispatcher { get; set; } = new ImmediateDispatcher();

    public MainWindowViewModel Create()
    {
        Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return new MainWindowViewModel(
            Accounts,
            Sync,
            Operations,
            Providers,
            Cache,
            SecretStore,
            Configuration,
            new SafeMessageReader(new LinkInspector(), Time),
            Launcher,
            Dialogs,
            Clipboard,
            Navigator,
            Wizard,
            Dispatcher,
            Notifier,
            Time,
            NullLogger<MainWindowViewModel>.Instance,
            updates: Updates,
            pictureLoader: Pictures);
    }

    public static AccountSettings Account(string name, AccessMode mode = AccessMode.Manage, bool enabled = true) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Mock,
        AccessMode = mode,
        IsEnabled = enabled,
        Color = "#1565C0",
    };

    public CachedMessage AddMessage(
        AccountSettings account, string subject, bool? isRead = false, bool? isFlagged = false, string? folderId = null, bool isNew = false)
    {
        var message = new CachedMessage(
            new MessageSummary
            {
                Key = new MessageKey(account.Id, Guid.NewGuid().ToString("N")),
                Subject = subject,
                From = new MailAddress("Sender", "sender@example.test"),
                ReceivedUtc = Time.GetUtcNow().AddMinutes(-Messages.Count),
                IsRead = isRead,
                IsFlagged = isFlagged,
                SizeBytes = 2048,
                FolderIds = folderId is null ? [] : [folderId],
            },
            new LocalMessageState { IsNew = isNew });
        Messages.Add(message);
        return message;
    }
}
