using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Notifications;

/// <summary>Do-not-disturb window evaluation in local time.</summary>
public static class DoNotDisturbWindow
{
    /// <summary>
    /// True when <paramref name="localTime"/> lies in [from, until). The window may wrap midnight
    /// (e.g. 22:00–07:00). Disabled when either bound is missing or both are equal.
    /// </summary>
    public static bool IsActive(TimeOnly? from, TimeOnly? until, TimeOnly localTime)
    {
        if (from is not { } start || until is not { } end || start == end)
        {
            return false;
        }

        return start < end
            ? localTime >= start && localTime < end
            : localTime >= start || localTime < end;
    }
}

/// <summary>
/// Turns newly discovered messages into at most one OS notification per account and cycle. The
/// persistent notification ledger (<see cref="IMailboxCache.MarkNotifiedAsync"/>) guarantees that a
/// message is never announced twice, also across restarts. Delivery is at-most-once: messages are
/// marked before the notification is shown, preferring a missed toast over duplicates.
/// </summary>
public sealed partial class NotificationCoordinator : IHostedService
{
    private const int MaxNotifiedMessagesPerCycle = 500;

    private readonly ISyncCoordinator _syncCoordinator;
    private readonly IConfigurationStore _configurationStore;
    private readonly IMailboxCache _cache;
    private readonly INotificationTextFormatter _formatter;
    private readonly INotificationService? _notificationService;
    private readonly TimeProvider _time;
    private readonly ILogger<NotificationCoordinator> _logger;
    private readonly Lock _pendingGate = new();
    private readonly HashSet<Task> _pending = [];
    private bool _subscribed;

    public NotificationCoordinator(
        ISyncCoordinator syncCoordinator,
        IConfigurationStore configurationStore,
        IMailboxCache cache,
        INotificationTextFormatter formatter,
        IEnumerable<INotificationService> notificationServices,
        TimeProvider timeProvider,
        ILogger<NotificationCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(syncCoordinator);
        ArgumentNullException.ThrowIfNull(configurationStore);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(formatter);
        ArgumentNullException.ThrowIfNull(notificationServices);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _syncCoordinator = syncCoordinator;
        _configurationStore = configurationStore;
        _cache = cache;
        _formatter = formatter;
        _notificationService = notificationServices.LastOrDefault();
        _time = timeProvider;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_subscribed)
        {
            _syncCoordinator.SyncCompleted += OnSyncCompleted;
            _subscribed = true;
        }

        if (_notificationService is not { IsSupported: true })
        {
            LogNotificationsUnsupported(_logger);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_subscribed)
        {
            _syncCoordinator.SyncCompleted -= OnSyncCompleted;
            _subscribed = false;
        }

        Task[] pending;
        lock (_pendingGate)
        {
            pending = [.. _pending];
        }

        // Handlers never throw (see TrackedHandleAsync); wait for in-flight work unless the host gives up.
        await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Processes one completed cycle. Exposed for tests; normally driven by the event.</summary>
    internal async Task HandleSyncCompletedAsync(SyncCompletedEventArgs args, CancellationToken cancellationToken)
    {
        if (args.NewlyDiscovered.Count == 0)
        {
            return;
        }

        if (_notificationService is not { IsSupported: true } notificationService)
        {
            return;
        }

        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var general = configuration.General;
        var account = configuration.Accounts.FirstOrDefault(a => a.Id == args.AccountId);
        if (!ShouldNotify(args, general, account))
        {
            return;
        }

        var announceable = AnnounceableKeys(args, general);
        if (announceable.Count == 0)
        {
            return;
        }

        var candidates = await LoadUnreadCandidatesAsync(args.AccountId, announceable, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return;
        }

        // Extension point (Phase 6): rule-based notification suppression filters `candidates` here,
        // before the ledger is updated, so suppressed messages are recorded as handled consistently.
        var fresh = await _cache.MarkNotifiedAsync([.. candidates.Select(c => c.Key)], cancellationToken).ConfigureAwait(false);
        if (fresh.Count == 0)
        {
            LogAllAlreadyNotified(_logger, args.AccountId, candidates.Count);
            return;
        }

        var freshKeys = fresh.ToHashSet();
        var messages = candidates
            .Where(c => freshKeys.Contains(c.Key))
            .OrderByDescending(c => c.ReceivedUtc)
            .ToList();

        var text = _formatter.Format(new NewMailNotification(
            account!.Id,
            account.DisplayName,
            messages,
            general.HideNotificationDetails));

        var content = new NotificationContent(
            text.Title,
            text.Body,
            SoundName: account.Notifications.SoundName ?? general.DefaultSoundName,
            ContainsSensitiveContent: !general.HideNotificationDetails,
            ActivationArgument: "account:" + account.Id);

        await notificationService.ShowAsync(content, cancellationToken).ConfigureAwait(false);
        LogNotificationShown(_logger, account.Id, messages.Count);
    }

