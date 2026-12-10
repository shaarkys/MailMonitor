using Xunit;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Providers.Mock;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Core.Tests.Mock;

public sealed class MockMailProviderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccountId FixedId = new(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"));

    private readonly FakeTimeProvider _time = new(Start);

    [Fact]
    public async Task SameAccount_ProducesIdenticalMailbox()
    {
        await using var a = Create();
        await using var b = Create();

        var first = await AllMessagesAsync(a);
        var second = await AllMessagesAsync(b);

        Assert.Equal(
            first.Select(m => (m.Key, m.Subject, m.From!.Address, m.ReceivedUtc, m.IsRead, m.IsFlagged, m.SizeBytes, m.FolderIds[0])),
            second.Select(m => (m.Key, m.Subject, m.From!.Address, m.ReceivedUtc, m.IsRead, m.IsFlagged, m.SizeBytes, m.FolderIds[0])));
    }

    [Fact]
    public async Task DifferentAccounts_ProduceDifferentMailboxes()
    {
        await using var a = Create();
        await using var b = Create(Account() with { Id = AccountId.New() });

        var first = await AllMessagesAsync(a);
        var second = await AllMessagesAsync(b);

        Assert.NotEqual(first.Select(m => m.Subject), second.Select(m => m.Subject));
    }

    [Fact]
    public async Task InitialMailbox_HasRealisticSyntheticContent()
    {
        await using var provider = Create();

        var messages = await AllMessagesAsync(provider);

        Assert.Equal(MockMailboxCounts.Default, messages.Count);
        Assert.All(messages, m =>
        {
            Assert.Equal(FixedId, m.Key.AccountId);
            Assert.True(IsReservedDomain(m.From!.Domain), m.From.Address);
            Assert.InRange(m.ReceivedUtc, Start.AddDays(-31), Start);
            Assert.NotNull(m.SizeBytes);
            Assert.False(m.SizeIsApproximate);
        });
        Assert.Contains(messages, m => m.IsRead == false);
        Assert.Contains(messages, m => m.IsRead == true);
        Assert.Contains(messages, m => m.IsFlagged == true);
        Assert.Contains(messages, m => m.HasAttachments == true);
        Assert.Contains(messages, m => m.Subject.Any(c => "ěščřžýáíéůúňťď".Contains(c, StringComparison.Ordinal)));
        Assert.Contains(messages, m => m.Subject.All(char.IsAscii));
        Assert.True(messages.Select(m => m.SizeBytes).Distinct().Count() > 10);
        Assert.True(messages.Count(m => m.FolderIds[0] == "inbox") > messages.Count / 2);
    }

    [Fact]
    public async Task Folders_HaveRolesAndCounts()
    {
        await using var provider = Create();

        var folders = await provider.GetFoldersAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [("inbox", FolderRole.Inbox), ("archive", FolderRole.Archive), ("trash", FolderRole.Trash), ("junk", FolderRole.Junk)],
            folders.Select(f => (f.Id, f.Role)));
        Assert.All(folders, f => Assert.Equal(FolderKind.Folder, f.Kind));
        Assert.Equal(MockMailboxCounts.Default, folders.Sum(f => f.TotalCount));
    }

    [Fact]
    public void Capabilities_MatchTheSpecification()
    {
        var provider = Create();

        Assert.False(provider.Capabilities.HasFlag(ProviderCapabilities.PermanentDelete));
        Assert.False(provider.Capabilities.HasFlag(ProviderCapabilities.Labels));
        Assert.True(provider.Capabilities.HasFlag(ProviderCapabilities.IncrementalSync | ProviderCapabilities.RawMime | ProviderCapabilities.ReportsDeletions));
        Assert.Equal(provider.Capabilities, new MockMailProviderFactory(_time).GetExpectedCapabilities(Account()));
    }

    [Fact]
    public async Task NullCursor_ReturnsCompleteSnapshot_OrPartialWhenTruncated()
    {
        await using var provider = Create();

        var complete = await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);
        var partial = await provider.SynchronizeAsync(new SyncRequest { InitialMessageLimit = 5 }, TestContext.Current.CancellationToken);

        Assert.Equal(SyncResultKind.CompleteSnapshot, complete.Kind);
        Assert.Equal(complete.Upserts.Count, complete.CompleteIdSet!.Count);
        Assert.All(complete.Upserts, m => Assert.Equal("inbox", Assert.Single(m.FolderIds)));
        Assert.Equal(SyncResultKind.Partial, partial.Kind);
        Assert.Null(partial.CompleteIdSet);
        Assert.Equal(5, partial.Upserts.Count);
        Assert.Equal(complete.Upserts.Take(5).Select(m => m.Key), partial.Upserts.Select(m => m.Key));
        Assert.StartsWith("mock:v", complete.NextCursor, StringComparison.Ordinal);
        Assert.False(complete.HasMore);
    }

    [Fact]
    public async Task NewMail_ArrivesEverySevenMinutes_AsIncrementalChanges()
    {
        await using var provider = Create();
        var snapshot = await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);

        var nothing = await provider.SynchronizeAsync(new SyncRequest { Cursor = snapshot.NextCursor }, TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(6));
        var stillNothing = await provider.SynchronizeAsync(new SyncRequest { Cursor = snapshot.NextCursor }, TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(8));
        var two = await provider.SynchronizeAsync(new SyncRequest { Cursor = snapshot.NextCursor }, TestContext.Current.CancellationToken);

        Assert.Equal(SyncResultKind.Incremental, nothing.Kind);
        Assert.Empty(nothing.Upserts);
        Assert.Equal(snapshot.NextCursor, nothing.NextCursor);
        Assert.Empty(stillNothing.Upserts);
        Assert.Equal(2, two.Upserts.Count);
        Assert.All(two.Upserts, m =>
        {
            Assert.False(m.IsRead);
            Assert.Equal("inbox", m.FolderIds[0]);
            Assert.True(m.ReceivedUtc > Start);
        });

        var after = await provider.SynchronizeAsync(new SyncRequest { Cursor = two.NextCursor }, TestContext.Current.CancellationToken);
        Assert.Empty(after.Upserts);
    }

    [Fact]
    public async Task Arrivals_OfLaterInstances_HaveDistinctIdentities()
    {
        await using var first = Create();
        _time.Advance(TimeSpan.FromMinutes(7));
        var firstArrival = (await first.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts[0].Key;

        await using var second = Create();
        _time.Advance(TimeSpan.FromMinutes(7));
        var secondArrival = (await second.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts[0].Key;

        Assert.StartsWith("a", firstArrival.ProviderMessageId, StringComparison.Ordinal);
        Assert.NotEqual(firstArrival, secondArrival);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("mock:v")]
    [InlineData("mock:v-1")]
    [InlineData("mock:v1")]
    [InlineData("mock:v99999999999999999")]
    [InlineData("mock:vabc")]
    public async Task InvalidCursor_IsReportedAsCursorInvalid(string cursor)
    {
        await using var provider = Create();

        var result = await provider.SynchronizeAsync(new SyncRequest { Cursor = cursor }, TestContext.Current.CancellationToken);

        Assert.Equal(SyncResultKind.CursorInvalid, result.Kind);
        Assert.Empty(result.Upserts);
    }

    [Fact]
    public async Task CursorOfAnEarlierInstance_IsInvalid()
    {
        string? oldCursor;
        await using (var old = Create())
        {
            oldCursor = (await old.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).NextCursor;
        }

        _time.Advance(TimeSpan.FromSeconds(5));
        await using var restarted = Create();

        var result = await restarted.SynchronizeAsync(new SyncRequest { Cursor = oldCursor }, TestContext.Current.CancellationToken);

        Assert.Equal(SyncResultKind.CursorInvalid, result.Kind);
    }

    [Fact]
    public async Task Operations_MutateTheMailbox_AndAppearInIncrementalSync()
    {
        await using var provider = Create(Account() with { AccessMode = AccessMode.Manage });
        var inbox = await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);
        var trash = await provider.SynchronizeAsync(new SyncRequest { FolderId = "trash" }, TestContext.Current.CancellationToken);
        var target = inbox.Upserts.First(m => m.IsRead == false);
        var other = inbox.Upserts.First(m => m.Key != target.Key);

        var markRead = await provider.ExecuteAsync(Operation(MessageOperationKind.MarkRead, target.Key), TestContext.Current.CancellationToken);
        var moved = await provider.ExecuteAsync(Operation(MessageOperationKind.MoveToTrash, other.Key), TestContext.Current.CancellationToken);

        Assert.True(markRead.AllConfirmed);
        Assert.True(moved.AllConfirmed);

        var inboxChanges = await provider.SynchronizeAsync(new SyncRequest { Cursor = inbox.NextCursor }, TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(inboxChanges.Upserts).IsRead);
        Assert.Equal([other.Key], inboxChanges.Removed);

        var trashChanges = await provider.SynchronizeAsync(new SyncRequest { FolderId = "trash", Cursor = trash.NextCursor }, TestContext.Current.CancellationToken);
        Assert.Equal(other.Key, Assert.Single(trashChanges.Upserts).Key);
        Assert.Empty(trashChanges.Removed);

        var restored = await provider.ExecuteAsync(Operation(MessageOperationKind.RestoreFromTrash, other.Key), TestContext.Current.CancellationToken);
        Assert.True(restored.AllConfirmed);
        var back = await provider.SynchronizeAsync(new SyncRequest { Cursor = inboxChanges.NextCursor }, TestContext.Current.CancellationToken);
        Assert.Equal(other.Key, Assert.Single(back.Upserts).Key);
    }

    [Theory]
    [InlineData(MessageOperationKind.Archive, "archive")]
    [InlineData(MessageOperationKind.ReportSpam, "junk")]
    [InlineData(MessageOperationKind.MoveToTrash, "trash")]
    public async Task MoveOperations_ChangeTheFolder(MessageOperationKind kind, string expectedFolder)
    {
        await using var provider = Create();
        var message = (await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts[0];

        await provider.ExecuteAsync(Operation(kind, message.Key), TestContext.Current.CancellationToken);

        var folder = await provider.SynchronizeAsync(new SyncRequest { FolderId = expectedFolder }, TestContext.Current.CancellationToken);
        Assert.Contains(folder.Upserts, m => m.Key == message.Key);
    }

    [Fact]
    public async Task MoveToFolder_ValidatesTheTarget()
    {
        await using var provider = Create();
        var message = (await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts[0];

        var invalid = await provider.ExecuteAsync(Operation(MessageOperationKind.MoveToFolder, message.Key) with { TargetFolderId = "nope" }, TestContext.Current.CancellationToken);
        var valid = await provider.ExecuteAsync(Operation(MessageOperationKind.MoveToFolder, message.Key) with { TargetFolderId = "archive" }, TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Failed, Assert.Single(invalid.Outcomes).State);
        Assert.True(valid.AllConfirmed);
    }

    [Fact]
    public async Task UnsupportedOrUnknownTargets_FailPerMessage()
    {
        await using var provider = Create();
        var message = (await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts[0];
        var unknown = new MessageKey(FixedId, "does-not-exist");
        var foreign = new MessageKey(AccountId.New(), message.Key.ProviderMessageId);

        var delete = await provider.ExecuteAsync(Operation(MessageOperationKind.DeletePermanently, message.Key), TestContext.Current.CancellationToken);
        var missing = await provider.ExecuteAsync(Operation(MessageOperationKind.Flag, unknown, foreign), TestContext.Current.CancellationToken);
        var notInTrash = await provider.ExecuteAsync(Operation(MessageOperationKind.RestoreFromTrash, message.Key), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Failed, Assert.Single(delete.Outcomes).State);
        Assert.All(missing.Outcomes, o => Assert.Equal(OperationState.Failed, o.State));
        Assert.Equal(OperationState.Failed, Assert.Single(notInTrash.Outcomes).State);
        Assert.Contains((await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken)).Upserts, m => m.Key == message.Key);
    }

    [Fact]
    public async Task UnknownFolder_IsNotFound()
    {
        await using var provider = Create();

        var ex = await Assert.ThrowsAsync<MailProviderException>(() =>
            provider.SynchronizeAsync(new SyncRequest { FolderId = "missing" }, TestContext.Current.CancellationToken));

        Assert.Equal(ProviderErrorCategory.NotFound, ex.Category);
    }

    [Fact]
    public async Task RawMessage_IsValidMultipartAlternativeMime()
    {
        await using var provider = Create();
        var message = (await AllMessagesAsync(provider)).First(m => !m.Subject.All(char.IsAscii));

        var raw = await DownloadAsync(provider, message.Key);
        var text = Encoding.ASCII.GetString(raw);

        Assert.Equal(message.SizeBytes, raw.Length);
        Assert.All(raw, b => Assert.True(b < 0x80));
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("MIME-Version: 1.0\r\n", text, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative; boundary=", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain; charset=utf-8", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/html; charset=utf-8", text, StringComparison.Ordinal);
        Assert.Contains("Subject: =?utf-8?B?", text, StringComparison.Ordinal);
        Assert.Contains("\r\n\r\n", text, StringComparison.Ordinal);
        Assert.Equal(message.Subject, DecodeSubject(text));
        Assert.Contains($"Message-ID: {message.InternetMessageId}", text, StringComparison.Ordinal);
        Assert.All(text.Split("\r\n"), line => Assert.True(line.Length <= 998));
    }

    [Fact]
    public async Task HostileMessage_ContainsTrackingPixelDeceptiveLinkAndTraversalFileName()
    {
        await using var provider = Create();
        var hostile = (await AllMessagesAsync(provider)).First(m => m.From!.Address.StartsWith("security-alert@", StringComparison.Ordinal));

        var text = Encoding.ASCII.GetString(await DownloadAsync(provider, hostile.Key));
        var html = DecodePart(text, "Content-Type: text/html; charset=utf-8");

        Assert.True(hostile.HasAttachments);
        Assert.Contains("multipart/mixed", text, StringComparison.Ordinal);
        Assert.Contains("filename=\"..\\\\..\\\\evil.exe\"", text, StringComparison.Ordinal);
        Assert.Contains("<img src=\"https://tracker.example.invalid/pixel.gif", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://login.example-bank.invalid/verify\">https://www.example.com/account</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headers_AreReturnedWithoutBody()
    {
        await using var provider = Create();
        var message = (await AllMessagesAsync(provider))[0];

        var headers = await provider.GetHeadersAsync(message.Key, TestContext.Current.CancellationToken);

        Assert.Contains(headers, h => h.Key == "Message-ID" && h.Value == message.InternetMessageId);
        Assert.Contains(headers, h => h.Key == "From");
        Assert.DoesNotContain(headers, h => h.Key == "Content-Transfer-Encoding");
    }

    [Fact]
    public async Task Download_RespectsMaxBytes()
    {
        await using var provider = Create();
        var message = (await AllMessagesAsync(provider))[0];
        using var stream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<MailProviderException>(() =>
            provider.DownloadRawMessageAsync(message.Key, stream, message.SizeBytes!.Value - 1, TestContext.Current.CancellationToken));

        Assert.Equal(ProviderErrorCategory.LimitExceeded, ex.Category);
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task Download_UnknownMessage_IsNotFound()
    {
        await using var provider = Create();
        using var stream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<MailProviderException>(() =>
            provider.DownloadRawMessageAsync(new MessageKey(FixedId, "zzz"), stream, 1_000_000, TestContext.Current.CancellationToken));

        Assert.Equal(ProviderErrorCategory.NotFound, ex.Category);
    }

    [Fact]
    public async Task FlakyPreset_FailsEveryThirdSync()
    {
        await using var provider = Create(Account() with { PresetId = MockPresets.Flaky });
        var outcomes = new List<bool>();
        for (var i = 0; i < 6; i++)
        {
            try
            {
                await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);
                outcomes.Add(true);
            }
            catch (MailProviderException ex) when (ex.Category == ProviderErrorCategory.Network)
            {
                outcomes.Add(false);
            }
        }

        Assert.Equal([true, true, false, true, true, false], outcomes);
    }

    [Fact]
    public async Task AuthErrorPreset_FailsAuthentication()
    {
        await using var provider = Create(Account() with { PresetId = MockPresets.AuthenticationError });

        var ex = await Assert.ThrowsAsync<MailProviderException>(() => provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken));
        var test = await provider.TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ProviderErrorCategory.AuthenticationFailed, ex.Category);
        Assert.False(test.Success);
        Assert.Equal(ProviderErrorCategory.AuthenticationFailed, test.ErrorCategory);
    }

    [Fact]
    public async Task LargePreset_HoldsFiveThousandMessages()
    {
        await using var provider = Create(Account() with { PresetId = MockPresets.Large });

        var folders = await provider.GetFoldersAsync(TestContext.Current.CancellationToken);
        var inbox = await provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(5000, folders.Sum(f => f.TotalCount));
        Assert.Equal(SyncResultKind.Partial, inbox.Kind);
        Assert.Equal(500, inbox.Upserts.Count);
    }

    [Fact]
    public async Task ManyChanges_ArePagedWithHasMore()
    {
        await using var provider = Create(Account() with { PresetId = MockPresets.Large });
        var snapshot = await provider.SynchronizeAsync(new SyncRequest { InitialMessageLimit = 5000 }, TestContext.Current.CancellationToken);
        var keys = snapshot.Upserts.Take(450).Select(m => m.Key).ToArray();
        await provider.ExecuteAsync(Operation(MessageOperationKind.Flag, keys), TestContext.Current.CancellationToken);

        var cursor = snapshot.NextCursor;
        var pages = 0;
        var changed = 0;
        bool hasMore;
        do
        {
            var page = await provider.SynchronizeAsync(new SyncRequest { Cursor = cursor }, TestContext.Current.CancellationToken);
            changed += page.Upserts.Count;
            hasMore = page.HasMore;
            Assert.NotEqual(cursor, page.NextCursor);
            cursor = page.NextCursor;
            pages++;
        }
        while (hasMore);

        Assert.Equal(3, pages);
        Assert.Equal(450, changed);
    }

    [Fact]
    public async Task DisposedProvider_RejectsCalls()
    {
        var provider = Create();
        await provider.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Factory_SupportsOnlyMock_AndRejectsOtherProtocols()
    {
        var factory = new MockMailProviderFactory(_time);

        Assert.True(factory.Supports(MailProtocol.Mock));
        Assert.False(factory.Supports(MailProtocol.Imap));
        var ex = Assert.Throws<MailProviderException>(() => factory.Create(Account() with { Protocol = MailProtocol.Imap }));
        Assert.Equal(ProviderErrorCategory.Configuration, ex.Category);
    }

    [Fact]
    public async Task SimulatedLatency_UsesTheTimeProvider()
    {
        await using var provider = new MockMailProvider(Account(), _time, new MockProviderOptions { SimulatedLatency = TimeSpan.FromSeconds(2) });

        var pending = provider.SynchronizeAsync(new SyncRequest(), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(SyncResultKind.CompleteSnapshot, (await pending).Kind);
    }

    [Fact]
    public void Seed_IsStableForAnAccount() =>
        Assert.Equal(MockMailProvider.ComputeSeed(FixedId), MockMailProvider.ComputeSeed(new AccountId(FixedId.Value)));

    private static AccountSettings Account() => new()
    {
        Id = FixedId,
        DisplayName = "Mock účet",
        Protocol = MailProtocol.Mock,
        EmailAddress = "me@example.test",
    };

    private static bool IsReservedDomain(string domain) =>
        domain is "example.com" or "example.org" or "example.net"
        || domain.EndsWith(".example.com", StringComparison.Ordinal)
        || domain.EndsWith(".example.org", StringComparison.Ordinal)
        || domain.EndsWith(".test", StringComparison.Ordinal)
        || domain.EndsWith(".invalid", StringComparison.Ordinal);

    private static MessageOperationRequest Operation(MessageOperationKind kind, params MessageKey[] keys) => new()
    {
        OperationId = Guid.NewGuid(),
        AccountId = FixedId,
        Kind = kind,
        Messages = keys,
    };

    private static async Task<List<MessageSummary>> AllMessagesAsync(MockMailProvider provider)
    {
        var all = new List<MessageSummary>();
        foreach (var folder in new[] { "inbox", "archive", "trash", "junk" })
        {
            var result = await provider.SynchronizeAsync(new SyncRequest { FolderId = folder, InitialMessageLimit = 10_000 }, TestContext.Current.CancellationToken);
            all.AddRange(result.Upserts);
        }

        return all;
    }

    private static async Task<byte[]> DownloadAsync(MockMailProvider provider, MessageKey key)
    {
        using var stream = new MemoryStream();
        await provider.DownloadRawMessageAsync(key, stream, 10_000_000, TestContext.Current.CancellationToken);
        return stream.ToArray();
    }

    private static string DecodeSubject(string raw)
    {
        var start = raw.IndexOf("Subject: ", StringComparison.Ordinal) + "Subject: ".Length;
        var end = raw.IndexOf("\r\nDate:", start, StringComparison.Ordinal);
        var words = raw[start..end].Split("\r\n ");
        return string.Concat(words.Select(w => Encoding.UTF8.GetString(Convert.FromBase64String(w["=?utf-8?B?".Length..^2]))));
    }

    private static string DecodePart(string raw, string contentTypeLine)
    {
        var header = raw.IndexOf(contentTypeLine, StringComparison.Ordinal);
        var bodyStart = raw.IndexOf("\r\n\r\n", header, StringComparison.Ordinal) + 4;
        var bodyEnd = raw.IndexOf("\r\n--", bodyStart, StringComparison.Ordinal);
        return Encoding.UTF8.GetString(Convert.FromBase64String(raw[bodyStart..bodyEnd].Replace("\r\n", string.Empty, StringComparison.Ordinal)));
    }

    private MockMailProvider Create(AccountSettings? account = null) => new(account ?? Account(), _time);

    private static class MockMailboxCounts
    {
        public const int Default = 60;
    }
}
