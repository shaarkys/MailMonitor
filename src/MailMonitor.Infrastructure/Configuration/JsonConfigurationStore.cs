using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Configuration;

/// <summary>
/// Stores <see cref="AppConfiguration"/> as indented JSON ("settings.json").
/// <list type="bullet">
/// <item>Saves are atomic: the new content is written and flushed to "settings.json.tmp", the current
/// file is copied to "settings.json.bak", and the temporary file replaces the target in one rename.</item>
/// <item>Older schema versions are migrated forward in memory by <see cref="IConfigurationMigration"/>
/// steps; the migrated form is written on the next save, while the previous file survives as ".bak".</item>
/// <item>A file written by a newer schema version is never overwritten: loading throws
/// <see cref="UnsupportedConfigurationVersionException"/> and every later save is refused.</item>
/// <item>An unparseable file is renamed to "settings.json.corrupt-&lt;UTC timestamp&gt;" and the backup
/// (or, failing that, the defaults) is used.</item>
/// <item>Unknown properties are ignored on read and therefore dropped on the next save; the backup
/// keeps the previous file. Schema changes that must survive older builds require a version bump.</item>
/// <item>Credentials are never stored: secrets are only referenced through <see cref="SecretReference"/>.
/// Advanced-mode OAuth client secrets are dropped on save (they belong in the secret store).</item>
/// </list>
/// </summary>
public sealed partial class JsonConfigurationStore : IConfigurationStore, IDisposable
{
    /// <summary>Upper bound for the configuration file; anything larger is treated as corrupt.</summary>
    public const long MaxFileSizeBytes = 16 * 1024 * 1024;

    private const string SchemaVersionProperty = "schemaVersion";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    private readonly string _filePath;
    private readonly IReadOnlyList<IConfigurationMigration> _migrations;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JsonConfigurationStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Set once a newer-schema file was seen; from then on the store never writes.
    private int? _foreignNewerVersion;

    public JsonConfigurationStore(
        string filePath,
        TimeProvider timeProvider,
        ILogger<JsonConfigurationStore> logger,
        IReadOnlyList<IConfigurationMigration>? migrations = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _filePath = Path.GetFullPath(filePath);
        _timeProvider = timeProvider;
        _logger = logger;
        _migrations = (migrations ?? ConfigurationMigrations.BuiltIn).OrderBy(m => m.FromVersion).ToArray();
        ValidateMigrationChain(_migrations);
    }

    public string FilePath => _filePath;

    public string BackupPath => _filePath + ".bak";

    private string TempPath => _filePath + ".tmp";

    public async Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
            {
                LogNoConfigurationFile(_logger);
                return new AppConfiguration();
            }

