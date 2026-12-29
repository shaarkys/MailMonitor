// The .NET side of rust/crates/infrastructure/examples/compare.rs. Usage: Compare <folder filled by the Rust program>
using System.Diagnostics;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Storage;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging.Abstractions;

const int Messages = 20_000;
const int Page = 500;
var folder = args[0];
static double Median(List<double> values)
{
    values.Sort();
    return values[values.Count / 2];
}

var reader = new SafeMessageReader(new LinkInspector(), TimeProvider.System);
foreach (var (name, count) in new[] { ("plain", 200), ("html", 20), ("attachment", 20) })
{
    var raw = await File.ReadAllBytesAsync(Path.Combine(folder, name + ".eml"));
    var rounds = new List<double>();
    // The first rounds are for the just-in-time compiler and do not count.
    for (var round = 0; round < 17; round++)
    {
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            await reader.ReadAsync(new MemoryStream(raw), new SafeReadOptions(), CancellationToken.None);
        }
        if (round >= 10) { rounds.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds / count); }
    }
    Console.WriteLine($"read {name} ({raw.Length / 1024} KB): {Median(rounds):F3} ms");
}

var account = AccountId.New();
var (writes, queries, searches) = (new List<double>(), new List<double>(), new List<double>());
for (var round = 0; round < 4; round++)
{
    using var cache = CreateCache(Path.Combine(folder, $"net-{round}.db"));
    await cache.InitializeAsync(CancellationToken.None);
    var start = Stopwatch.GetTimestamp();
    for (var page = 0; page < Messages / Page; page++)
    {
        var upserts = Enumerable.Range(page * Page, Page).Select(n => new MessageSummary
        {
            Key = new MessageKey(account, $"INBOX|1|{n}"),
            Subject = $"Weekly report number {n}",
            From = new MailAddress($"Sender {n % 50}", $"s{n % 50}@example.org"),
            ReceivedUtc = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000 + (n * 60L)),
            SizeBytes = 2000,
            IsRead = n % 3 != 0,
            FolderIds = ["INBOX"],
            InternetMessageId = $"<{n}@example.org>",
        }).ToList();
        await cache.ApplySyncResultAsync(account, "INBOX", new SyncResult { Kind = SyncResultKind.Incremental, Upserts = upserts, HasMore = true }, CancellationToken.None);
    }
    if (round > 0) { writes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    for (var i = 0; i < 7; i++)
    {
        start = Stopwatch.GetTimestamp();
        var found = await cache.QueryAsync(new MessageQuery { Limit = 5000 }, CancellationToken.None);
        if (found.Count != 5000) { throw new InvalidOperationException("list"); }
        if (round > 0) { queries.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
        start = Stopwatch.GetTimestamp();
        found = await cache.QueryAsync(new MessageQuery { SearchText = "number 1999", Limit = 5000 }, CancellationToken.None);
        if (found.Count != 11) { throw new InvalidOperationException("search"); }
        if (round > 0) { searches.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    }
}
Console.WriteLine($"store {Messages} messages in pages of {Page}: {Median(writes):F0} ms");
Console.WriteLine($"list 5000 of {Messages}: {Median(queries):F1} ms");
Console.WriteLine($"search in {Messages}: {Median(searches):F1} ms");

static SqliteMailboxCache CreateCache(string path) => new(path, TimeProvider.System, NullLogger<SqliteMailboxCache>.Instance);
