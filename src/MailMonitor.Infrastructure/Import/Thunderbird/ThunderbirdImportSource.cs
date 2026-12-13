using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Import.Thunderbird;

/// <summary>
/// Thunderbird reader (docs/migration/thunderbird.md). Discovery reads only <c>profiles.ini</c> and
/// <c>installs.ini</c> in the per-user Thunderbird folder; an import reads only the profile's <c>prefs.js</c>.
/// <c>logins.json</c>, <c>key4.db</c> and every other profile file are never opened: passwords stay in Thunderbird.
/// </summary>
internal sealed partial class ThunderbirdImportSource : IImportSource
{
    internal const string PrefsFileName = "prefs.js";
    internal const string ProfilesIniFileName = "profiles.ini";
    internal const string InstallsIniFileName = "installs.ini";

    private readonly IImportFileSystem _files;
    private readonly IImportEnvironment _environment;
    private readonly ImportAccountBuilder _builder;
    private readonly ILogger _logger;

    public ThunderbirdImportSource(IImportFileSystem files, IImportEnvironment environment, ImportAccountBuilder builder, ILogger<ThunderbirdImportSource> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _environment = environment;
        _builder = builder;
        _logger = logger;
    }

    public ImportSourceKind Kind => ImportSourceKind.Thunderbird;

    /// <summary>The per-user folder that holds <c>profiles.ini</c> on this platform, or null when unknown.</summary>
    internal string? ProfilesRoot
    {
        get
        {
            if (_environment.IsWindows)
            {
                return _environment.RoamingAppDataDirectory is { } appData ? Path.Combine(appData, "Thunderbird") : null;
            }

            if (_environment.HomeDirectory is not { } home)
            {
                return null;
            }

            return _environment.IsMacOS ? Path.Combine(home, "Library", "Thunderbird") : Path.Combine(home, ".thunderbird");
        }
    }

    public async Task<ImportDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        var root = ProfilesRoot;
        if (root is null)
        {
            return ImportDiscoveryResult.Empty;
        }

        var profilesIni = Path.Combine(root, ProfilesIniFileName);
        if (!_files.FileExists(profilesIni))
        {
            return ImportDiscoveryResult.Empty;
        }