            try
            {
                return await ReadFileAsync(_filePath, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                LogCorruptConfiguration(_logger, ex.Message);
            }

            QuarantineCorruptFile();

            if (File.Exists(BackupPath))
            {
                try
                {
                    var restored = await ReadFileAsync(BackupPath, cancellationToken).ConfigureAwait(false);
                    LogRestoredFromBackup(_logger);

                    // Put the backup back in place, so later loads (and load-modify-save sequences)
                    // see the restored configuration instead of the defaults of a missing file.
                    await ReinstateBackupAsync(cancellationToken).ConfigureAwait(false);
                    return restored;
                }
                catch (InvalidDataException ex)
                {
                    LogCorruptBackup(_logger, ex.Message);
                }
            }

            LogUsingDefaults(_logger);
            return new AppConfiguration();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfForeignNewer();
            var currentFileUsable = await InspectCurrentFileAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfForeignNewer();

            var content = Serialize(PrepareForSave(configuration));
            var directory = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(directory);

            await WriteDurableAsync(TempPath, content, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(_filePath))
            {
                if (currentFileUsable)
                {
                    File.Copy(_filePath, BackupPath, overwrite: true);
                }
                else
                {
                    // Never replace a good backup with an unreadable file; keep the bad file aside instead.
                    QuarantineCorruptFile();
                }
            }

            File.Move(TempPath, _filePath, overwrite: true);
            LogSaved(_logger, content.Length);
        }
        catch
        {
            TryDeleteTemp();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes a shareable copy of <paramref name="configuration"/> without credential bindings:
    /// password references, provider account identifiers and client secrets are removed.
    /// </summary>
    public async Task ExportAsync(AppConfiguration configuration, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(destination);

        var sanitized = StripCredentials(configuration) with { SchemaVersion = AppConfiguration.CurrentSchemaVersion };
        await JsonSerializer.SerializeAsync(destination, sanitized, ConfigurationJsonContext.Default.AppConfiguration, cancellationToken)
            .ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        LogExported(_logger, sanitized.Accounts.Count);
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Serializes with the store's settings (exposed for diagnostics and tests).</summary>
    internal static byte[] Serialize(AppConfiguration configuration) =>
        JsonSerializer.SerializeToUtf8Bytes(configuration, ConfigurationJsonContext.Default.AppConfiguration);

    internal static AppConfiguration StripCredentials(AppConfiguration configuration) => configuration with
    {
        Accounts = configuration.Accounts
            .Select(account => account with
            {
                Authentication = account.Authentication with
                {
                    PasswordReference = null,
                    OAuth = account.Authentication.OAuth is { } oauth ? oauth with { ProviderAccountId = null } : null,
                },
            })
            .ToArray(),
        CustomOAuthRegistrations = configuration.CustomOAuthRegistrations
            .Select(registration => registration with { ClientSecret = null })
            .ToArray(),
    };

    private AppConfiguration PrepareForSave(AppConfiguration configuration)
    {
        var secretCount = configuration.CustomOAuthRegistrations.Count(r => !string.IsNullOrEmpty(r.ClientSecret));
        if (secretCount > 0)
        {
            LogClientSecretsDropped(_logger, secretCount);
        }

        return configuration with
        {
            SchemaVersion = AppConfiguration.CurrentSchemaVersion,
            CustomOAuthRegistrations = configuration.CustomOAuthRegistrations
                .Select(registration => registration with { ClientSecret = null })
                .ToArray(),
        };
    }

    /// <summary>Reads, version-checks, migrates and deserializes one file.</summary>
    /// <exception cref="InvalidDataException">The file is not a valid configuration.</exception>
    /// <exception cref="UnsupportedConfigurationVersionException">The file has a newer schema.</exception>
    private async Task<AppConfiguration> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedAsync(path, cancellationToken).ConfigureAwait(false);

        JsonObject document;
        try
        {
            document = ParseDocument(bytes) as JsonObject
                ?? throw new InvalidDataException("The configuration root is not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(DescribeJsonError(ex), ex);
        }

        var version = ReadSchemaVersion(document);
        if (version > AppConfiguration.CurrentSchemaVersion)
        {
            _foreignNewerVersion = version;
            LogNewerSchema(_logger, version, AppConfiguration.CurrentSchemaVersion);
            throw new UnsupportedConfigurationVersionException(version, AppConfiguration.CurrentSchemaVersion);
        }

        if (version < AppConfiguration.CurrentSchemaVersion)
        {
            document = Migrate(document, version);
        }

        ConfigurationDefaults.Apply(document);

        var invalidReferences = CountInvalidSecretReferences(document);
        if (invalidReferences > 0)
        {
            LogInvalidSecretReferences(_logger, invalidReferences);
        }

        try
        {
            var configuration = document.Deserialize(ConfigurationJsonContext.Default.AppConfiguration)
                ?? throw new InvalidDataException("The configuration document is empty.");
            return configuration with { SchemaVersion = AppConfiguration.CurrentSchemaVersion };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(DescribeJsonError(ex), ex);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            // Malformed content can surface as these from converters or required-member checks.
            throw new InvalidDataException("The configuration content is invalid: " + ex.GetType().Name, ex);
        }
    }

    private JsonObject Migrate(JsonObject document, int fromVersion)
    {
        var current = fromVersion;
        foreach (var migration in _migrations.Where(m => m.FromVersion >= fromVersion))
        {
            if (migration.FromVersion != current)
            {
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"No configuration migration from schema version {current}."));
            }

            document = migration.Migrate(document);
            current++;
            document[SchemaVersionProperty] = current;
            LogMigrated(_logger, migration.FromVersion, current);
            if (current == AppConfiguration.CurrentSchemaVersion)
            {
                break;
            }
        }

        if (current != AppConfiguration.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Configuration migrations end at schema version {current}."));
        }

        return document;
    }

