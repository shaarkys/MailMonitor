using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Import;

/// <summary>
/// One imported item. <see cref="Hash"/> is a SHA-256 of the item's identity (accounts) or normalized source content
/// (rules); the ledger never stores host names, user names, addresses or rule text.
/// </summary>
internal sealed record ImportLedgerEntry(string Source, string Kind, string Hash, string TargetId, DateTimeOffset ImportedUtc);

internal sealed record ImportLedgerDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public List<ImportLedgerEntry> Entries { get; init; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ImportLedgerDocument))]
internal sealed partial class ImportLedgerJsonContext : JsonSerializerContext;

/// <summary>Provenance store that makes re-imports idempotent (docs/migration/popman.md §9).</summary>
internal interface IImportLedger
{
    Task<IReadOnlyList<ImportLedgerEntry>> LoadAsync(CancellationToken cancellationToken);

    Task AppendAsync(IReadOnlyList<ImportLedgerEntry> entries, CancellationToken cancellationToken);
}

/// <summary>
/// Ledger in a separate JSON file next to the configuration (<c>import-ledger.json</c>), so the configuration schema
/// stays unchanged. Written atomically (temporary file + replace). A missing, unreadable, corrupt or newer-version file
/// is treated as empty for reading (duplicate detection by account identity still works) and is never overwritten when
/// it was written by a newer version.
/// </summary>
internal sealed partial class JsonImportLedger : IImportLedger, IDisposable
{
    internal const string FileName = "import-ledger.json";
    private const long MaxLedgerBytes = 8L * 1024 * 1024;
    private const int MaxEntries = 50_000;

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonImportLedger(string path, ILogger<JsonImportLedger> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(logger);
        _path = path;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ImportLedgerEntry>> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ReadAsync(cancellationToken).ConfigureAwait(false)).Document.Entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendAsync(IReadOnlyList<ImportLedgerEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (document, newer) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (newer)
            {
                throw new IOException("The import ledger was written by a newer version and is not modified.");
            }

            var all = document.Entries.Concat(entries).ToList();
            if (all.Count > MaxEntries)
            {
                all = all[^MaxEntries..];
            }

            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = _path + ".tmp";
            var json = JsonSerializer.SerializeToUtf8Bytes(new ImportLedgerDocument { Entries = all }, ImportLedgerJsonContext.Default.ImportLedgerDocument);
            await File.WriteAllBytesAsync(temporary, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<(ImportLedgerDocument Document, bool Newer)> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return (new ImportLedgerDocument(), false);
        }

        try
        {
            var info = new FileInfo(_path);
            if (info.Length > MaxLedgerBytes)
            {
                LogLedgerUnreadable(_logger, "too large");
                return (new ImportLedgerDocument(), false);
            }

            var bytes = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            var document = JsonSerializer.Deserialize(bytes, ImportLedgerJsonContext.Default.ImportLedgerDocument) ?? new ImportLedgerDocument();
            if (document.SchemaVersion > ImportLedgerDocument.CurrentSchemaVersion)
            {
                LogLedgerUnreadable(_logger, "newer schema version");
                return (new ImportLedgerDocument(), true);
            }

            return (document with { Entries = [.. document.Entries.Where(e => e is not null && e.Hash is not null && e.TargetId is not null)] }, false);
        }
        catch (JsonException)
        {
            LogLedgerUnreadable(_logger, "invalid JSON");
            return (new ImportLedgerDocument(), false);
        }
        catch (IOException exception)
        {
            LogLedgerUnreadable(_logger, exception.GetType().Name);
            return (new ImportLedgerDocument(), false);
        }
        catch (UnauthorizedAccessException exception)
        {
            LogLedgerUnreadable(_logger, exception.GetType().Name);
            return (new ImportLedgerDocument(), false);
        }
    }

    [LoggerMessage(EventId = 7021, Level = LogLevel.Warning, Message = "The import ledger cannot be read ({Reason}); duplicate detection uses the configured accounts only")]
    private static partial void LogLedgerUnreadable(ILogger logger, string reason);
}
