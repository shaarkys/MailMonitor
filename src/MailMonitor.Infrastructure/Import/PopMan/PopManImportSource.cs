using System.Security.Cryptography;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>
/// PopMan 1.3.18 reader (docs/migration/popman.md). Reads only <c>PopMan.ini</c> or <c>HKCU\Software\PopMan</c>, the
/// rules file and <c>BlackList.dat</c>/<c>WhiteList.dat</c>; never <c>MailCache.dat</c>, log files or anything else.
/// Passwords are never decoded (only their presence is recorded).
/// </summary>
internal sealed partial class PopManImportSource : IImportSource
{
    internal const string IniFileName = "PopMan.ini";
    internal const string DataFolderName = "Data";
    internal const string BlackListFileName = "BlackList.dat";
    internal const string WhiteListFileName = "WhiteList.dat";

    /// <summary>Data-folder files that must never be opened, even when named by <c>RulesFileName</c> (popman.md §2 step 6).</summary>
    private static readonly HashSet<string> ForbiddenDataFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "MailCache.dat", "PopManLogFile.log", "RuleLogFile.log", BlackListFileName, WhiteListFileName, IniFileName,
    };

    private readonly IImportFileSystem _files;
    private readonly IImportEnvironment _environment;
    private readonly IPopManRegistry _registry;
    private readonly ImportAccountBuilder _builder;
    private readonly ILogger _logger;

    public PopManImportSource(
        IImportFileSystem files,
        IImportEnvironment environment,
        IPopManRegistry registry,
        ImportAccountBuilder builder,
        ILogger<PopManImportSource> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _environment = environment;
        _registry = registry;
        _builder = builder;
        _logger = logger;
    }

    public ImportSourceKind Kind => ImportSourceKind.PopMan;

    private string? InstalledDataFolder =>
        _environment.RoamingAppDataDirectory is { } appData ? Path.Combine(appData, "PopMan") : null;

    public Task<ImportDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = new List<ImportSourceLocation>();
        var notices = new List<ImportNotice>();
        var locationNotices = new List<ImportNotice>();
        if (_environment.IsPopManRunning())
        {
            locationNotices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceAppMayBeRunning));
        }

        var dataFolder = InstalledDataFolder;
        var hasDataFolder = dataFolder is not null && _files.DirectoryExists(dataFolder);
        try
        {
            if (_registry.IsSupported && _registry.SettingsKeyExists())
            {
                candidates.Add(new ImportSourceLocation
                {
                    Source = ImportSourceKind.PopMan,
                    Kind = ImportLocationKind.PopManRegistry,
                    DataFolder = hasDataFolder ? dataFolder : null,
                    Notices = locationNotices,
                });
            }
            else if (hasDataFolder)
            {
                candidates.Add(new ImportSourceLocation
                {
                    Source = ImportSourceKind.PopMan,
                    Kind = ImportLocationKind.PopManDataFolder,
                    Path = dataFolder,
                    Notices = locationNotices,
                });
            }

            if (TryGetPortableFolder(_registry.ReadAutoStartCommand()) is { } portable && _files.FileExists(Path.Combine(portable, IniFileName)))
            {
                candidates.Add(new ImportSourceLocation
                {
                    Source = ImportSourceKind.PopMan,
                    Kind = ImportLocationKind.PopManIniFile,
                    Path = Path.Combine(portable, IniFileName),
                    Notices = locationNotices,
                });
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogDiscoveryFailed(_logger, exception.GetType().Name);
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceFileUnreadable, "registry"));
        }

        return Task.FromResult(new ImportDiscoveryResult(candidates, notices));
    }

    public async Task<ImportSourceReadResult> ReadAsync(ImportSourceLocation location, ImportReadOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(options);
        if (location.Source != ImportSourceKind.PopMan)
        {
            throw new ImportSourceException("The location does not belong to PopMan.");
        }

        var notices = new List<ImportNotice>();
        var unsupported = new List<ImportUnsupportedItem>();
        var fingerprints = new List<ImportSourceFingerprint>();
        if (_environment.IsPopManRunning())
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceAppMayBeRunning));
        }

        PopManSettings? settings;
        string? dataFolder;
        string? encodingName = null;
        switch (location.Kind)
        {
            case ImportLocationKind.PopManIniFile:
            case ImportLocationKind.PopManProgramFolder:
                var iniPath = location.Kind == ImportLocationKind.PopManIniFile
                    ? RequirePath(location)
                    : Path.Combine(RequirePath(location), IniFileName);
                if (!_files.FileExists(iniPath))
                {
                    throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "PopMan.ini was not found.");
                }

                dataFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(iniPath)) ?? string.Empty, DataFolderName);
                (settings, encodingName) = await ReadIniAsync(iniPath, options, notices, fingerprints, cancellationToken).ConfigureAwait(false);
                break;
            case ImportLocationKind.PopManRegistry:
                if (!_registry.IsSupported)
                {
                    throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "The registry is not available on this platform.");
                }

                settings = _registry.ReadSettings(notices)
                    ?? throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "The PopMan registry key does not exist.");
                fingerprints.Add(RegistryFingerprint(settings));
                dataFolder = location.DataFolder ?? InstalledDataFolder;
                break;
            case ImportLocationKind.PopManDataFolder:
                settings = null;
                dataFolder = RequirePath(location);
                break;
            default:
                throw new ImportSourceException("The location kind is not supported by the PopMan reader.");
        }

        var (general, globals) = PopManMapper.MapGeneral(settings, notices);
        var drafts = new List<ImportedAccountDraft>();
        if (settings is not null)
        {
            foreach (var account in PopManMapper.MapAccounts(settings, globals, notices, unsupported))
            {
                var (draft, rejected) = _builder.Build(account);
                if (draft is not null)
                {
                    drafts.Add(draft);
                }
                else if (rejected is not null)
                {
                    unsupported.Add(rejected);
                }
            }

            if (drafts.Count == 0)
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceNoAccounts));
            }
        }

        notices.Add(ImportNotice.Info(ImportNoticeCodes.SourcePasswordsNotImported));

        var rules = new List<ImportedRuleDraft>();
        if (dataFolder is not null && _files.DirectoryExists(dataFolder))
        {
            await ReadDataFilesAsync(dataFolder, globals, drafts, options, rules, unsupported, notices, fingerprints, cancellationToken).ConfigureAwait(false);
        }

        LogRead(_logger, drafts.Count, rules.Count, unsupported.Count);
        return new ImportSourceReadResult
        {
            EncodingName = encodingName,
            Fingerprints = fingerprints,
            Accounts = drafts,
            Rules = rules,
            GeneralSettings = settings is null ? null : general,
            Unsupported = unsupported,
            Notices = Bound(notices),
        };
    }

    /// <summary>
    /// Extracts the program folder from PopMan's auto-start command, which PopMan writes unquoted as
    /// <c>&lt;dir&gt;\PopMan.exe -minimize</c> (popman.md §2 step 4). Never splits on the first space.
    /// </summary>
    internal static string? TryGetPortableFolder(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 1024)
        {
            return null;
        }

        var text = command.Trim();
        const string Minimize = " -minimize";
        if (text.EndsWith(Minimize, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^Minimize.Length].TrimEnd();
        }

        if (text.Length >= 2 && text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            if (close < 0)
            {
                return null;
            }

            text = text[1..close];
        }

        if (!text.EndsWith("\\PopMan.exe", StringComparison.OrdinalIgnoreCase) && !text.EndsWith("/PopMan.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var folder = text[..^"\\PopMan.exe".Length];
        if (!Path.IsPathFullyQualified(folder) || HasParentSegment(folder) || IsUncPath(folder))
        {
            return null;
        }

        return folder;
    }

    /// <summary>
    /// Resolves <c>RulesFileName</c> inside the data folder. Rejects absolute, UNC and drive-relative paths, <c>..</c>
    /// segments, invalid characters, and files that must never be read (popman.md §2 step 6). Windows silently strips
    /// trailing dots and spaces from path segments and resolves 8.3 short names, so such names are rejected and the
    /// deny-list is applied to the normalized path as well ("MailCache.dat." or "MAILCA~1.DAT" never reach the cache).
    /// </summary>
    internal static string? ResolveRulesFile(string dataFolder, string fileName)
    {
        var name = fileName.Trim();
        if (name.Length is 0 or > 260 || Path.IsPathRooted(name) || name.Contains(':', StringComparison.Ordinal)
            || HasParentSegment(name) || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || name.Any(c => char.IsControl(c) || c is '*' or '?' or '"' or '<' or '>' or '|' or '~'))
        {
            return null;
        }

        if (name.Split('\\', '/').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')))
        {
            return null;
        }

        if (IsForbiddenDataFile(name))
        {
            return null;
        }

        var root = Path.GetFullPath(dataFolder);
        var full = Path.GetFullPath(Path.Combine(root, name));
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) && !IsForbiddenDataFile(full) ? full : null;
    }

    private static bool IsForbiddenDataFile(string path) =>
        ForbiddenDataFiles.Contains(Path.GetFileName(path)) || path.EndsWith(".log", StringComparison.OrdinalIgnoreCase);

    private static bool HasParentSegment(string path) =>
        path.Split('\\', '/').Any(segment => segment == "..");

    private static bool IsUncPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    private static string RequirePath(ImportSourceLocation location) =>
        string.IsNullOrWhiteSpace(location.Path) ? throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "No path was given.") : location.Path;

    private static List<ImportNotice> Bound(List<ImportNotice> notices)
    {
        if (notices.Count <= ImportLimits.MaxNotices)
        {
            return notices;
        }

        var bounded = notices.Take(ImportLimits.MaxNotices).ToList();
        bounded.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "notices"));
        return bounded;
    }

    private static ImportSourceFingerprint Fingerprint(string logicalName, byte[] bytes) =>
        new(logicalName, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength);

    /// <summary>Canonical dump of the registry tree; secret values contribute only their presence.</summary>
    private static ImportSourceFingerprint RegistryFingerprint(PopManSettings settings)
    {
        var builder = new StringBuilder();
        Append(settings.Root, string.Empty);
        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        return Fingerprint("registry", bytes);

        void Append(PopManKey key, string path)
        {
            builder.Append('[').Append(path).Append("]\n");
            foreach (var value in key.Values)
            {
                var secret = value.Name.Equals("Pass", StringComparison.OrdinalIgnoreCase) || value.Name.Equals("CurrPd", StringComparison.OrdinalIgnoreCase);
                builder.Append(value.Name).Append('=');
                if (secret)
                {
                    builder.Append(string.IsNullOrEmpty(value.Text) && value.Dword is null ? "<empty>" : "<set>");
                }
                else
                {
                    builder.Append(value.Text ?? value.Dword?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "<unsupported>");
                }

                builder.Append('\n');
            }

            foreach (var child in key.Children)
            {
                Append(child, path + "\\" + child.Name);
            }
        }
    }

    private async Task<(PopManSettings Settings, string? EncodingName)> ReadIniAsync(
        string iniPath,
        ImportReadOptions options,
        List<ImportNotice> notices,
        List<ImportSourceFingerprint> fingerprints,
        CancellationToken cancellationToken)
    {
        var bytes = await _files.ReadAllBytesAsync(iniPath, ImportLimits.MaxIniBytes, cancellationToken).ConfigureAwait(false);
        fingerprints.Add(Fingerprint(IniFileName, bytes));
        if (bytes.Length == 0)
        {
            // PopMan has not yet copied the registry into the INI (popman.md §2 step 5).
            notices.Add(ImportNotice.Warning(
                ImportNoticeCodes.SourceEmptyIniUseRegistry,
                _registry.IsSupported && _registry.SettingsKeyExists() ? "registry" : null));
            return (new PopManSettings(new PopManKey(string.Empty), valueNamesCaseSensitive: true), null);
        }

        if (PopManTextDecoder.ContainsNul(bytes))
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceBinaryContent, "PopMan.ini is not a text file.");
        }

        var decoded = PopManTextDecoder.DecodeAnsiFile(bytes, options.CodePageOverride);
        notices.Add(decoded.Notice);
        return (PopManIniParser.Parse(decoded.Text, notices), decoded.Encoding.WebName);
    }

    private async Task ReadDataFilesAsync(
        string dataFolder,
        PopManGlobals globals,
        List<ImportedAccountDraft> drafts,
        ImportReadOptions options,
        List<ImportedRuleDraft> rules,
        List<ImportUnsupportedItem> unsupported,
        List<ImportNotice> notices,
        List<ImportSourceFingerprint> fingerprints,
        CancellationToken cancellationToken)
    {
        // White list first so its Protect action covers the rules that follow (Protect affects later rules only).
        var whiteList = await ReadListAsync(dataFolder, WhiteListFileName, options, unsupported, notices, fingerprints, cancellationToken).ConfigureAwait(false);
        if (PopManRuleMapper.MapWhiteList(whiteList) is { } whiteRule)
        {
            rules.Add(whiteRule);
        }

        var rulesPath = ResolveRulesFile(dataFolder, globals.RulesFileName);
        if (rulesPath is null)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceRulesFileNameRejected));
        }
        else if (_files.FileExists(rulesPath))
        {
            var bytes = await _files.ReadAllBytesAsync(rulesPath, ImportLimits.MaxRulesBytes, cancellationToken).ConfigureAwait(false);
            fingerprints.Add(Fingerprint("rules", bytes));
            if (PopManTextDecoder.ContainsNul(bytes))
            {
                notices.Add(ImportNotice.Error(ImportNoticeCodes.SourceBinaryContent, "rules"));
            }
            else
            {
                var document = PopManRulesParser.Parse(PopManTextDecoder.DecodeRulesFile(bytes));
                var accountsByName = new Dictionary<string, AccountId>(StringComparer.OrdinalIgnoreCase);
                foreach (var draft in drafts)
                {
                    accountsByName.TryAdd(draft.SourceName, draft.Settings.Id);
                }

                PopManRuleMapper.MapRules(document, accountsByName, rules, unsupported, notices);
            }
        }

        var blackList = await ReadListAsync(dataFolder, BlackListFileName, options, unsupported, notices, fingerprints, cancellationToken).ConfigureAwait(false);
        if (PopManRuleMapper.MapBlackList(blackList, globals.BlackListMarksOnly) is { } blackRule)
        {
            rules.Add(blackRule);
        }
    }

    private async Task<IReadOnlyList<PopManListEntry>> ReadListAsync(
        string dataFolder,
        string fileName,
        ImportReadOptions options,
        List<ImportUnsupportedItem> unsupported,
        List<ImportNotice> notices,
        List<ImportSourceFingerprint> fingerprints,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(dataFolder, fileName);
        if (!_files.FileExists(path))
        {
            return [];
        }

        var bytes = await _files.ReadAllBytesAsync(path, ImportLimits.MaxAddressListBytes, cancellationToken).ConfigureAwait(false);
        fingerprints.Add(Fingerprint(fileName, bytes));
        if (PopManTextDecoder.ContainsNul(bytes))
        {
            notices.Add(ImportNotice.Error(ImportNoticeCodes.SourceBinaryContent, fileName));
            return [];
        }

        var decoded = PopManTextDecoder.DecodeAnsiFile(bytes, options.CodePageOverride);
        return PopManAddressListParser.Parse(decoded.Text, fileName, unsupported, notices);
    }

    [LoggerMessage(EventId = 7001, Level = LogLevel.Information, Message = "PopMan import read: {AccountCount} accounts, {RuleCount} rules, {UnsupportedCount} unsupported items")]
    private static partial void LogRead(ILogger logger, int accountCount, int ruleCount, int unsupportedCount);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Warning, Message = "PopMan discovery could not read the registry ({ErrorType})")]
    private static partial void LogDiscoveryFailed(ILogger logger, string errorType);
}