    private bool ShouldNotify(SyncCompletedEventArgs args, GeneralSettings general, AccountSettings? account)
    {
        if (!general.NotificationsEnabled)
        {
            return false;
        }

        if (account is null || !account.Notifications.Enabled)
        {
            return false;
        }

        var localNow = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone);
        if (DoNotDisturbWindow.IsActive(general.DoNotDisturbFrom, general.DoNotDisturbUntil, TimeOnly.FromDateTime(localNow.DateTime)))
        {
            LogDoNotDisturb(_logger, args.AccountId, args.NewlyDiscovered.Count);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Newly discovered messages, without those of an initial listing (existing mailbox content)
    /// unless the user asked to be notified about them.
    /// </summary>
    private List<MessageKey> AnnounceableKeys(SyncCompletedEventArgs args, GeneralSettings general)
    {
        if (general.NotifyOnInitialSync || args.DiscoveredByInitialSync.Count == 0)
        {
            return [.. args.NewlyDiscovered];
        }

        var initial = args.DiscoveredByInitialSync.ToHashSet();
        var announceable = args.NewlyDiscovered.Where(k => !initial.Contains(k)).ToList();
        LogInitialSyncSuppressed(_logger, args.AccountId, args.NewlyDiscovered.Count - announceable.Count);
        return announceable;
    }

    private async Task<List<MessageSummary>> LoadUnreadCandidatesAsync(AccountId accountId, List<MessageKey> keys, CancellationToken cancellationToken)
    {
        var candidates = new List<MessageSummary>();
        foreach (var key in keys.Distinct().Take(MaxNotifiedMessagesPerCycle))
        {
            if (key.AccountId != accountId)
            {
                continue;
            }

            var cached = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);

            // Unknown read state (POP3) counts as unread; messages already gone are skipped.
            if (cached is not null && cached.Summary.IsRead != true)
            {
                candidates.Add(cached.Summary);
            }
        }

        return candidates;
    }

    private void OnSyncCompleted(object? sender, SyncCompletedEventArgs e)
    {
        var task = TrackedHandleAsync(e);
        lock (_pendingGate)
        {
            if (!task.IsCompleted)
            {
                _pending.Add(task);
            }
        }
    }

    private async Task TrackedHandleAsync(SyncCompletedEventArgs args)
    {
        try
        {
            await HandleSyncCompletedAsync(args, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogNotificationFailed(_logger, args.AccountId, ex);
        }
        finally
        {
            lock (_pendingGate)
            {
                _pending.RemoveWhere(t => t.IsCompleted);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Native notifications are not available; new-mail notifications are disabled.")]
    private static partial void LogNotificationsUnsupported(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Initial synchronization of account {AccountId}: {Count} message(s) not announced.")]
    private static partial void LogInitialSyncSuppressed(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Do-not-disturb active: {Count} new message(s) of account {AccountId} not announced.")]
    private static partial void LogDoNotDisturb(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "All {Count} candidate message(s) of account {AccountId} were already notified.")]
    private static partial void LogAllAlreadyNotified(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification shown for account {AccountId} ({Count} message(s)).")]
    private static partial void LogNotificationShown(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Showing the new-mail notification of account {AccountId} failed.")]
    private static partial void LogNotificationFailed(ILogger logger, AccountId accountId, Exception exception);
}
