using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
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
/// When rule processing is available, messages a rule marked with SuppressNotification are recorded in the ledger but
/// not announced, and a rule's PlaySound request selects the notification sound. Rules run before this handler: the sync
/// coordinator awaits its cycle processors (rules) before raising <c>SyncCompleted</c>, and messages without a current
/// rule result (for example from a cancelled cycle) are evaluated here first. Messages that an operation (a rule action
/// or the user) already marked read or moved away (confirmed or pending) are recorded in the ledger but not announced.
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
    private readonly IRuleProcessingService? _rules;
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
        ILogger<NotificationCoordinator> logger,
        IRuleProcessingService? rules = null)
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
        _rules = rules;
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

        var (candidates, handled) = await LoadUnreadCandidatesAsync(args.AccountId, announceable, cancellationToken).ConfigureAwait(false);
        if (handled.Count > 0)
        {
            // Rules run before this handler: a message a rule trashed, reported as spam or marked read in this cycle is
            // still cached as unread until the next sync, but it must not be announced (now or later).
            await _cache.MarkNotifiedAsync(handled, cancellationToken).ConfigureAwait(false);
            LogHandledByOperation(_logger, args.AccountId, handled.Count);
        }

        if (candidates.Count == 0)
        {
            return;
        }

        // Rule-based suppression happens before the ledger is updated, so suppressed messages are recorded as handled
        // consistently and never announced later.
        var ruleSound = (string?)null;
        var ruleSoundRequested = false;
        if (_rules is not null)
        {
            var annotations = await GetAnnotationsAsync(args.AccountId, candidates, cancellationToken).ConfigureAwait(false);
            var suppressed = candidates.Where(c => annotations.TryGetValue(c.Key, out var a) && a.SuppressNotification).ToList();
            if (suppressed.Count > 0)
            {
                await _cache.MarkNotifiedAsync([.. suppressed.Select(c => c.Key)], cancellationToken).ConfigureAwait(false);
                candidates = [.. candidates.Except(suppressed)];
                LogSuppressedByRules(_logger, args.AccountId, suppressed.Count);
                if (candidates.Count == 0)
                {
                    return;
                }
            }

            foreach (var candidate in candidates.OrderByDescending(c => c.ReceivedUtc))
            {
                if (annotations.TryGetValue(candidate.Key, out var annotation) && annotation.SoundRequested)
                {
                    ruleSoundRequested = true;
                    ruleSound ??= annotation.SoundName;
                }
            }
        }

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
            SoundName: NotificationSounds.Choose(ruleSoundRequested, ruleSound, account.Notifications.SoundName, general.DefaultSoundName),
            ContainsSensitiveContent: !general.HideNotificationDetails,
            ActivationArgument: "account:" + account.Id,
            NewMail: CreateDetails(account, messages, configuration.Accounts, general.HideNotificationDetails));

        await notificationService.ShowAsync(content, cancellationToken).ConfigureAwait(false);
        LogNotificationShown(_logger, account.Id, messages.Count);
    }

    /// <summary>The announcement in structured form; without any message data when details are hidden.</summary>
    private static NewMailDetails CreateDetails(
        AccountSettings account,
        List<MessageSummary> messages,
        IReadOnlyList<AccountSettings> accounts,
        bool hideDetails) => new(
            account.Id,
            NotificationTextSanitizer.Clean(account.DisplayName, 60),
            AccountColorPalette.ResolveAccounts(accounts).GetValueOrDefault(account.Id),
            messages.Count,
            hideDetails
                ? []
                : [.. messages.Take(NewMailDetails.MaxListedMessages).Select(m => new NewMailMessage(
                    m.Key,
                    CleanSender(m.From),
                    NotificationTextSanitizer.Clean(m.Subject, 200),
                    m.ReceivedUtc))],
            hideDetails);

    private static string CleanSender(MailAddress? from)
    {
        var name = NotificationTextSanitizer.Clean(from?.DisplayName, 80);
        return name.Length > 0 ? name : NotificationTextSanitizer.Clean(from?.Address, 80);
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
    /// unless the user asked to be notified about them. The new listing after a change of server or user name is never announced.
    /// </summary>
    private List<MessageKey> AnnounceableKeys(SyncCompletedEventArgs args, GeneralSettings general)
    {
        if ((general.NotifyOnInitialSync && !args.IsListingAfterReset) || args.DiscoveredByInitialSync.Count == 0)
        {
            return [.. args.NewlyDiscovered];
        }

        var initial = args.DiscoveredByInitialSync.ToHashSet();
        var announceable = args.NewlyDiscovered.Where(k => !initial.Contains(k)).ToList();
        LogInitialSyncSuppressed(_logger, args.AccountId, args.NewlyDiscovered.Count - announceable.Count);
        return announceable;
    }

    private async Task<(List<MessageSummary> Candidates, List<MessageKey> Handled)> LoadUnreadCandidatesAsync(
        AccountId accountId,
        List<MessageKey> keys,
        CancellationToken cancellationToken)
    {
        var candidates = new List<MessageSummary>();
        var handled = new List<MessageKey>();
        foreach (var key in keys.Distinct().Take(MaxNotifiedMessagesPerCycle))
        {
            if (key.AccountId != accountId)
            {
                continue;
            }

            var cached = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);

            // Unknown read state (POP3) counts as unread; messages already gone are skipped.
            if (cached is null || cached.Summary.IsRead == true)
            {
                continue;
            }

            // Read in this application (a rule marked a POP3 message read locally) or already handled by an operation.
            if (cached.Local.LocalRead == true || IsHandledByOperation(cached.Local))
            {
                handled.Add(key);
            }
            else
            {
                candidates.Add(cached.Summary);
            }
        }

        return (candidates, handled);
    }

    /// <summary>
    /// True when the latest operation marked the message read or moved it out of view (trash, spam, another folder,
    /// archive, deletion) and the server confirmed it or will confirm it later. Failed and ambiguous operations do not count.
    /// </summary>
    public static bool IsHandledByOperation(LocalMessageState local) =>
        local.LastOperationState is OperationState.Confirmed or OperationState.Pending
        && local.LastOperationKind is MessageOperationKind.MarkRead or MessageOperationKind.MoveToTrash or MessageOperationKind.MoveToFolder
            or MessageOperationKind.ReportSpam or MessageOperationKind.Archive or MessageOperationKind.DeletePermanently;

    /// <summary>Rule results of the candidates; on failure nothing is suppressed (a notification is preferred to a silent loss).</summary>
    private async Task<IReadOnlyDictionary<MessageKey, Core.Rules.RuleAnnotation>> GetAnnotationsAsync(
        AccountId accountId,
        List<MessageSummary> candidates,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _rules!.EnsureAnnotationsAsync(accountId, [.. candidates.Select(c => c.Key)], cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRuleLookupFailed(_logger, accountId, ex);
            return new Dictionary<MessageKey, Core.Rules.RuleAnnotation>();
        }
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} new message(s) of account {AccountId} not announced because of rules.")]
    private static partial void LogSuppressedByRules(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} new message(s) of account {AccountId} not announced because they were already marked read or moved.")]
    private static partial void LogHandledByOperation(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rule results for the notification of account {AccountId} are unavailable; nothing is suppressed.")]
    private static partial void LogRuleLookupFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification shown for account {AccountId} ({Count} message(s)).")]
    private static partial void LogNotificationShown(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Showing the new-mail notification of account {AccountId} failed.")]
    private static partial void LogNotificationFailed(ILogger logger, AccountId accountId, Exception exception);
}
