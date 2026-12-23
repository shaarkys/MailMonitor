using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Notifications;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Core.Tests.Application;

public sealed class NotificationCoordinatorTests
{
    // 12:00 UTC is 13:00 in the test zone (UTC+1).
    private static readonly DateTimeOffset Noon = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo TestZone = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");

    private readonly InMemoryConfigurationStore _store = new();
    private readonly InMemoryMailboxCache _cache = new();
    private readonly ISyncCoordinator _sync = Substitute.For<ISyncCoordinator>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly List<NotificationContent> _shown = [];
    private readonly FakeTimeProvider _time = new(Noon);
    private readonly AccountSettings _account = TestAccounts.Mock("Work mail");

    public NotificationCoordinatorTests()
    {
        _time.SetLocalTimeZone(TestZone);
        _notifications.IsSupported.Returns(true);
        _notifications.ShowAsync(Arg.Do<NotificationContent>(c => { lock (_shown) { _shown.Add(c); } }), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _store.Current = new AppConfiguration { Accounts = [_account] };
    }

    [Fact]
    public async Task NewUnreadMessages_ProduceOneAggregatedNotificationPerCycle()
    {
        var keys = AddMessages(("m1", false, "Alice", "Hello"), ("m2", null, "Bob", "Ahoj"), ("m3", false, "Carol", "Third"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        var content = Assert.Single(_shown);
        Assert.Equal("3 new messages – Work mail", content.Title);
        Assert.Contains("Alice: Hello", content.Body, StringComparison.Ordinal);
        Assert.Contains("Bob: Ahoj", content.Body, StringComparison.Ordinal);
        Assert.True(content.ContainsSensitiveContent);
        Assert.Equal("account:" + _account.Id, content.ActivationArgument);

        var details = content.NewMail!;
        Assert.Equal((_account.Id, "Work mail", 3, false), (details.AccountId, details.AccountName, details.MessageCount, details.DetailsHidden));
        Assert.NotNull(details.AccountColor);
        Assert.Equal(keys, details.Messages.Select(m => m.Key));
        Assert.Equal(("Alice", "Hello"), (details.Messages[0].Sender, details.Messages[0].Subject));
    }

    [Fact]
    public async Task StructuredDetails_AreCleanedAndCapped_ButCountEveryMessage()
    {
        var keys = AddMessages([.. Enumerable.Range(0, 25).Select(i => ("m" + i, (bool?)false, "Ali\u202Ece", "Line\r\ntwo\u0007"))]);

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        var details = Assert.Single(_shown).NewMail!;
        Assert.Equal(25, details.MessageCount);
        Assert.Equal(NewMailDetails.MaxListedMessages, details.Messages.Count);
        Assert.All(details.Messages, m => Assert.Equal(("Alice", "Line two"), (m.Sender, m.Subject)));
    }

    [Fact]
    public async Task ReadMessages_AreNotAnnounced()
    {
        var keys = AddMessages(("m1", true, "Alice", "Read already"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task MessagesReadLocally_AreNotAnnounced()
    {
        var keys = AddMessages(("m1", null, "Alice", "Read by a rule"), ("m2", null, "Bob", "Unread"));
        await _cache.SetLocalReadAsync([keys[0]], read: true, TestContext.Current.CancellationToken);

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        var content = Assert.Single(_shown);
        Assert.Contains("Bob: Unread", content.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", content.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ledger_PreventsDuplicates_AcrossCyclesAndRestarts()
    {
        var keys = AddMessages(("m1", false, "Alice", "One"), ("m2", false, "Bob", "Two"));
        _cache.MarkAsNotified(keys[0]);

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        // A "restarted" coordinator sees the same messages reported again.
        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        var content = Assert.Single(_shown);
        Assert.Equal("New message – Work mail", content.Title);
        Assert.Equal("Bob: Two", content.Body);
    }

    [Fact]
    public async Task InitialSync_IsSuppressedByDefault_AndDoesNotConsumeTheLedger()
    {
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await Create().HandleSyncCompletedAsync(Completed(keys, initial: true), TestContext.Current.CancellationToken);

        Assert.Empty(_shown);
        Assert.Equal(keys, await _cache.MarkNotifiedAsync(keys, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OnlyMessagesOfAnInitialListing_AreSuppressed_WhenACycleMixesScopes()
    {
        // Folder A was already synchronized (new arrival), folder B was added later (initial listing).
        var keys = AddMessages(("new", false, "Alice", "Fresh"), ("old", false, "Bob", "Existing"));
        var args = new SyncCompletedEventArgs
        {
            AccountId = _account.Id,
            Success = false,
            NewlyDiscovered = keys,
            DiscoveredByInitialSync = [keys[1]],
            WasInitialSync = true,
        };

        await Create().HandleSyncCompletedAsync(args, TestContext.Current.CancellationToken);

        var content = Assert.Single(_shown);
        Assert.Equal("Alice: Fresh", content.Body);
        Assert.Equal([keys[1]], await _cache.MarkNotifiedAsync([keys[1]], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InitialSync_IsAnnouncedWhenEnabled()
    {
        _store.Current = _store.Current with { General = new GeneralSettings { NotifyOnInitialSync = true } };
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await Create().HandleSyncCompletedAsync(Completed(keys, initial: true), TestContext.Current.CancellationToken);

        Assert.Single(_shown);
    }

    [Fact]
    public async Task TheListingAfterAMailboxReset_IsNeverAnnounced_ButNewMailInTheSameCycleIs()
    {
        _store.Current = _store.Current with { General = new GeneralSettings { NotifyOnInitialSync = true } };
        var keys = AddMessages(("new", false, "Alice", "Fresh"), ("old", false, "Bob", "Existing"));
        var args = new SyncCompletedEventArgs
        {
            AccountId = _account.Id,
            Success = true,
            NewlyDiscovered = keys,
            DiscoveredByInitialSync = [keys[1]],
            WasInitialSync = true,
            IsListingAfterReset = true,
        };

        await Create().HandleSyncCompletedAsync(args, TestContext.Current.CancellationToken);

        Assert.Equal("Alice: Fresh", Assert.Single(_shown).Body);
    }

    [Fact]
    public async Task HiddenDetails_OmitSenderAndSubject()
    {
        _store.Current = _store.Current with { General = new GeneralSettings { HideNotificationDetails = true } };
        var keys = AddMessages(("m1", false, "Alice Secret", "Confidential subject"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        var content = Assert.Single(_shown);
        Assert.DoesNotContain("Alice", content.Title + content.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Confidential", content.Title + content.Body, StringComparison.Ordinal);
        Assert.False(content.ContainsSensitiveContent);
        Assert.True(content.NewMail!.DetailsHidden);
        Assert.Empty(content.NewMail.Messages);
        Assert.Equal(1, content.NewMail.MessageCount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DisabledNotifications_AreRespected(bool globalEnabled, bool accountEnabled)
    {
        _store.Current = new AppConfiguration
        {
            General = new GeneralSettings { NotificationsEnabled = globalEnabled },
            Accounts = [_account with { Notifications = new AccountNotificationSettings { Enabled = accountEnabled } }],
        };
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        Assert.Empty(_shown);
    }

    [Theory]
    [InlineData(21, 30, false)]
    [InlineData(22, 0, true)]
    [InlineData(23, 59, true)]
    [InlineData(3, 0, true)]
    [InlineData(6, 59, true)]
    [InlineData(7, 0, false)]
    [InlineData(13, 0, false)]
    public async Task DoNotDisturb_WrapsAroundMidnight_InLocalTime(int localHour, int localMinute, bool suppressed)
    {
        _store.Current = _store.Current with
        {
            General = new GeneralSettings { DoNotDisturbFrom = new TimeOnly(22, 0), DoNotDisturbUntil = new TimeOnly(7, 0) },
        };
        var localNow = new DateTimeOffset(2026, 12, 9, localHour, localMinute, 0, TimeSpan.FromHours(1));
        _time.AdjustTime(localNow.ToUniversalTime());
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        Assert.Equal(suppressed ? 0 : 1, _shown.Count);
    }

    [Theory]
    [InlineData(9, 0, 17, 0, 12, 0, true)]
    [InlineData(9, 0, 17, 0, 17, 0, false)]
    [InlineData(9, 0, 17, 0, 8, 59, false)]
    [InlineData(22, 0, 7, 0, 0, 0, true)]
    [InlineData(8, 0, 8, 0, 8, 0, false)]
    public void DoNotDisturbWindow_Evaluation(int fromH, int fromM, int untilH, int untilM, int nowH, int nowM, bool expected) =>
        Assert.Equal(expected, DoNotDisturbWindow.IsActive(new TimeOnly(fromH, fromM), new TimeOnly(untilH, untilM), new TimeOnly(nowH, nowM)));

    [Fact]
    public void DoNotDisturbWindow_IsDisabledWithoutBothBounds()
    {
        Assert.False(DoNotDisturbWindow.IsActive(null, new TimeOnly(7, 0), new TimeOnly(3, 0)));
        Assert.False(DoNotDisturbWindow.IsActive(new TimeOnly(22, 0), null, new TimeOnly(23, 0)));
    }

    [Fact]
    public async Task ForeignAccountKeys_AreIgnored()
    {
        var foreign = new MessageKey(AccountId.New(), "x1");
        _cache.AddMessage(new MessageSummary { Key = foreign, Subject = "Other", IsRead = false });

        await Create().HandleSyncCompletedAsync(Completed([foreign]), TestContext.Current.CancellationToken);

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task UnsupportedNotificationService_ShowsNothing()
    {
        _notifications.IsSupported.Returns(false);
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await Create().HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        await _notifications.DidNotReceive().ShowAsync(Arg.Any<NotificationContent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoNotificationServiceRegistered_IsTolerated()
    {
        var coordinator = new NotificationCoordinator(
            _sync, _store, _cache, new DefaultNotificationTextFormatter(), [], _time, NullLogger<NotificationCoordinator>.Instance);
        var keys = AddMessages(("m1", false, "Alice", "One"));

        await coordinator.HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CustomFormatter_IsUsed()
    {
        var formatter = Substitute.For<INotificationTextFormatter>();
        formatter.Format(Arg.Any<NewMailNotification>()).Returns(new NotificationText("Nová pošta", "Tělo"));
        var coordinator = new NotificationCoordinator(
            _sync, _store, _cache, formatter, [_notifications], _time, NullLogger<NotificationCoordinator>.Instance);
        var keys = AddMessages(("m1", false, "Alice", "One"), ("m2", false, "Bob", "Two"));

        await coordinator.HandleSyncCompletedAsync(Completed(keys), TestContext.Current.CancellationToken);

        Assert.Equal("Nová pošta", Assert.Single(_shown).Title);
        formatter.Received(1).Format(Arg.Is<NewMailNotification>(n => n.Messages.Count == 2 && n.AccountId == _account.Id && !n.HideDetails));
    }

    [Fact]
    public async Task SyncCompletedEvent_IsHandledAfterStart_AndFailuresAreContained()
    {
        var coordinator = Create();
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        var keys = AddMessages(("m1", false, "Alice", "One"));

        _sync.SyncCompleted += Raise.EventWith(_sync, Completed(keys));
        await TestWait.UntilAsync(() => { lock (_shown) { return _shown.Count == 1; } }, "notification shown");

        _notifications.ShowAsync(Arg.Any<NotificationContent>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("toast failed"));
        var more = AddMessages(("m2", false, "Bob", "Two"));
        _sync.SyncCompleted += Raise.EventWith(_sync, Completed(more));

        await coordinator.StopAsync(TestContext.Current.CancellationToken);

        _sync.SyncCompleted += Raise.EventWith(_sync, Completed(AddMessages(("m3", false, "Carol", "Three"))));
        await TestWait.SettleAsync();

        // Two attempts were recorded (the second one threw and was contained); nothing after StopAsync.
        lock (_shown)
        {
            Assert.Equal(["Alice: One", "Bob: Two"], _shown.Select(c => c.Body));
        }
    }

    [Fact]
    public void Formatter_SanitizesUntrustedText_AndLimitsTheList()
    {
        var formatter = new DefaultNotificationTextFormatter();
        var messages = Enumerable.Range(1, 5)
            .Select(i => new MessageSummary
            {
                Key = new MessageKey(_account.Id, "m" + i),
                From = new MailAddress("Evil‮gnp.exe\r\nInjected", "evil@example.test"),
                Subject = "Line1\nLine2\u0007",
            })
            .ToList();

        var text = formatter.Format(new NewMailNotification(_account.Id, "Acct", messages, HideDetails: false));

        Assert.Equal("5 new messages – Acct", text.Title);
        Assert.DoesNotContain('‮', text.Body);
        Assert.DoesNotContain('\u0007', text.Body);
        Assert.Contains("Evilgnp.exe Injected: Line1 Line2", text.Body, StringComparison.Ordinal);
        Assert.EndsWith("…and 2 more", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Formatter_UsesPlaceholdersForMissingSenderAndSubject()
    {
        var text = new DefaultNotificationTextFormatter().Format(new NewMailNotification(
            _account.Id, "Acct", [new MessageSummary { Key = new MessageKey(_account.Id, "m1") }], HideDetails: false));

        Assert.Equal("(unknown sender): (no subject)", text.Body);
    }

    private NotificationCoordinator Create() => new(
        _sync, _store, _cache, new DefaultNotificationTextFormatter(), [_notifications], _time, NullLogger<NotificationCoordinator>.Instance);

    private SyncCompletedEventArgs Completed(IReadOnlyList<MessageKey> keys, bool initial = false) => new()
    {
        AccountId = _account.Id,
        Success = true,
        NewlyDiscovered = keys,
        DiscoveredByInitialSync = initial ? keys : [],
        WasInitialSync = initial,
    };

    private List<MessageKey> AddMessages(params (string Id, bool? IsRead, string Sender, string Subject)[] messages)
    {
        var keys = new List<MessageKey>();
        var offset = 0;
        foreach (var (id, isRead, sender, subject) in messages)
        {
            var key = new MessageKey(_account.Id, id);
            _cache.AddMessage(new MessageSummary
            {
                Key = key,
                From = new MailAddress(sender, sender.ToLowerInvariant().Replace(' ', '.') + "@example.com"),
                Subject = subject,
                IsRead = isRead,
                ReceivedUtc = Noon.AddMinutes(-offset++),
            });
            keys.Add(key);
        }

        return keys;
    }
}