    private static int ReadSchemaVersion(JsonObject document)
    {
        if (!document.TryGetPropertyValue(SchemaVersionProperty, out var node) || node is null)
        {
            return 0;
        }

        if (node is JsonValue value && value.TryGetValue<int>(out var version) && version >= 0)
        {
            return version;
        }

        throw new InvalidDataException("The configuration schema version is not a non-negative integer.");
    }

    private static int CountInvalidSecretReferences(JsonObject document)
    {
        if (document["accounts"] is not JsonArray accounts)
        {
            return 0;
        }

        var count = 0;
        foreach (var account in accounts.OfType<JsonObject>())
        {
            if (account["authentication"] is JsonObject authentication
                && authentication["passwordReference"] is { } reference
                && !(reference is JsonValue value && value.TryGetValue<string>(out var text) && SecretReference.TryParse(text, out _)))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Re-reads the schema version of the file about to be replaced, so that a file written by a newer
    /// build in the meantime is never overwritten. Returns false when the file is not valid JSON.
    /// </summary>
    private async Task<bool> InspectCurrentFileAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return true;
        }

        try
        {
            var bytes = await ReadBoundedAsync(_filePath, cancellationToken).ConfigureAwait(false);
            if (ParseDocument(bytes) is not JsonObject document)
            {
                LogUnreadableBeforeSave(_logger, "NotAnObject");
                return false;
            }

            var version = ReadSchemaVersion(document);
            if (version > AppConfiguration.CurrentSchemaVersion)
            {
                _foreignNewerVersion = version;
                LogNewerSchema(_logger, version, AppConfiguration.CurrentSchemaVersion);
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            LogUnreadableBeforeSave(_logger, ex.GetType().Name);
            return false;
        }
    }

    private static JsonNode? ParseDocument(byte[] bytes)
    {
        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        var span = bytes.AsSpan();
        if (span.StartsWith(utf8Bom))
        {
            span = span[utf8Bom.Length..];
        }

        return JsonNode.Parse(span, nodeOptions: null, DocumentOptions);
    }

    private void ThrowIfForeignNewer()
    {
        if (_foreignNewerVersion is { } version)
        {
            throw new UnsupportedConfigurationVersionException(version, AppConfiguration.CurrentSchemaVersion);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > MaxFileSizeBytes)
            {
                throw new InvalidDataException("The configuration file exceeds the maximum supported size.");
            }

            var buffer = new byte[stream.Length];
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer;
        }
    }

