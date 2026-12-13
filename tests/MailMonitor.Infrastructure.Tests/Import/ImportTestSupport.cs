using System.Collections.Concurrent;
using System.Text;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Infrastructure.AccountDiscovery;
using MailMonitor.Infrastructure.Import;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.Import.Thunderbird;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>
/// In-memory, read-only file system. Records every file the importer opens so tests can prove that password stores,
/// caches and logs are never read. Paths are compared case-insensitively after <see cref="Path.GetFullPath(string)"/>.
/// </summary>
internal sealed class InMemoryImportFileSystem : IImportFileSystem
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _directories = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> OpenedFiles { get; } = new();

    public static string Root { get; } = Path.Combine(Path.GetTempPath(), "mm-import-fake-root");

    public static string PathOf(params string[] parts) => Path.GetFullPath(Path.Combine([Root, .. parts]));

    public void AddFile(string path, byte[] content)
    {
        var full = Path.GetFullPath(path);
        _files[full] = content;
        for (var directory = Path.GetDirectoryName(full); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            _directories[directory] = true;
        }
    }

    public void AddText(string path, string content, Encoding? encoding = null) => AddFile(path, (encoding ?? Encoding.UTF8).GetBytes(content));

    public void AddDirectory(string path) => _directories[Path.GetFullPath(path)] = true;

    public bool FileExists(string path) => _files.ContainsKey(Path.GetFullPath(path));

    public bool DirectoryExists(string path) => _directories.ContainsKey(Path.GetFullPath(path));

    public bool WasOpened(string fileName) => OpenedFiles.Any(p => string.Equals(Path.GetFileName(p), fileName, StringComparison.OrdinalIgnoreCase));

    public Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(path);
        OpenedFiles.Enqueue(full);
        if (!_files.TryGetValue(full, out var bytes))
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "missing");
        }

        if (bytes.LongLength > maxBytes)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileTooLarge, "too large");
        }

        return Task.FromResult(bytes.ToArray());
    }
}

internal sealed class FakeImportEnvironment : IImportEnvironment
{
    public bool IsWindows { get; set; } = true;

    public bool IsMacOS { get; set; }

    public string? RoamingAppDataDirectory { get; set; } = InMemoryImportFileSystem.PathOf("AppData", "Roaming");

    public string? HomeDirectory { get; set; } = InMemoryImportFileSystem.PathOf("home", "user");

    public bool PopManRunning { get; set; }

    public bool IsPopManRunning() => PopManRunning;
}

/// <summary>Registry fake: values are added as (key path, name, string or DWORD).</summary>
internal sealed class FakePopManRegistry : IPopManRegistry
{
    private readonly PopManKey _root = new(string.Empty);

    public bool IsSupported { get; set; } = true;

    public bool Exists { get; set; }

    public string? AutoStartCommand { get; set; }

    public int ReadCount { get; private set; }

    public FakePopManRegistry Set(string keyPath, string name, string value)
    {
        Exists = true;
        Key(keyPath).SetValue(new PopManValue(name, value, null));
        return this;
    }

    public FakePopManRegistry Set(string keyPath, string name, uint value)
    {
        Exists = true;
        Key(keyPath).SetValue(new PopManValue(name, null, value));
        return this;
    }

    public FakePopManRegistry SetBinary(string keyPath, string name)
    {
        Exists = true;
        Key(keyPath).SetValue(new PopManValue(name, null, null, IsUnsupportedType: true));
        return this;
    }

    public bool SettingsKeyExists() => IsSupported && Exists;

    public PopManSettings? ReadSettings(List<ImportNotice> notices)
    {
        ReadCount++;
        return SettingsKeyExists() ? new PopManSettings(_root, valueNamesCaseSensitive: false) : null;
    }

    public string? ReadAutoStartCommand() => AutoStartCommand;

    private PopManKey Key(string path)
    {
        var node = _root;
        foreach (var segment in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.GetOrAddChild(segment);
        }

        return node;
    }
}

internal sealed class InMemoryLedger : IImportLedger
{
    public List<ImportLedgerEntry> Entries { get; } = [];

    public bool FailWrites { get; set; }

    public Task<IReadOnlyList<ImportLedgerEntry>> LoadAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ImportLedgerEntry>>([.. Entries]);

    public Task AppendAsync(IReadOnlyList<ImportLedgerEntry> entries, CancellationToken cancellationToken)
    {
        if (FailWrites)
        {
            throw new IOException("disk full");
        }

        Entries.AddRange(entries);
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryConfigurationStore : IConfigurationStore
{
    public AppConfiguration Current { get; set; } = new();

    public int SaveCount { get; private set; }

    public Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(Current);

    public Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        SaveCount++;
        Current = configuration;
        return Task.CompletedTask;
    }
}

/// <summary>Builds the import stack over in-memory fakes.</summary>
internal sealed class ImportHarness
{
    public InMemoryImportFileSystem Files { get; } = new();

    public FakeImportEnvironment Environment { get; } = new();

    public FakePopManRegistry Registry { get; } = new();

    public InMemoryLedger Ledger { get; } = new();

    public InMemoryConfigurationStore Store { get; } = new();

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));

    public ListLogger<PopManImportSource> PopManLogger { get; } = new();

    public ListLogger<ThunderbirdImportSource> ThunderbirdLogger { get; } = new();

    public ListLogger<ImportService> ServiceLogger { get; } = new();

    public IOAuthProviderRegistry OAuth { get; } = CreateOAuthRegistry("microsoft", "google");

    public static IOAuthProviderRegistry CreateOAuthRegistry(params string[] ids)
    {
        var registry = Substitute.For<IOAuthProviderRegistry>();
        registry.Find(Arg.Any<string>()).Returns(call => ids.Contains(call.Arg<string>())
            ? new OAuthProviderRegistration { Id = call.Arg<string>(), DisplayName = call.Arg<string>(), ClientKind = default, Resources = [] }
            : null);
        return registry;
    }

    public ImportAccountBuilder Builder() =>
        new(new ProviderPresetCatalog(NullLogger<ProviderPresetCatalog>.Instance), OAuth);

    public PopManImportSource PopMan() => new(Files, Environment, Registry, Builder(), PopManLogger);

    public ThunderbirdImportSource Thunderbird() => new(Files, Environment, Builder(), ThunderbirdLogger);

    public ConfigurationImportTarget Target() => new(Store);

    public ImportService Service(IImportTarget? target = null) =>
        new([PopMan(), Thunderbird()], target ?? Target(), Ledger, Time, ServiceLogger);

    public string AllLogText => PopManLogger.AllText + "\n" + ThunderbirdLogger.AllText + "\n" + ServiceLogger.AllText;
}

internal static class Fixtures
{
    public static Encoding Windows1252 { get; } = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    public static Encoding Windows1250 { get; } = CodePagesEncodingProvider.Instance.GetEncoding(1250)!;

    /// <summary>A dummy, non-secret placeholder standing in for PopMan's obfuscated <c>Pass</c> (never a real value).</summary>
    public const string PassCanary = "Q0FOQVJZLU5PVC1BLVJFQUwtUEFTU1dPUkQ=";

    /// <summary>PopMan writes CRLF; fixtures are written with LF in source and converted.</summary>
    public static string Crlf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
}