        var notices = new List<ImportNotice>();
        try
        {
            var profiles = ThunderbirdProfiles.ParseIni(
                await _files.ReadAllBytesAsync(profilesIni, ImportLimits.MaxProfilesIniBytes, cancellationToken).ConfigureAwait(false));
            Dictionary<string, Dictionary<string, string>>? installs = null;
            var installsIni = Path.Combine(root, InstallsIniFileName);
            if (_files.FileExists(installsIni))
            {
                installs = ThunderbirdProfiles.ParseIni(
                    await _files.ReadAllBytesAsync(installsIni, ImportLimits.MaxProfilesIniBytes, cancellationToken).ConfigureAwait(false));
            }

            var candidates = ThunderbirdProfiles.Resolve(root, profiles, installs)
                .Where(p => _files.FileExists(Path.Combine(p.Folder, PrefsFileName)))
                .OrderByDescending(p => p.IsDefault)
                .Select(p => new ImportSourceLocation
                {
                    Source = ImportSourceKind.Thunderbird,
                    Kind = ImportLocationKind.ThunderbirdProfile,
                    Path = p.Folder,
                    Label = ImportAccountBuilder.CleanText(p.Name, 100),
                    IsDefault = p.IsDefault,
                })
                .ToList();
            return new ImportDiscoveryResult(candidates, notices);
        }
        catch (ImportSourceException exception)
        {
            LogDiscoveryFailed(_logger, exception.Code);
            notices.Add(ImportNotice.Warning(exception.Code, ProfilesIniFileName));
            return new ImportDiscoveryResult([], notices);
        }
    }

    public async Task<ImportSourceReadResult> ReadAsync(ImportSourceLocation location, ImportReadOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(options);
        if (location.Source != ImportSourceKind.Thunderbird || location.Kind != ImportLocationKind.ThunderbirdProfile || string.IsNullOrWhiteSpace(location.Path))
        {
            throw new ImportSourceException("The location is not a Thunderbird profile.");
        }

        var prefsPath = Path.Combine(location.Path, PrefsFileName);
        if (!_files.FileExists(prefsPath))
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "prefs.js was not found in the profile folder.");
        }

        var bytes = await _files.ReadAllBytesAsync(prefsPath, ImportLimits.MaxPrefsBytes, cancellationToken).ConfigureAwait(false);
        var fingerprint = new ImportSourceFingerprint(PrefsFileName, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength);
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceBinaryContent, "prefs.js is not valid UTF-8.", exception);
        }

        if (text.Length > 0 && text[0] == '﻿')
        {
            text = text[1..];
        }

        var prefs = ThunderbirdPrefsParser.Parse(text);
        var notices = new List<ImportNotice> { ImportNotice.Info(ImportNoticeCodes.SourcePasswordsNotImported) };
        if (prefs.ErrorCount > 0)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceParseErrors, prefs.ErrorCount.ToString(CultureInfo.InvariantCulture)));
        }

        if (prefs.TruncatedAtLimit)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "prefs"));
        }

        var unsupported = new List<ImportUnsupportedItem>();
        var drafts = new List<ImportedAccountDraft>();
        foreach (var account in MapAccounts(prefs, notices, unsupported))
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

        LogRead(_logger, drafts.Count, unsupported.Count, prefs.ErrorCount);
        return new ImportSourceReadResult
        {
            EncodingName = "utf-8",
            Fingerprints = [fingerprint],
            Accounts = drafts,
            Unsupported = unsupported,
            Notices = notices,
        };
    }

    internal static List<ImportedServerAccount> MapAccounts(ThunderbirdPrefs prefs, List<ImportNotice> notices, List<ImportUnsupportedItem> unsupported)
    {
        var result = new List<ImportedServerAccount>();
        var defaultAccount = prefs.GetString("mail.accountmanager.defaultaccount");
        var accountKeys = (prefs.GetString("mail.accountmanager.accounts") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsPrefKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The default account first, the rest in Thunderbird's order.
        if (defaultAccount is not null && accountKeys.Remove(defaultAccount))
        {
            accountKeys.Insert(0, defaultAccount);
        }

        var localFoldersReported = false;
        foreach (var accountKey in accountKeys)
        {
            if (result.Count >= ImportLimits.MaxAccounts)
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "accounts"));
                break;
            }

            var serverKey = prefs.GetString($"mail.account.{accountKey}.server");
            if (serverKey is null || !IsPrefKey(serverKey))
            {
                // Accounts without an incoming server (identity-only) have nothing to monitor.
                continue;
            }

            var prefix = $"mail.server.{serverKey}.";
            var type = prefs.GetString(prefix + "type");
            var name = prefs.GetString(prefix + "name");
            MailProtocol protocol;
            switch (type)
            {
                case "imap":
                    protocol = MailProtocol.Imap;
                    break;
                case "pop3":
                    protocol = MailProtocol.Pop3;
                    break;
                case "none":
                    if (!localFoldersReported)
                    {
                        notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountLocalFoldersSkipped));
                        localFoldersReported = true;
                    }

                    continue;
                default:
                    unsupported.Add(new ImportUnsupportedItem
                    {
                        Category = "account",
                        Name = ImportAccountBuilder.CleanText(name) ?? serverKey,
                        Reason = ImportNotice.Error(ImportNoticeCodes.AccountServerTypeUnsupported, ImportAccountBuilder.CleanText(type, 32)),
                    });
                    continue;
            }

            result.Add(MapServer(prefs, accountKey, serverKey, protocol, name, accountKey == defaultAccount));
        }

        return result;
    }

    private static ImportedServerAccount MapServer(ThunderbirdPrefs prefs, string accountKey, string serverKey, MailProtocol protocol, string? name, bool isDefault)
    {
        var prefix = $"mail.server.{serverKey}.";
        var notices = new List<ImportNotice>();
        var needsReview = false;

        var host = prefs.GetString(prefix + "hostname");
        int? hostPort = null;

        // Thunderbird itself splits a "host:port" value with exactly one colon (nsMsgIncomingServer::GetHostname).
        if (host is not null && host.Count(c => c == ':') == 1)
        {
            var colon = host.IndexOf(':', StringComparison.Ordinal);
            if (int.TryParse(host.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort))
            {
                hostPort = parsedPort;
            }

            host = host[..colon];
        }

        // socketType (nsMsgSocketType): 0 plain, 2 alwaysSTARTTLS, 3 SSL/TLS; default 0 (mailnews.js).
        var socketType = prefs.GetInt(prefix + "socketType") ?? 0;
        TransportSecurity security;
        var upgraded = false;
        switch (socketType)
        {
            case 3:
                security = TransportSecurity.ImplicitTls;
                break;
            case 2:
                security = TransportSecurity.StartTlsRequired;
                break;
            default:
                // Plaintext (0), the removed "STARTTLS if available" (1) and unknown values: never plaintext.
                security = TransportSecurity.StartTlsRequired;
                upgraded = true;
                break;
        }

        var port = prefs.GetInt(prefix + "port") ?? hostPort ?? -1;
        if (port == -1)
        {
            port = ImportAccountBuilder.DefaultPort(protocol, security);
        }

        if (upgraded && port == ImportAccountBuilder.DefaultPort(protocol, TransportSecurity.ImplicitTls))
        {
            security = TransportSecurity.ImplicitTls;
        }

        // authMethod (nsMsgAuthMethod): 3 cleartext password, 4 encrypted password, 10 OAuth2; default 3 (mailnews.js).
        var authMethod = prefs.GetInt(prefix + "authMethod") ?? 3;
        var usesOAuth = authMethod == 10;
        if (authMethod is not (3 or 4 or 10))
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountAuthMethodUnsupported, authMethod.ToString(CultureInfo.InvariantCulture)));
            needsReview = true;
        }

        string? email = null;
        var identities = prefs.GetString($"mail.account.{accountKey}.identities");
        var firstIdentity = identities?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (firstIdentity is not null && IsPrefKey(firstIdentity))
        {
            email = prefs.GetString($"mail.identity.{firstIdentity}.useremail");
        }

        var interval = TimeSpan.FromMinutes(prefs.GetInt(prefix + "check_time") ?? 10);
        interval = ImportAccountBuilder.ClampPollInterval(interval, notices);
        if (prefs.GetBool(prefix + "check_new_mail") == false)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountAutoCheckDisabled));
        }

        if (protocol == MailProtocol.Imap && prefs.GetBool(prefix + "check_all_folders_for_new") == true)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountAllFoldersCheckNotMapped));
        }

        if (protocol == MailProtocol.Pop3 && !string.IsNullOrEmpty(prefs.GetString(prefix + "deferred_to_account")))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountDeferredToOtherAccount));
        }

        if (isDefault)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountIsDefault));
        }

        return new ImportedServerAccount
        {
            ItemId = serverKey,
            SourceName = ImportAccountBuilder.CleanText(name) ?? serverKey,
            Protocol = protocol,
            Host = host,
            Port = port,
            Security = security,
            SecurityUpgraded = upgraded,
            UserName = prefs.GetString(prefix + "userName"),
            EmailAddress = email,
            PollInterval = interval,
            SourceUsesOAuth = usesOAuth,
            SourceHadSavedPassword = null,
            Notices = notices,
            NeedsReview = needsReview,
        };
    }

    /// <summary>Account, server and identity keys are short ASCII identifiers ("account1", "server2", "id1").</summary>
    private static bool IsPrefKey(string key) =>
        key.Length is > 0 and <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    [LoggerMessage(EventId = 7011, Level = LogLevel.Information, Message = "Thunderbird import read: {AccountCount} accounts, {UnsupportedCount} unsupported items, {ErrorCount} skipped prefs statements")]
    private static partial void LogRead(ILogger logger, int accountCount, int unsupportedCount, int errorCount);

    [LoggerMessage(EventId = 7012, Level = LogLevel.Warning, Message = "Thunderbird discovery could not read the profile list ({Code})")]
    private static partial void LogDiscoveryFailed(ILogger logger, string code);
}