    private static async Task WriteDurableAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(path, options);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Copies the backup over the (already quarantined) configuration file through the temporary file
    /// and an atomic rename. The backup itself stays untouched. A failure is logged and not fatal: the
    /// caller still returns the restored content, and the next save writes the file.
    /// </summary>
    private async Task ReinstateBackupAsync(CancellationToken cancellationToken)
    {
        try
        {
            var content = await ReadBoundedAsync(BackupPath, cancellationToken).ConfigureAwait(false);
            await WriteDurableAsync(TempPath, content, cancellationToken).ConfigureAwait(false);
            File.Move(TempPath, _filePath, overwrite: false);
            LogBackupReinstated(_logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogBackupReinstateFailed(_logger, ex.GetType().Name);
            TryDeleteTemp();
        }
    }

    private void QuarantineCorruptFile()
    {
        var timestamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var target = _filePath + ".corrupt-" + timestamp;
        try
        {
            File.Move(_filePath, target, overwrite: false);
            LogQuarantined(_logger, Path.GetFileName(target));
        }
        catch (IOException ex)
        {
            // Keep going with the backup/defaults; the next save will move the bad file to ".bak".
            LogQuarantineFailed(_logger, ex.GetType().Name);
        }
        catch (UnauthorizedAccessException ex)
        {
            LogQuarantineFailed(_logger, ex.GetType().Name);
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            File.Delete(TempPath);
        }
        catch (IOException ex)
        {
            LogTempCleanupFailed(_logger, ex.GetType().Name);
        }
        catch (UnauthorizedAccessException ex)
        {
            LogTempCleanupFailed(_logger, ex.GetType().Name);
        }
    }

    // JsonException messages contain a path and position but no content, so they are safe to log.
    private static string DescribeJsonError(JsonException ex) =>
        string.Create(CultureInfo.InvariantCulture, $"Invalid JSON at path '{ex.Path}', line {ex.LineNumber}, position {ex.BytePositionInLine}.");

    private static void ValidateMigrationChain(IReadOnlyList<IConfigurationMigration> migrations)
    {
        for (var i = 1; i < migrations.Count; i++)
        {
            if (migrations[i].FromVersion != migrations[i - 1].FromVersion + 1)
            {
                throw new ArgumentException("Configuration migrations must form a contiguous chain.", nameof(migrations));
            }
        }
    }

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "No configuration file exists yet; using defaults.")]
    private static partial void LogNoConfigurationFile(ILogger logger);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "The configuration file is corrupt: {Reason}")]
    private static partial void LogCorruptConfiguration(ILogger logger, string reason);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "The configuration was restored from the backup file.")]
    private static partial void LogRestoredFromBackup(ILogger logger);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "The configuration backup is also unusable: {Reason}")]
    private static partial void LogCorruptBackup(ILogger logger, string reason);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "No usable configuration was found; using defaults.")]
    private static partial void LogUsingDefaults(ILogger logger);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Information, Message = "Configuration saved ({Bytes} bytes).")]
    private static partial void LogSaved(ILogger logger, int bytes);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Error, Message = "The configuration was written by schema version {FoundVersion}, newer than the supported version {SupportedVersion}; it will not be modified.")]
    private static partial void LogNewerSchema(ILogger logger, int foundVersion, int supportedVersion);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Information, Message = "Configuration migrated from schema version {FromVersion} to {ToVersion}.")]
    private static partial void LogMigrated(ILogger logger, int fromVersion, int toVersion);

    [LoggerMessage(EventId = 1008, Level = LogLevel.Warning, Message = "{Count} account(s) contain an invalid credential reference; the value was discarded and the credential must be entered again.")]
    private static partial void LogInvalidSecretReferences(ILogger logger, int count);

    [LoggerMessage(EventId = 1009, Level = LogLevel.Warning, Message = "The corrupt configuration file was preserved as {FileName}.")]
    private static partial void LogQuarantined(ILogger logger, string fileName);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Error, Message = "The corrupt configuration file could not be moved aside ({ErrorType}).")]
    private static partial void LogQuarantineFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 1011, Level = LogLevel.Warning, Message = "The temporary configuration file could not be deleted ({ErrorType}).")]
    private static partial void LogTempCleanupFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 1012, Level = LogLevel.Warning, Message = "{Count} advanced OAuth registration client secret(s) were not written to the configuration; client secrets belong in the secret store.")]
    private static partial void LogClientSecretsDropped(ILogger logger, int count);

    [LoggerMessage(EventId = 1013, Level = LogLevel.Warning, Message = "The existing configuration file could not be read before saving ({ErrorType}); it is moved aside instead of becoming the backup.")]
    private static partial void LogUnreadableBeforeSave(ILogger logger, string errorType);

    [LoggerMessage(EventId = 1014, Level = LogLevel.Information, Message = "Configuration exported without credentials ({AccountCount} account(s)).")]
    private static partial void LogExported(ILogger logger, int accountCount);

    [LoggerMessage(EventId = 1015, Level = LogLevel.Information, Message = "The configuration file was rewritten from the backup.")]
    private static partial void LogBackupReinstated(ILogger logger);

    [LoggerMessage(EventId = 1016, Level = LogLevel.Error, Message = "The configuration file could not be rewritten from the backup ({ErrorType}); the restored settings are kept in memory until the next save.")]
    private static partial void LogBackupReinstateFailed(ILogger logger, string errorType);
}
