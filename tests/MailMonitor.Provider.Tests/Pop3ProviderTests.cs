using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Provider.Tests.FakeServers;

namespace MailMonitor.Provider.Tests;

/// <summary>POP3 listing, retrieval and the deletion transaction against <see cref="FakePop3Server"/>.</summary>
public sealed class Pop3ProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sync_ListsUidlsAsCompleteSnapshot_WithTopHeaders_AndUnknownReadState()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("uid-1", TestHarness.Message("First"));
        fixture.Server.Add("uid-2", TestHarness.MessageWithAttachment("Second"));

        var result = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.StartsWith("pop3-ack:", result.NextCursor, StringComparison.Ordinal);
        Assert.Equal(["uid-1", "uid-2"], result.CompleteIdSet!.Order(StringComparer.Ordinal));
        var first = result.Upserts.Single(u => u.Key.ProviderMessageId == "uid-1");
        Assert.Equal("First", first.Subject);
        Assert.Equal("alice@example.com", first.From!.Address);
        Assert.Null(first.IsRead);
        Assert.Null(first.IsFlagged);
        Assert.NotNull(first.SizeBytes);
        Assert.Equal(["INBOX"], first.FolderIds);
        Assert.Null(result.Upserts.Single(u => u.Key.ProviderMessageId == "uid-2").HasAttachments);
        Assert.Equal(0, fixture.Server.RetrCount);
        Assert.Contains(fixture.Server.Transcript, c => c.Command.StartsWith("TOP", StringComparison.OrdinalIgnoreCase));

        var caps = fixture.Provider.Capabilities;
        Assert.True(caps.HasFlag(ProviderCapabilities.PermanentDelete | ProviderCapabilities.HeadersOnlyRetrieval | ProviderCapabilities.ExactSize));
        Assert.False(caps.HasFlag(ProviderCapabilities.ServerReadState));
        Assert.False(caps.HasFlag(ProviderCapabilities.MoveToTrash));
        Assert.False(caps.HasFlag(ProviderCapabilities.Folders));
    }

    [Fact]
    public async Task SecondSync_FetchesOnlyNewHeaders_AndReflectsRemovals()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("uid-1", TestHarness.Message("First"));
        fixture.Server.Add("uid-2", TestHarness.Message("Second"));
        await fixture.SyncAsync();

        fixture.Server.RemoveExternally("uid-1");
        fixture.Server.Add("uid-3", TestHarness.Message("Third"));
        var topsBefore = fixture.Server.Transcript.Count(c => c.Command.StartsWith("TOP", StringComparison.OrdinalIgnoreCase));
        var result = await fixture.SyncAsync();

        Assert.Equal(["uid-2", "uid-3"], result.CompleteIdSet!.Order(StringComparer.Ordinal));
        Assert.Equal("Third", Assert.Single(result.Upserts).Subject);
        Assert.Equal(topsBefore + 1, fixture.Server.Transcript.Count(c => c.Command.StartsWith("TOP", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task InitialSync_OverLimit_ReadsOnlyNewestHeaders_ButSnapshotIsComplete()
    {
        await using var fixture = await Fixture.CreateAsync();
        for (var i = 1; i <= 5; i++)
        {
            fixture.Server.Add($"uid-{i}", TestHarness.Message($"M{i}"));
        }

        var result = await fixture.SyncAsync(2);
        var next = await fixture.SyncAsync(2);

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.Equal(5, result.CompleteIdSet!.Count);
        Assert.Equal(["M4", "M5"], result.Upserts.Select(u => u.Subject).Order());
        Assert.Empty(next.Upserts);
    }

    [Fact]
    public async Task WithoutTop_SmallMessagesUseRetrFallback_LargeOnesAreListedWithoutHeaders()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsTop = false }, configure: o => o.Pop3HeaderFallbackMaxBytes = 600);
        fixture.Server.Add("small", TestHarness.Message("Small"));
        fixture.Server.Add("large", TestHarness.Message("Large", body: new string('x', 2000)));

        var result = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.Equal("Small", result.Upserts.Single(u => u.Key.ProviderMessageId == "small").Subject);
        var large = result.Upserts.Single(u => u.Key.ProviderMessageId == "large");
        Assert.Equal(string.Empty, large.Subject);
        Assert.NotNull(large.SizeBytes);
        Assert.Equal(1, fixture.Server.RetrCount);
        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.HeadersOnlyRetrieval));

        // A session that used RETR ends without QUIT, so a server deleting retrieved mail never enters UPDATE.
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase));

        var key = new MessageKey(fixture.Account.Id, "large");
        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.GetHeadersAsync(key, Ct));
        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
    }

    [Fact]
    public async Task ExpireZero_RetrIsNeverUsed()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsTop = false, ExpireZero = true });
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.SyncAsync();
        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.DownloadRawMessageAsync(new MessageKey(fixture.Account.Id, "a"), Stream.Null, 1_000_000, Ct));

        Assert.Equal(string.Empty, Assert.Single(result.Upserts).Subject);
        Assert.Equal(ProviderErrorCategory.NotSupported, error.Category);
        Assert.Equal(0, fixture.Server.RetrCount);
        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.RawMime));
    }

    [Fact]
    public async Task WithoutUidl_ListsByHeaderHash_AndRefusesDeletion()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsUidl = false });
        fixture.Server.Add("ignored", TestHarness.Message("A", messageId: "a"));
        fixture.Server.Add("ignored2", TestHarness.Message("B", messageId: "b"));

        var first = await fixture.SyncAsync();
        var second = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.CompleteSnapshot, first.Kind);
        Assert.All(first.CompleteIdSet!, id => Assert.StartsWith("hdr:", id, StringComparison.Ordinal));
        Assert.Equal(first.CompleteIdSet!.Order(), second.CompleteIdSet!.Order());
        Assert.Empty(second.Upserts);
        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.PermanentDelete));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [first.Upserts[0].Key]), Ct);
        Assert.Equal(OperationState.Rejected, Assert.Single(result.Outcomes).State);
        Assert.Equal(2, fixture.Server.Uids.Count);
    }

    [Fact]
    public async Task HeadersAndDownload_ByUidl()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("a", TestHarness.Message("Hello", body: "Body text"));
        var key = new MessageKey(fixture.Account.Id, "a");

        var headers = await fixture.Provider.GetHeadersAsync(key, Ct);
        using var raw = new MemoryStream();
        await fixture.Provider.DownloadRawMessageAsync(key, raw, 1_000_000, Ct);
        var tooSmall = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.DownloadRawMessageAsync(key, Stream.Null, 10, Ct));

        Assert.Contains(headers, h => h.Key == "Subject" && h.Value == "Hello");
        Assert.Contains("Body text", System.Text.Encoding.UTF8.GetString(raw.ToArray()), StringComparison.Ordinal);
        Assert.Equal(ProviderErrorCategory.LimitExceeded, tooSmall.Category);
        Assert.Single(fixture.Server.Uids);
    }

    [Fact]
    public async Task Delete_MapsUidlInAFreshSession_EvenWhenNumbersShifted()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("a", TestHarness.Message("A"));
        fixture.Server.Add("b", TestHarness.Message("B"));
        fixture.Server.Add("c", TestHarness.Message("C"));
        await fixture.SyncAsync();

        // Another client deletes "a": "c" moves from message number 3 to 2.
        fixture.Server.RemoveExternally("a");
        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "c")]), Ct);

        Assert.True(result.AllConfirmed, result.Outcomes[0].Detail);
        Assert.Equal(["b"], fixture.Server.Uids);
        Assert.Contains(fixture.Server.Transcript, c => c.Command == "DELE 2");
    }

    [Fact]
    public async Task Delete_DeleError_FailsThatMessageOnly()
    {
        var options = new FakePop3Options();
        options.DeleErrorUids.Add("b");
        await using var fixture = await Fixture.CreateAsync(options);
        fixture.Server.Add("a", TestHarness.Message("A"));
        fixture.Server.Add("b", TestHarness.Message("B"));
        fixture.Server.Add("c", TestHarness.Message("C"));

        var keys = new[] { "a", "b", "c" }.Select(u => new MessageKey(fixture.Account.Id, u)).ToList();
        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, keys), Ct);

        Assert.Equal(OperationState.Confirmed, result.Outcomes[0].State);
        Assert.Equal(OperationState.Failed, result.Outcomes[1].State);
        Assert.Equal(OperationState.Confirmed, result.Outcomes[2].State);
        Assert.Equal(["b"], fixture.Server.Uids);
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.StartsWith("RSET", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Delete_ConnectionDroppedBeforeQuitCommit_FailsAndServerIsUnchanged()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { DropBeforeQuitCommit = true });
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
        Assert.Equal(["a"], fixture.Server.Uids);
    }

    [Fact]
    public async Task Delete_QuitFails_IsFailedAfterVerification()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { QuitFails = true });
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
        Assert.Equal(["a"], fixture.Server.Uids);
    }

    [Fact]
    public async Task Delete_QuitResponseLost_ButVerified_IsConfirmed()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { DropAfterQuitCommit = true });
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Confirmed, Assert.Single(result.Outcomes).State);
        Assert.Empty(fixture.Server.Uids);
    }

    [Fact]
    public async Task Delete_QuitResponseLost_AndVerificationImpossible_IsAmbiguous()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { DropAfterQuitCommit = true, RefuseConnectionsAfterCommit = true });
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(result.Outcomes).State);
    }

    [Fact]
    public async Task Delete_UnknownUidl_FailsWithNotFound_AndSendsNoDele()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("a", TestHarness.Message("A"));

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "zzz")]), Ct);

        Assert.Equal(nameof(ProviderErrorCategory.NotFound), Assert.Single(result.Outcomes).ErrorCode);
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.StartsWith("DELE", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(MessageOperationKind.MoveToTrash)]
    [InlineData(MessageOperationKind.MarkRead)]
    [InlineData(MessageOperationKind.Flag)]
    public async Task UnsupportedOperations_AreRejectedWithoutNetwork(MessageOperationKind kind)
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, kind, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Rejected, Assert.Single(result.Outcomes).State);
        Assert.Equal(0, fixture.Server.ConnectionCount);
    }

    [Fact]
    public async Task ReadOnlyAccount_DeleteIsRejectedWithoutNetwork()
    {
        await using var fixture = await Fixture.CreateAsync(accessMode: AccessMode.ReadOnly);

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        Assert.Equal(OperationState.Rejected, Assert.Single(result.Outcomes).State);
        Assert.Equal(0, fixture.Server.ConnectionCount);
    }

    [Fact]
    public async Task Folders_AreTheImplicitInboxOnly_AndOtherFoldersAreNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();

        var folder = Assert.Single(await fixture.Provider.GetFoldersAsync(Ct));
        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.SynchronizeAsync(new SyncRequest { FolderId = "Sent" }, Ct));

        Assert.Equal(FolderRole.Inbox, folder.Role);
        Assert.Equal(ProviderErrorCategory.NotFound, error.Category);
    }

    [Fact]
    public async Task OversizedHeader_IsListedAsMalformed_AndDoesNotBlockMonitoring()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("uid-1", TestHarness.Message("Good"));
        fixture.Server.Add("uid-2", TestHarness.Message("Poison", to: FoldedAddressList(70 * 1024)));

        var first = await fixture.SyncAsync();
        var second = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.CompleteSnapshot, first.Kind);
        Assert.Equal(["uid-1", "uid-2"], first.Upserts.Select(u => u.Key.ProviderMessageId).Order(StringComparer.Ordinal));
        Assert.Equal("Good", first.Upserts.Single(u => u.Key.ProviderMessageId == "uid-1").Subject);
        var poison = first.Upserts.Single(u => u.Key.ProviderMessageId == "uid-2");
        Assert.Equal(string.Empty, poison.Subject);
        Assert.Null(poison.From);
        Assert.Empty(second.Upserts);
        Assert.Contains("malformed header block", fixture.Harness.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Poison", fixture.Harness.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectionDropDuringHeaders_LosesNoMessage()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { DropOnTopUids = { "uid-2" } });
        fixture.Server.Add("uid-1", TestHarness.Message("First"));
        fixture.Server.Add("uid-2", TestHarness.Message("Second"));

        await Assert.ThrowsAsync<MailProviderException>(() => fixture.SyncAsync());
        fixture.Server.Options.DropOnTopUids.Clear();
        var retry = await fixture.SyncAsync();

        Assert.Equal(["First", "Second"], retry.Upserts.Select(u => u.Subject).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ListingWhoseApplicationFailed_IsReportedAgain_UntilItsCursorComesBack()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.Add("uid-1", TestHarness.Message("First"));

        var notApplied = await fixture.SyncAsync(applied: false);
        fixture.Server.Add("uid-2", TestHarness.Message("Second"));
        var replay = await fixture.SyncAsync();
        var afterAck = await fixture.SyncAsync();

        Assert.Equal("First", Assert.Single(notApplied.Upserts).Subject);
        Assert.Equal(["First", "Second"], replay.Upserts.Select(u => u.Subject).Order(StringComparer.Ordinal));
        Assert.Empty(afterAck.Upserts);
        Assert.NotEqual(replay.NextCursor, afterAck.NextCursor);

        // Headers of the replayed message were not read again.
        Assert.Equal(2, fixture.Server.Transcript.Count(c => c.Command.StartsWith("TOP", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task WithoutUidl_ListingWhoseApplicationFailed_IsReportedAgain()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsUidl = false });
        fixture.Server.Add("ignored", TestHarness.Message("A", messageId: "a"));

        await fixture.SyncAsync(applied: false);
        var replay = await fixture.SyncAsync();
        var afterAck = await fixture.SyncAsync();

        Assert.Equal("A", Assert.Single(replay.Upserts).Subject);
        Assert.Empty(afterAck.Upserts);
    }

    [Fact]
    public async Task RetrFallback_ServerSendingMoreThanAnnounced_IsStoppedAndNotUsedAgain()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsTop = false, AnnouncedSizes = { ["big"] = 300 } }, configure: o => o.Pop3HeaderFallbackMaxBytes = 600);
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        // The cut-off session is discarded; the same call lists again in a new session without RETR.
        var result = await fixture.SyncAsync();

        Assert.Equal(string.Empty, Assert.Single(result.Upserts).Subject);
        Assert.Equal(1, fixture.Server.RetrCount);
        Assert.Equal(2, LoginCount(fixture.Server));
    }

    [Fact]
    public async Task RetrFallback_ServerSendingMoreThanAnnounced_WithLoginDelay_FailsOnce_ThenListsWithoutHeaders()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { SupportsTop = false, LoginDelaySeconds = 300, AnnouncedSizes = { ["big"] = 300 } }, configure: o => o.Pop3HeaderFallbackMaxBytes = 600);
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.SyncAsync());
        var next = await fixture.SyncAsync();

        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
        Assert.Contains("more data than the size it announced", error.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, Assert.Single(next.Upserts).Subject);
        Assert.Equal(1, fixture.Server.RetrCount);
    }

    [Fact]
    public async Task Sync_TopResponseLargerThanLimit_IsCutOff_AndMessageIsListedWithoutHeaders()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { TopSendsWholeMessageUids = { "big" } }, configure: o => o.Pop3HeaderMaxBytes = 64 * 1024);
        fixture.Server.Add("small", TestHarness.Message("Small"));
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        var result = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.Equal(["big", "small"], result.CompleteIdSet!.Order(StringComparer.Ordinal));
        Assert.Equal("Small", result.Upserts.Single(u => u.Key.ProviderMessageId == "small").Subject);
        var big = result.Upserts.Single(u => u.Key.ProviderMessageId == "big");
        Assert.Equal(string.Empty, big.Subject);
        Assert.Null(big.From);
        Assert.True(big.SizeBytes > 4 * 1024 * 1024);
        Assert.Equal(0, fixture.Server.RetrCount);

        // First session cut off during the oversized TOP, second session listed without asking for it again.
        Assert.Equal(2, LoginCount(fixture.Server));
        Assert.Equal(1, TopCount(fixture.Server, 2));

        // Later listings do not ask again either.
        await fixture.SyncAsync();
        Assert.Equal(1, TopCount(fixture.Server, 2));
    }

    [Fact]
    public async Task Sync_TopResponseLargerThanLimit_WithLoginDelay_FailsOnce_ThenListsWithoutHeaders()
    {
        await using var fixture = await Fixture.CreateAsync(
            new FakePop3Options { LoginDelaySeconds = 300, TopSendsWholeMessageUids = { "big" } },
            configure: o => o.Pop3HeaderMaxBytes = 64 * 1024);
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        // LOGIN-DELAY forbids an immediate second login, so the call fails instead of retrying.
        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.SyncAsync());
        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
        Assert.Contains("header block larger than the limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, LoginCount(fixture.Server));

        var next = await fixture.SyncAsync();

        Assert.Equal(string.Empty, Assert.Single(next.Upserts).Subject);
        Assert.Equal(1, TopCount(fixture.Server, 1));
    }

    [Fact]
    public async Task Sync_WithoutUidl_OversizedTop_LeavesThatMessageOutOfAPartialListing()
    {
        await using var fixture = await Fixture.CreateAsync(
            new FakePop3Options { SupportsUidl = false, TopSendsWholeMessageUids = { "big" } },
            configure: o => o.Pop3HeaderMaxBytes = 64 * 1024);
        fixture.Server.Add("small", TestHarness.Message("Small"));
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        var result = await fixture.SyncAsync();

        Assert.Equal(SyncResultKind.Partial, result.Kind);
        Assert.Null(result.CompleteIdSet);
        Assert.Equal("Small", Assert.Single(result.Upserts).Subject);
        Assert.Equal(1, TopCount(fixture.Server, 2));
    }

    [Fact]
    public async Task GetHeaders_TopResponseLargerThanLimit_IsLimitExceeded()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { TopSendsWholeMessageUids = { "big" } }, configure: o => o.Pop3HeaderMaxBytes = 64 * 1024);
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));

        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.GetHeadersAsync(new MessageKey(fixture.Account.Id, "big"), Ct));

        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
        Assert.Equal(0, fixture.Server.RetrCount);
    }

    [Fact]
    public async Task Sync_TopWithinLimit_IsUnaffected()
    {
        await using var fixture = await Fixture.CreateAsync(configure: o => o.Pop3HeaderMaxBytes = 64 * 1024);
        fixture.Server.Add("large-body", TestHarness.Message("Large body", body: new string('x', 4 * 1024 * 1024)));

        var result = await fixture.SyncAsync();

        Assert.Equal("Large body", Assert.Single(result.Upserts).Subject);
        Assert.Equal(1, LoginCount(fixture.Server));
    }

    [Fact]
    public async Task Delete_WithLoginDelay_IsPending_BecauseTheConfirmingLoginIsNotAllowedYet()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { LoginDelaySeconds = 300 });
        fixture.Server.Add("a", TestHarness.Message("A"));
        await fixture.SyncAsync();
        var logins = LoginCount(fixture.Server);

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [new MessageKey(fixture.Account.Id, "a")]), Ct);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(OperationState.Pending, outcome.State);
        Assert.Equal("VerificationDeferred", outcome.ErrorCode);
        Assert.Empty(fixture.Server.Uids);
        Assert.Equal(logins + 1, LoginCount(fixture.Server));
    }

    [Fact]
    public void Options_NonPositiveHeaderLimit_IsRejected()
    {
        var options = new Providers.MailKit.MailKitProviderOptions { Pop3HeaderMaxBytes = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new Providers.MailKit.MailKitProviderFactory(options, secretStore: null));
    }

    private static int LoginCount(FakePop3Server server) =>
        server.Transcript.Count(c => c.Command.StartsWith("PASS", StringComparison.OrdinalIgnoreCase));

    private static int TopCount(FakePop3Server server, int messageNumber) =>
        server.Transcript.Count(c => c.Command == string.Create(System.Globalization.CultureInfo.InvariantCulture, $"TOP {messageNumber} 0"));

    [Fact]
    public async Task Download_ServerSendingMoreThanAnnounced_IsStoppedAtTheLimit()
    {
        await using var fixture = await Fixture.CreateAsync(new FakePop3Options { AnnouncedSizes = { ["big"] = 300 } });
        fixture.Server.Add("big", TestHarness.Message("Big", body: new string('x', 4 * 1024 * 1024)));
        using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.DownloadRawMessageAsync(new MessageKey(fixture.Account.Id, "big"), destination, 10_000, Ct));

        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
        Assert.Contains("more data than the size it announced", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public void ByteLimitProgress_CancelsOnceWhenTheLimitIsPassed()
    {
        using var cancellation = new CancellationTokenSource();
        var progress = new Providers.MailKit.Pop3.Pop3MailProvider.ByteLimitProgress(100, cancellation);

        progress.Report(100);
        Assert.False(progress.Exceeded);
        Assert.False(cancellation.IsCancellationRequested);

        progress.Report(101, 5000);
        Assert.True(progress.Exceeded);
        Assert.True(cancellation.IsCancellationRequested);
        progress.Report(102);
    }

    /// <summary>A To header folded over many short lines, longer than MimeKit's header length limit.</summary>
    private static string FoldedAddressList(int length)
    {
        var builder = new System.Text.StringBuilder("a0@example.com");
        for (var i = 1; builder.Length < length; i++)
        {
            builder.Append(",\r\n a").Append(i).Append("@example.com");
        }

        return builder.ToString();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(FakePop3Server server, AccountSettings account, IMailProvider provider, TestHarness harness)
        {
            Server = server;
            Account = account;
            Provider = provider;
            Harness = harness;
        }

        public TestHarness Harness { get; }

        /// <summary>The cursor of the last applied listing, as the coordinator would pass it back.</summary>
        public string? Cursor { get; set; }

        /// <summary>Synchronizes like the coordinator: passes the cursor of the previous (applied) listing and stores the new one.</summary>
        public async Task<SyncResult> SyncAsync(int initialMessageLimit = 500, bool applied = true)
        {
            var result = await Provider.SynchronizeAsync(new SyncRequest { Cursor = Cursor, InitialMessageLimit = initialMessageLimit }, Ct);
            if (applied)
            {
                Cursor = result.NextCursor;
            }

            return result;
        }

        public FakePop3Server Server { get; }

        public AccountSettings Account { get; }

        public IMailProvider Provider { get; }

        public static async Task<Fixture> CreateAsync(FakePop3Options? options = null, AccessMode accessMode = AccessMode.Manage, Action<Providers.MailKit.MailKitProviderOptions>? configure = null)
        {
            var harness = await TestHarness.CreateAsync();
            var server = new FakePop3Server(FakeTlsMode.Implicit, options);
            var account = harness.Account(MailProtocol.Pop3, server.Port, accessMode: accessMode);
            return new Fixture(server, account, harness.Factory(configure: configure).Create(account), harness);
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
