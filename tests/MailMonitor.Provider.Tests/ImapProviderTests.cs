using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Provider.Tests.FakeServers;

namespace MailMonitor.Provider.Tests;

/// <summary>IMAP synchronization, identity, retrieval and operations against <see cref="FakeImapServer"/>.</summary>
public sealed class ImapProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ folders and identity

    [Fact]
    public async Task GetFolders_MapsSpecialUseRoles_AndDeclaresMoveCapabilities()
    {
        await using var fixture = await Fixture.CreateAsync();

        var folders = await fixture.Provider.GetFoldersAsync(Ct);

        Assert.Contains(folders, f => f.Id == "INBOX" && f.Role == FolderRole.Inbox);
        Assert.Contains(folders, f => f.Id == "Trash" && f.Role == FolderRole.Trash);
        Assert.Contains(folders, f => f.Id == "Junk" && f.Role == FolderRole.Junk);
        Assert.Contains(folders, f => f.Id == "Archive" && f.Role == FolderRole.Archive);
        var caps = fixture.Provider.Capabilities;
        Assert.True(caps.HasFlag(ProviderCapabilities.MoveToTrash | ProviderCapabilities.RestoreFromTrash | ProviderCapabilities.Archive | ProviderCapabilities.ReportSpam | ProviderCapabilities.MoveToFolder | ProviderCapabilities.PermanentDelete | ProviderCapabilities.PushNotifications));
    }

    [Fact]
    public async Task WithoutSpecialUse_RolesComeFromNames()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { SpecialUse = false });

        var folders = await fixture.Provider.GetFoldersAsync(Ct);

        Assert.Contains(folders, f => f.Id == "Trash" && f.Role == FolderRole.Trash);
        Assert.Contains(folders, f => f.Id == "Junk" && f.Role == FolderRole.Junk);
    }

    [Fact]
    public async Task A_second_folder_with_a_trash_name_is_recognised_but_not_used_as_the_trash()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.CreateMailbox("Deleted Items", null);

        var folder = Assert.Single(await fixture.Provider.GetFoldersAsync(Ct), f => f.Id == "Deleted Items");

        Assert.Equal((FolderRole.None, FolderRole.Trash), (folder.Role, folder.NameRole));
    }

    [Fact]
    public async Task InitialSync_WithinLimit_IsCompleteSnapshot_WithDocumentedKeyAndCursorFormats()
    {
        await using var fixture = await Fixture.CreateAsync();
        var uid1 = fixture.Server.AddMessage("INBOX", TestHarness.Message("First"));
        var uid2 = fixture.Server.AddMessage("INBOX", TestHarness.MessageWithAttachment("Second"), null, "\\Seen", "\\Flagged");

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        var validity = fixture.Server.Mailbox("INBOX").UidValidity;
        Assert.Equal([$"INBOX\n{validity}\n{uid1}", $"INBOX\n{validity}\n{uid2}"], result.CompleteIdSet!.Order(StringComparer.Ordinal));
        Assert.Equal($"{validity}:0:{uid2 + 1}", result.NextCursor);
        var first = result.Upserts.Single(u => u.Subject == "First");
        Assert.Equal(fixture.Account.Id, first.Key.AccountId);
        Assert.False(first.IsRead);
        Assert.False(first.IsFlagged);
        Assert.False(first.HasAttachments);
        Assert.Equal("alice@example.com", first.From!.Address);
        Assert.Equal("Alice", first.From.DisplayName);
        Assert.Equal(["INBOX"], first.FolderIds);
        Assert.NotNull(first.SizeBytes);
        Assert.Contains("Subject", first.Headers.Keys);
        var second = result.Upserts.Single(u => u.Subject == "Second");
        Assert.True(second.IsRead);
        Assert.True(second.IsFlagged);
        Assert.True(second.HasAttachments);
    }

    [Fact]
    public async Task InitialSync_OverLimit_IsCompleteSnapshot_ButListsOnlyTheNewest()
    {
        await using var fixture = await Fixture.CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            fixture.Server.AddMessage("INBOX", TestHarness.Message($"M{i}"));
        }

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest { InitialMessageLimit = 2 }, Ct);

        // The ID set is complete (UID SEARCH ALL); only headers are limited (provider-contract.md §4.5).
        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.Equal(5, result.CompleteIdSet!.Count);
        Assert.Equal(["M3", "M4"], result.Upserts.Select(u => u.Subject).Order());
    }

    [Fact]
    public async Task QResync_UidValidityReset_OnFolderOverTheLimit_ResyncSnapshotDropsTheOldKeys()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { CondStore = true, QResync = true });
        for (var i = 0; i < 5; i++)
        {
            fixture.Server.AddMessage("INBOX", TestHarness.Message($"M{i}"));
        }

        var initial = await fixture.Provider.SynchronizeAsync(new SyncRequest { InitialMessageLimit = 2 }, Ct);
        var oldKeys = initial.CompleteIdSet!.ToList();
        fixture.Server.ResetUidValidity("INBOX", 777_777);

        var invalid = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = initial.NextCursor, InitialMessageLimit = 2 }, Ct);
        var resync = await fixture.Provider.SynchronizeAsync(new SyncRequest { InitialMessageLimit = 2 }, Ct);
        fixture.Server.AddMessage("INBOX", TestHarness.Message("After"));
        var next = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = resync.NextCursor, InitialMessageLimit = 2 }, Ct);

        Assert.Equal(SyncResultKind.CursorInvalid, invalid.Kind);
        Assert.Equal(SyncResultKind.CompleteSnapshot, resync.Kind);
        Assert.Equal(5, resync.CompleteIdSet!.Count);
        Assert.All(resync.CompleteIdSet!, id => Assert.Contains("\n777777\n", id, StringComparison.Ordinal));
        Assert.Empty(resync.CompleteIdSet!.Intersect(oldKeys));
        Assert.Equal(SyncResultKind.Incremental, next.Kind);
        Assert.Contains(next.Upserts, u => u.Subject == "After");
    }

    [Fact]
    public async Task IncrementalSync_WithoutCondStore_DetectsNewMessagesFlagChangesAndRemovals()
    {
        await using var fixture = await Fixture.CreateAsync();
        var keep = fixture.Server.AddMessage("INBOX", TestHarness.Message("Keep"));
        var gone = fixture.Server.AddMessage("INBOX", TestHarness.Message("Gone"));
        var initial = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        fixture.Server.ExpungeExternally("INBOX", gone);
        fixture.Server.SetFlags("INBOX", keep, "\\Seen");
        var added = fixture.Server.AddMessage("INBOX", TestHarness.Message("New"));
        var next = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = initial.NextCursor }, Ct);

        Assert.Equal(SyncResultKind.CompleteSnapshot, next.Kind);
        var validity = fixture.Server.Mailbox("INBOX").UidValidity;
        Assert.DoesNotContain($"INBOX\n{validity}\n{gone}", next.CompleteIdSet!);
        Assert.Contains($"INBOX\n{validity}\n{added}", next.CompleteIdSet!);
        Assert.Contains(next.Upserts, u => u.Subject == "New");
        Assert.Contains(next.Upserts, u => u.Subject == "Keep" && u.IsRead == true);
    }

    [Fact]
    public async Task IncrementalSync_WithCondStore_FetchesOnlyChangedFlags()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { CondStore = true });
        var a = fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("B"));
        var initial = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        Assert.NotEqual("0", initial.NextCursor!.Split(':')[1]);
        Assert.True(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.IncrementalSync));

        fixture.Server.SetFlags("INBOX", a, "\\Flagged");
        var next = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = initial.NextCursor }, Ct);

        Assert.Equal(SyncResultKind.CompleteSnapshot, next.Kind);
        var changed = Assert.Single(next.Upserts);
        Assert.Equal("A", changed.Subject);
        Assert.True(changed.IsFlagged);
        Assert.Contains(fixture.Server.Transcript, c => c.Command.Contains("CHANGEDSINCE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task IncrementalSync_WithQResync_ReportsVanishedAsRemoved()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { CondStore = true, QResync = true });
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var gone = fixture.Server.AddMessage("INBOX", TestHarness.Message("B"));
        var initial = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        Assert.True(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.ReportsDeletions));

        fixture.Server.ExpungeExternally("INBOX", gone);
        fixture.Server.AddMessage("INBOX", TestHarness.Message("C"));
        var next = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = initial.NextCursor }, Ct);

        Assert.Equal(SyncResultKind.Incremental, next.Kind);
        var validity = fixture.Server.Mailbox("INBOX").UidValidity;
        Assert.Equal([$"INBOX\n{validity}\n{gone}"], next.Removed.Select(k => k.ProviderMessageId));
        Assert.Contains(next.Upserts, u => u.Subject == "C");
    }

    [Fact]
    public async Task UidValidityChange_ReturnsCursorInvalid()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var initial = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        fixture.Server.ResetUidValidity("INBOX", 999_999);
        var next = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = initial.NextCursor }, Ct);

        Assert.Equal(SyncResultKind.CursorInvalid, next.Kind);
        Assert.Empty(next.Upserts);
        Assert.Empty(next.Removed);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("1:2")]
    [InlineData("0:0:0")]
    public async Task UnparsableCursor_ReturnsCursorInvalid_WithoutNetwork(string cursor)
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest { Cursor = cursor }, Ct);

        Assert.Equal(SyncResultKind.CursorInvalid, result.Kind);
        Assert.Equal(0, fixture.Server.ConnectionCount);
    }

    [Fact]
    public async Task SyncHeadersAndDownload_NeverSetSeen_AndUseReadOnlyExamine()
    {
        await using var fixture = await Fixture.CreateAsync();
        var uid = fixture.Server.AddMessage("INBOX", TestHarness.Message("Unread", body: "Body text"));
        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        var key = result.Upserts.Single().Key;

        var headers = await fixture.Provider.GetHeadersAsync(key, Ct);
        using var raw = new MemoryStream();
        await fixture.Provider.DownloadRawMessageAsync(key, raw, 1_000_000, Ct);

        Assert.Contains(headers, h => h.Key == "Subject" && h.Value == "Unread");
        Assert.Contains("Body text", System.Text.Encoding.UTF8.GetString(raw.ToArray()), StringComparison.Ordinal);
        Assert.DoesNotContain("\\Seen", fixture.Server.GetFlags("INBOX", uid));
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.Contains("BODY[", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Download_OverLimit_IsLimitExceeded()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Big", body: new string('x', 5000)));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var error = await Assert.ThrowsAsync<MailProviderException>(() => fixture.Provider.DownloadRawMessageAsync(key, Stream.Null, 100, Ct));

        Assert.Equal(ProviderErrorCategory.LimitExceeded, error.Category);
    }

    [Fact]
    public async Task HostileSubject_IsSanitized()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("=?utf-8?B?" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("Pay‮gpj.exe\u0007")) + "?="));

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        var subject = result.Upserts.Single().Subject;
        Assert.DoesNotContain('‮', subject);
        Assert.DoesNotContain('\u0007', subject);
        Assert.StartsWith("Pay", subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysOfAnotherAccount_AreRejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var foreign = new MessageKey(AccountId.New(), "INBOX\n1000\n1");

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Provider.GetHeadersAsync(foreign, Ct));
        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MarkRead, [foreign]), Ct);
        Assert.Equal(OperationState.Rejected, Assert.Single(result.Outcomes).State);
    }

    // ------------------------------------------------------------------ operations

    [Fact]
    public async Task MarkReadAndFlag_AreConfirmed_AndApplied()
    {
        await using var fixture = await Fixture.CreateAsync();
        var uid = fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var read = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MarkRead, [key]), Ct);
        var flag = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.Flag, [key]), Ct);

        Assert.True(read.AllConfirmed);
        Assert.True(flag.AllConfirmed);
        Assert.Contains("\\Seen", fixture.Server.GetFlags("INBOX", uid));
        Assert.Contains("\\Flagged", fixture.Server.GetFlags("INBOX", uid));

        var unread = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MarkUnread, [key]), Ct);
        Assert.True(unread.AllConfirmed);
        Assert.DoesNotContain("\\Seen", fixture.Server.GetFlags("INBOX", uid));
    }

    [Fact]
    public async Task ReadOnlyAccount_IsRejectedWithoutNetwork()
    {
        await using var fixture = await Fixture.CreateAsync(accessMode: AccessMode.ReadOnly);
        var key = new MessageKey(fixture.Account.Id, "INBOX\n1000\n1");

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MarkRead, [key]), Ct);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(OperationState.Rejected, outcome.State);
        Assert.Equal("ReadOnly", outcome.ErrorCode);
        Assert.Equal(0, fixture.Server.ConnectionCount);
    }

    [Fact]
    public async Task MoveToTrash_WithMove_UsesUidMove_AndKeepsUnrelatedDeletedMessages()
    {
        await using var fixture = await Fixture.CreateAsync();
        var foreignDeleted = fixture.Server.AddMessage("INBOX", TestHarness.Message("Marked by another client"), null, "\\Deleted");
        var target = fixture.Server.AddMessage("INBOX", TestHarness.Message("Delete me"));
        var sync = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        var key = sync.Upserts.Single(u => u.Subject == "Delete me").Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToTrash, [key]), Ct);

        Assert.True(result.AllConfirmed, result.Outcomes[0].Detail);
        Assert.Contains(fixture.Server.Transcript, c => c.Command.StartsWith("UID MOVE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(target, fixture.Server.Uids("INBOX"));
        Assert.Contains(foreignDeleted, fixture.Server.Uids("INBOX"));
        Assert.Single(fixture.Server.Uids("Trash"));
        Assert.Equal(0, fixture.Server.PlainExpungeCount);
    }

    [Fact]
    public async Task MoveToTrash_WithUidPlusOnly_CopiesAndExpungesExactlyTheMessage()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { Move = false });
        var foreignDeleted = fixture.Server.AddMessage("INBOX", TestHarness.Message("Marked by another client"), null, "\\Deleted");
        var target = fixture.Server.AddMessage("INBOX", TestHarness.Message("Delete me"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single(u => u.Subject == "Delete me").Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToTrash, [key]), Ct);

        Assert.True(result.AllConfirmed, result.Outcomes[0].Detail);
        Assert.Contains(fixture.Server.Transcript, c => c.Command.StartsWith("UID COPY", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fixture.Server.Transcript, c => c.Command.StartsWith("UID EXPUNGE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(target, fixture.Server.Uids("INBOX"));
        Assert.Contains(foreignDeleted, fixture.Server.Uids("INBOX"));
        Assert.Equal(0, fixture.Server.PlainExpungeCount);
    }

    [Fact]
    public async Task WithoutMoveAndUidPlus_MoveCapabilitiesAreAbsent_AndNothingIsExpunged()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { Move = false, UidPlus = false });
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Marked by another client"), null, "\\Deleted");
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Delete me"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single(u => u.Subject == "Delete me").Key;

        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.MoveToTrash));
        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.PermanentDelete));
        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToTrash, [key]), Ct);

        Assert.Equal(OperationState.Rejected, Assert.Single(result.Outcomes).State);
        Assert.Equal(2, fixture.Server.Uids("INBOX").Count);
        Assert.Equal(0, fixture.Server.PlainExpungeCount);
        Assert.DoesNotContain(fixture.Server.Transcript, c => c.Command.Contains("EXPUNGE", StringComparison.OrdinalIgnoreCase) || c.Command.StartsWith("CLOSE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MoveRejectedAsBad_FailsWithoutPlainExpunge_AndDropsTheCapabilityForTheSession()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { RejectMoveWithBad = true, UidPlus = false });
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToTrash, [key]), Ct);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
        Assert.Equal(0, fixture.Server.PlainExpungeCount);
        Assert.Single(fixture.Server.Uids("INBOX"));
        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.MoveToTrash));
    }

    [Fact]
    public async Task ConnectionLostAfterMoveWasSent_IsAmbiguous()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { DropAfterApplyingCommand = "UID MOVE" });
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToTrash, [key]), Ct);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(result.Outcomes).State);
    }

    [Fact]
    public async Task RestoreFromTrash_MovesBackToInbox_AndArchiveAndSpamUseTheirFolders()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("Trash", TestHarness.Message("Trashed"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Archive me"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Spam"));
        var trash = await fixture.Provider.SynchronizeAsync(new SyncRequest { FolderId = "Trash" }, Ct);
        var inbox = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        var restore = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.RestoreFromTrash, [trash.Upserts.Single().Key]), Ct);
        var archive = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.Archive, [inbox.Upserts.Single(u => u.Subject == "Archive me").Key]), Ct);
        var spam = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.ReportSpam, [inbox.Upserts.Single(u => u.Subject == "Spam").Key]), Ct);

        Assert.True(restore.AllConfirmed);
        Assert.True(archive.AllConfirmed);
        Assert.True(spam.AllConfirmed);
        Assert.Empty(fixture.Server.Uids("Trash"));
        Assert.Single(fixture.Server.Uids("Archive"));
        Assert.Single(fixture.Server.Uids("Junk"));
        Assert.Single(fixture.Server.Uids("INBOX"));
    }

    [Fact]
    public async Task RestoreFromTrash_OfInboxMessage_Fails()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.RestoreFromTrash, [key]), Ct);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
        Assert.Single(fixture.Server.Uids("INBOX"));
    }

    [Fact]
    public async Task CrossFolderKeys_AreHandledPerFolder_AndStaleUidValidityFailsOnlyItsKeys()
    {
        await using var fixture = await Fixture.CreateAsync();
        var inboxUid = fixture.Server.AddMessage("INBOX", TestHarness.Message("Inbox"));
        var sentUid = fixture.Server.AddMessage("Sent", TestHarness.Message("Sent"));
        var inboxKey = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;
        var sentKey = (await fixture.Provider.SynchronizeAsync(new SyncRequest { FolderId = "Sent" }, Ct)).Upserts.Single().Key;
        var staleKey = new MessageKey(fixture.Account.Id, $"INBOX\n1\n{inboxUid}");

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.Flag, [inboxKey, sentKey, staleKey]), Ct);

        Assert.Equal(OperationState.Confirmed, result.Outcomes[0].State);
        Assert.Equal(OperationState.Confirmed, result.Outcomes[1].State);
        Assert.Equal(OperationState.Failed, result.Outcomes[2].State);
        Assert.Equal("FolderChanged", result.Outcomes[2].ErrorCode);
        Assert.Contains("\\Flagged", fixture.Server.GetFlags("INBOX", inboxUid));
        Assert.Contains("\\Flagged", fixture.Server.GetFlags("Sent", sentUid));
    }

    [Fact]
    public async Task MissingMessage_FailsWithNotFound_OthersSucceed()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;
        var validity = fixture.Server.Mailbox("INBOX").UidValidity;
        var missing = new MessageKey(fixture.Account.Id, $"INBOX\n{validity}\n4242");

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MarkRead, [key, missing]), Ct);

        Assert.Equal(OperationState.Confirmed, result.Outcomes[0].State);
        Assert.Equal(OperationState.Failed, result.Outcomes[1].State);
        Assert.Equal(nameof(ProviderErrorCategory.NotFound), result.Outcomes[1].ErrorCode);
    }

    [Fact]
    public async Task PermanentDelete_WithUidPlus_ExpungesOnlyTheSelectedMessage()
    {
        await using var fixture = await Fixture.CreateAsync();
        var foreignDeleted = fixture.Server.AddMessage("INBOX", TestHarness.Message("Marked by another client"), null, "\\Deleted");
        var target = fixture.Server.AddMessage("INBOX", TestHarness.Message("Delete forever"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single(u => u.Subject == "Delete forever").Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.DeletePermanently, [key]), Ct);

        Assert.True(result.AllConfirmed);
        Assert.DoesNotContain(target, fixture.Server.Uids("INBOX"));
        Assert.Contains(foreignDeleted, fixture.Server.Uids("INBOX"));
        Assert.Empty(fixture.Server.Uids("Trash"));
        Assert.Equal(0, fixture.Server.PlainExpungeCount);
    }

    [Fact]
    public async Task MoveToFolder_ToUnknownFolder_Fails()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        var key = (await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct)).Upserts.Single().Key;

        var result = await fixture.Provider.ExecuteAsync(TestHarness.Operation(fixture.Provider, MessageOperationKind.MoveToFolder, [key], "Does/Not/Exist"), Ct);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
        Assert.Single(fixture.Server.Uids("INBOX"));
    }

    [Fact]
    public async Task DroppedConnection_IsReestablishedTransparentlyForReads()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions());
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        fixture.Server.Options.DropOnlyOnce = true;
        fixture.Server.Options.DropBeforeCommand = "EXAMINE";

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.True(fixture.Server.ConnectionCount >= 2);
    }

    // ------------------------------------------------------------------ push (IDLE)

    [Fact]
    public async Task WaitForChanges_ReturnsTrueWhenAMessageArrives()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = Assert.IsAssignableFrom<IPushNotifyingMailProvider>(fixture.Provider);

        var wait = push.WaitForChangesAsync(null, TimeSpan.FromSeconds(30), Ct);
        await WaitUntilAsync(() => fixture.Server.Received("IDLE"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Pushed"));

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_ReturnsFalseAfterMaxWait()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;

        Assert.False(await push.WaitForChangesAsync(null, TimeSpan.FromMilliseconds(500), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_WithoutIdle_ReturnsFalseImmediately()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { Idle = false });
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;

        Assert.False(fixture.Provider.Capabilities.HasFlag(ProviderCapabilities.PushNotifications));
        Assert.False(await push.WaitForChangesAsync(null, TimeSpan.FromMinutes(5), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task WaitForChanges_Cancellation_EndsTheWait_AndOperationsStillWork()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;
        using var cancel = new CancellationTokenSource();

        var wait = push.WaitForChangesAsync(null, TimeSpan.FromMinutes(5), cancel.Token);
        await WaitUntilAsync(() => fixture.Server.Received("IDLE"));

        // The command connection is independent of the IDLE connection.
        var sync = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);
        Assert.Single(sync.Upserts);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_ReturnsTrueWhenAnotherClientExpungesAMessage()
    {
        await using var fixture = await Fixture.CreateAsync();
        var uid = fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("B"));
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;

        var wait = push.WaitForChangesAsync(null, TimeSpan.FromSeconds(30), Ct);
        await WaitUntilAsync(() => fixture.Server.Received("IDLE"));
        fixture.Server.ExpungeExternally("INBOX", uid);

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_ReturnsTrueWhenAnotherClientChangesFlags()
    {
        await using var fixture = await Fixture.CreateAsync();
        var uid = fixture.Server.AddMessage("INBOX", TestHarness.Message("A"));
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;

        var wait = push.WaitForChangesAsync(null, TimeSpan.FromSeconds(30), Ct);
        await WaitUntilAsync(() => fixture.Server.Received("IDLE"));
        fixture.Server.SetFlags("INBOX", uid, "\\Seen");

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_ReissuesIdleEveryRefreshInterval_WithinOneWait()
    {
        await using var fixture = await Fixture.CreateAsync(configure: o => o.IdleRefreshInterval = TimeSpan.FromMilliseconds(300));
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;

        Assert.False(await push.WaitForChangesAsync(null, TimeSpan.FromMilliseconds(1200), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.True(fixture.Server.Transcript.Count(c => c.Command.Equals("IDLE", StringComparison.OrdinalIgnoreCase)) >= 3);
    }

    [Fact]
    public async Task WaitForChanges_DeadConnection_IsDetectedByTheWatchdogWithinARefreshInterval()
    {
        await using var fixture = await Fixture.CreateAsync(
            new FakeImapOptions { IgnoreIdleDone = true },
            configure: o =>
            {
                o.IdleRefreshInterval = TimeSpan.FromMilliseconds(300);
                o.IdleWatchdogGrace = TimeSpan.FromMilliseconds(700);
            });
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;
        var started = System.Diagnostics.Stopwatch.StartNew();

        // maxWait is long; without a per-round watchdog the dead connection would only be noticed after it.
        var error = await Assert.ThrowsAsync<MailProviderException>(() => push.WaitForChangesAsync(null, TimeSpan.FromMinutes(10), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Equal(ProviderErrorCategory.Network, error.Category);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), started.Elapsed.ToString());

        // The next wait opens a fresh connection.
        fixture.Server.Options.IgnoreIdleDone = false;
        Assert.False(await push.WaitForChangesAsync(null, TimeSpan.FromMilliseconds(200), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task WaitForChanges_CancelledWhileServerIgnoresDone_EndsAfterTheGrace()
    {
        await using var fixture = await Fixture.CreateAsync(new FakeImapOptions { IgnoreIdleDone = true });
        await fixture.Provider.TestConnectionAsync(Ct);
        var push = (IPushNotifyingMailProvider)fixture.Provider;
        using var cancel = new CancellationTokenSource();

        var wait = push.WaitForChangesAsync(null, TimeSpan.FromMinutes(5), cancel.Token);
        await WaitUntilAsync(() => fixture.Server.Received("IDLE"));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }

    [Fact]
    public async Task Sync_MessageWithHeaderOverTheParserLimit_DoesNotBreakTheListing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var to = new System.Text.StringBuilder("a0@example.com");
        for (var i = 1; to.Length < 70 * 1024; i++)
        {
            to.Append(",\r\n a").Append(i).Append("@example.com");
        }

        fixture.Server.AddMessage("INBOX", TestHarness.Message("Good"));
        fixture.Server.AddMessage("INBOX", TestHarness.Message("Huge", to: to.ToString()));

        var result = await fixture.Provider.SynchronizeAsync(new SyncRequest(), Ct);

        Assert.Equal(SyncResultKind.CompleteSnapshot, result.Kind);
        Assert.Equal(2, result.CompleteIdSet!.Count);
        Assert.Contains(result.Upserts, u => u.Subject == "Good");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not reached.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(FakeImapServer server, AccountSettings account, IMailProvider provider)
        {
            Server = server;
            Account = account;
            Provider = provider;
        }

        public FakeImapServer Server { get; }

        public AccountSettings Account { get; }

        public IMailProvider Provider { get; }

        public static async Task<Fixture> CreateAsync(FakeImapOptions? options = null, AccessMode accessMode = AccessMode.Manage, Action<Providers.MailKit.MailKitProviderOptions>? configure = null)
        {
            var harness = await TestHarness.CreateAsync();
            var server = new FakeImapServer(FakeTlsMode.Implicit, options);
            var account = harness.Account(MailProtocol.Imap, server.Port, accessMode: accessMode);
            return new Fixture(server, account, harness.Factory(configure: configure).Create(account));
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Server.DisposeAsync();
        }
    }
}
