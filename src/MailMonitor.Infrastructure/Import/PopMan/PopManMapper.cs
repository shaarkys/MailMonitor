using System.Globalization;
using System.Text.RegularExpressions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>Global PopMan values that influence the per-account mapping.</summary>
internal sealed record PopManGlobals(TimeSpan DefaultInterval, bool CustomIntervalsAllowed, bool SoundEnabled, bool BlackListMarksOnly, string RulesFileName);

/// <summary>Maps PopMan's settings tree to account drafts and general settings (popman.md §4–§5).</summary>
internal static partial class PopManMapper
{
    private static readonly HashSet<string> KnownTopLevelKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accounts", "Settings", "MainWindow", "MsgWindow", "View",
    };

    private static readonly HashSet<string> KnownAccountKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Protocol", "Server", "Port", "User", "Pass", "Active", "UseCustomColor", "CustomColor", "TrayColor",
        "TimeOutVal", "RetrieveMode", "Lines", "MaxSizeOfSmallMails", "LinesBigMails", "UseCustomInterval", "CustomInterval",
        "UIDLForDelete", "LimitMessages", "LimitMessagesCount", "TopSupported", "StrictHeaderCheck", "Parameters",
    };

    private static readonly HashSet<string> MappedSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "UpdateInterval", "Notification", "CustomAutoCheck", "SuspendAutoCheck", "SuspendFrom", "SuspendTo", "NotifyCode",
        "SoundNotify", "SoundFile", "NewMailTip", "DetailedTip", "MarkDelete", "MarkBlackListedMail", "RulesFileName",
        "Translation", "LastKW", "CurrPd",
    };

    private static readonly HashSet<string> UnsupportedSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "AutoCheckMinimized", "KeyboardLight", "NewTipDuration", "NotifyProtectedOnly", "EmailClient", "ReplyOption",
        "ReplyParam", "HTMLReply", "EnforceAddress", "QuitOnEmailClient", "ActionLeftClick", "ActionMiddleClick",
        "ActionRightClick", "ActionDoubleClick", "RotateMailNum", "RotationInterval", "SaveFolder", "SaveAs", "FileTemplate",
        "NumMailsInTray", "NumMails", "MarkUnread", "ConfirmDeleteMain", "ConfirmDeleteMsg", "StartCheckDelay",
        "CheckMailOnStartup", "ShowMainWnd", "RulesLoggingEnabled", "RulesMaxLogSize",
    };

    private static readonly HashSet<string> ObsoleteSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "DUN", "BallonTip", "HighColorTray", "AdvancedTrayInfo", "DoubleClickDelay", "LoggingEnabled", "MaxLogSize",
        "CompactLogging", "CheckForUpdates", "LastUpdateCheck", "LatestVersion", "LatestBetaVersion", "ShowMarkDeleteInfo",
        "ShowEmptyTrashWarning", "LastRulesDestList", "Theme",
    };

    /// <summary>PopMan <c>Translation</c> file stems with a MailMonitor UI culture.</summary>
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["English"] = "en",
        ["Czech"] = "cs",
    };

    public static (ImportedGeneralSettings General, PopManGlobals Globals) MapGeneral(PopManSettings? settings, List<ImportNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(notices);
        if (settings is null)
        {
            return (new ImportedGeneralSettings(), new PopManGlobals(TimeSpan.FromMinutes(10), true, true, false, "Rules.txt"));
        }

        foreach (var key in settings.Root.Children)
        {
            if (!KnownTopLevelKeys.Contains(key.Name))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceUnknownSection, ImportAccountBuilder.CleanText(key.Name, 64)));
            }
        }

        var node = settings.GetKey("Settings");
        var reader = new PopManKeyReader(node, settings.ValueNamesCaseSensitive);
        var general = new List<ImportNotice>();

        foreach (var value in node?.Values ?? [])
        {
            if (UnsupportedSettingKeys.Contains(value.Name))
            {
                general.Add(ImportNotice.Info(ImportNoticeCodes.SettingNotSupported, value.Name));
            }
            else if (ObsoleteSettingKeys.Contains(value.Name))
            {
                general.Add(ImportNotice.Info(ImportNoticeCodes.SettingObsolete, value.Name));
            }
            else if (!MappedSettingKeys.Contains(value.Name))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceUnknownKey, "Settings\\" + ImportAccountBuilder.CleanText(value.Name, 64)));
            }
        }

        var interval = reader.GetUInt("UpdateInterval") ?? 10;
        if (interval is < 1 or > 1440)
        {
            general.Add(ImportNotice.Warning(ImportNoticeCodes.SettingValueOutOfRange, "UpdateInterval"));
            interval = 10;
        }

        if (reader.GetBool("Notification") == false)
        {
            general.Add(ImportNotice.Warning(ImportNoticeCodes.SettingAutoCheckDisabled));
        }

        if (reader.Find("NotifyCode") is not null && reader.GetUInt("NotifyCode") != 3)
        {
            general.Add(ImportNotice.Info(ImportNoticeCodes.SettingNotifyPolicyDiffers));
        }

        if (!string.IsNullOrEmpty(reader.GetString("SoundFile")))
        {
            general.Add(ImportNotice.Info(ImportNoticeCodes.SettingSoundFileNotImported));
        }

        if (reader.GetBool("MarkDelete") == false)
        {
            general.Add(ImportNotice.Info(ImportNoticeCodes.SettingDeleteAlwaysSafe));
        }

        if (reader.GetBool("LastKW") == true || !string.IsNullOrEmpty(reader.Find("CurrPd")?.Text))
        {
            // Presence only; the obfuscated value is never decoded (popman.md §8).
            general.Add(ImportNotice.Warning(ImportNoticeCodes.SettingStartupPasswordPresent));
        }

        TimeOnly? dndFrom = null;
        TimeOnly? dndUntil = null;
        if (reader.GetBool("SuspendAutoCheck") == true)
        {
            var from = reader.GetUInt("SuspendFrom") ?? 72000;
            var to = reader.GetUInt("SuspendTo") ?? 28800;
            if (from is >= 0 and < 86400 && to is >= 0 and < 86400)
            {
                dndFrom = TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(from));
                dndUntil = TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(to));
            }
            else
            {
                general.Add(ImportNotice.Warning(ImportNoticeCodes.SettingValueOutOfRange, "SuspendFrom"));
            }
        }

        string? language = null;
        var translation = reader.GetString("Translation");
        if (!string.IsNullOrWhiteSpace(translation))
        {
            var stem = Path.GetFileNameWithoutExtension(translation.Trim());
            if (Languages.TryGetValue(stem, out var culture))
            {
                language = culture;
            }
            else
            {
                general.Add(ImportNotice.Info(ImportNoticeCodes.SettingLanguageUnsupported, ImportAccountBuilder.CleanText(stem, 40)));
            }
        }

        var window = new PopManKeyReader(settings.GetKey("MainWindow"), settings.ValueNamesCaseSensitive);
        if (settings.GetKey("MainWindow") is not null || settings.GetKey("MsgWindow") is not null || settings.GetKey("View") is not null)
        {
            general.Add(ImportNotice.Info(ImportNoticeCodes.SettingLayoutNotImported));
        }

        var newMailTip = reader.GetBool("NewMailTip");
        var detailedTip = reader.GetBool("DetailedTip");
        var result = new ImportedGeneralSettings
        {
            NotificationsEnabled = newMailTip,
            HideNotificationDetails = detailedTip is { } detailed ? !detailed : null,
            DoNotDisturbFrom = dndFrom,
            DoNotDisturbUntil = dndUntil,
            CloseToTray = window.GetBool("XHide"),
            MinimizeToTray = window.GetBool("MinHide"),
            Language = language,
            Notices = general,
        };

        var globals = new PopManGlobals(
            TimeSpan.FromMinutes(interval),
            reader.GetBool("CustomAutoCheck") ?? true,
            reader.GetBool("SoundNotify") ?? true,
            reader.GetBool("MarkBlackListedMail") ?? false,
            reader.GetString("RulesFileName") is { Length: > 0 } rulesFile ? rulesFile : "Rules.txt");
        AddCaseMismatches(reader, "Settings", notices);
        AddCaseMismatches(window, "MainWindow", notices);
        return (result, globals);
    }

    public static List<ImportedServerAccount> MapAccounts(
        PopManSettings settings,
        PopManGlobals globals,
        List<ImportNotice> notices,
        List<ImportUnsupportedItem> unsupported)
    {
        var result = new List<ImportedServerAccount>();
        var accountsKey = settings.GetKey("Accounts");
        if (accountsKey is null)
        {
            return result;
        }

        var numbered = new SortedDictionary<long, PopManKey>();
        foreach (var child in accountsKey.Children)
        {
            var match = AccountKeyName().Match(child.Name);
            if (!match.Success || !long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceUnknownSection, "Accounts\\" + ImportAccountBuilder.CleanText(child.Name, 64)));
                continue;
            }

            if (!numbered.TryAdd(number, child))
            {
                // PopMan reads the first of duplicate sections; later ones are ignored.
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountDuplicateInSource, "Acc" + number.ToString(CultureInfo.InvariantCulture)));
            }
        }

        var count = numbered.Count;
        var expected = 1L;
        foreach (var (number, key) in numbered)
        {
            if (result.Count >= ImportLimits.MaxAccounts)
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "accounts"));
                break;
            }

            var gap = number != expected;
            expected = number + 1;
            var mapped = MapAccount(key, "Acc" + number.ToString(CultureInfo.InvariantCulture), settings.ValueNamesCaseSensitive, globals, notices, unsupported);
            if (mapped is null)
            {
                continue;
            }

            if (gap || number > count)
            {
                // PopMan loads Acc1..AccN (N = number of subkeys) and silently ignores accounts beyond a gap.
                mapped = mapped with
                {
                    NeedsReview = true,
                    Notices = [.. mapped.Notices, ImportNotice.Warning(ImportNoticeCodes.AccountNumberingGap, mapped.ItemId)],
                };
            }

            result.Add(mapped);
        }

        return result;
    }

    private static ImportedServerAccount? MapAccount(
        PopManKey key,
        string itemId,
        bool caseSensitive,
        PopManGlobals globals,
        List<ImportNotice> fileNotices,
        List<ImportUnsupportedItem> unsupported)
    {
        var reader = new PopManKeyReader(key, caseSensitive);
        var notices = new List<ImportNotice>();
        var needsReview = false;

        foreach (var required in new[] { "Name", "User", "Server", "Port", "Pass" })
        {
            if (!reader.Has(required))
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountMissingRequiredKey, required));
                needsReview = true;
            }
        }

        foreach (var value in key.Values)
        {
            if (!KnownAccountKeys.Contains(value.Name))
            {
                fileNotices.Add(ImportNotice.Info(ImportNoticeCodes.SourceUnknownKey, "Accounts\\" + itemId + "\\" + ImportAccountBuilder.CleanText(value.Name, 64)));
            }
        }

        var name = reader.GetString("Name");
        var sourceName = ImportAccountBuilder.CleanText(name) ?? itemId;
        foreach (var textKey in new[] { "Name", "Server", "User", "Parameters" })
        {
            var text = reader.GetString(textKey);
            if (text is not null && (text.Contains("§r", StringComparison.Ordinal) || text.Contains("§n", StringComparison.Ordinal)))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.SourcePossiblyDoubleEscaped, textKey));
            }
        }

        var protocolValue = reader.GetString("Protocol");
        var protocol = MapProtocol(protocolValue, notices);
        if (protocol is null)
        {
            unsupported.Add(new ImportUnsupportedItem
            {
                Category = "account",
                Name = sourceName,
                Reason = ImportNotice.Error(ImportNoticeCodes.AccountProtocolUnsupported, ImportAccountBuilder.CleanText(protocolValue, 64)),
            });
            return null;
        }

        var (mailProtocol, security, upgraded, defaultPort, protocolNeedsReview) = protocol.Value;
        needsReview |= protocolNeedsReview;

        var port = defaultPort;
        if (reader.GetUInt("Port") is { } configuredPort)
        {
            if (configuredPort is >= ServerEndpoint.MinPort and <= ServerEndpoint.MaxPort)
            {
                port = (int)configuredPort;
            }
            else
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountPortInvalid, configuredPort.ToString(CultureInfo.InvariantCulture)));
                needsReview = true;
            }
        }

        // A "plaintext" protocol configured on the implicit-TLS port can only have worked with TLS.
        if (security == TransportSecurity.StartTlsRequired && upgraded && port == ImportAccountBuilder.DefaultPort(mailProtocol, TransportSecurity.ImplicitTls))
        {
            security = TransportSecurity.ImplicitTls;
        }

        var interval = globals.DefaultInterval;
        if (globals.CustomIntervalsAllowed && reader.GetBool("UseCustomInterval") == true)
        {
            interval = TimeSpan.FromMinutes(reader.GetUInt("CustomInterval") ?? 10);
        }

        interval = ImportAccountBuilder.ClampPollInterval(interval, notices);

        string? color = null;
        if (reader.GetBool("UseCustomColor") == true && reader.GetUInt("CustomColor") is { } colorRef)
        {
            // COLORREF is 0x00BBGGRR.
            var r = colorRef & 0xFF;
            var g = (colorRef >> 8) & 0xFF;
            var b = (colorRef >> 16) & 0xFF;
            color = string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
        }

        if (reader.Has("RetrieveMode") || reader.Has("Lines") || reader.Has("MaxSizeOfSmallMails") || reader.Has("LinesBigMails"))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountRetrievalPolicyNotMapped));
        }

        if (reader.Has("TimeOutVal"))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountTimeoutNotMapped));
        }

        if (reader.GetBool("LimitMessages") == true)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountMessageLimitNotMapped));
        }

        if (reader.GetBool("UIDLForDelete") == false)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountUidlSettingIgnored));
        }

        var folders = MapParameters(reader.GetString("Parameters"), mailProtocol, notices);

        // The password is never decoded: only "was a password saved" (non-empty) is recorded (popman.md §8).
        var pass = reader.Find("Pass");
        var hadPassword = pass is not null ? !string.IsNullOrEmpty(pass.Text) || pass.Dword is not null : (bool?)null;

        AddCaseMismatches(reader, "Accounts\\" + itemId, fileNotices);

        return new ImportedServerAccount
        {
            ItemId = itemId,
            SourceName = sourceName,
            Protocol = mailProtocol,
            Host = reader.GetString("Server"),
            Port = port,
            Security = security,
            SecurityUpgraded = upgraded,
            UserName = reader.GetString("User"),
            IsEnabled = reader.GetBool("Active") ?? true,
            PollInterval = interval,
            Color = color,
            MonitoredFolders = folders,
            SoundName = globals.SoundEnabled ? null : string.Empty,
            SourceHadSavedPassword = hadPassword,
            Notices = notices,
            NeedsReview = needsReview,
        };
    }

    /// <summary>
    /// Protocol and security mapping of popman.md §4.1. Core names match ordinally; plugin names case-insensitively.
    /// Returns null for unsupported protocols.
    /// </summary>
    internal static (MailProtocol Protocol, TransportSecurity Security, bool Upgraded, int DefaultPort, bool NeedsReview)? MapProtocol(
        string? value,
        List<ImportNotice> notices)
    {
        var protocol = value ?? "POP3";
        switch (protocol)
        {
            case "POP3":
                return (MailProtocol.Pop3, TransportSecurity.StartTlsRequired, true, 110, false);
            case "POP3 TLS":
                return (MailProtocol.Pop3, TransportSecurity.ImplicitTls, false, 995, false);
        }

        if (protocol.Equals("POP3", StringComparison.OrdinalIgnoreCase) || protocol.Equals("POP3 TLS", StringComparison.OrdinalIgnoreCase))
        {
            // PopMan would not have loaded this as written; offer the closest protocol for review.
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountProtocolCaseMismatch, ImportAccountBuilder.CleanText(protocol, 32)));
            return protocol.Equals("POP3", StringComparison.OrdinalIgnoreCase)
                ? (MailProtocol.Pop3, TransportSecurity.StartTlsRequired, true, 110, true)
                : (MailProtocol.Pop3, TransportSecurity.ImplicitTls, false, 995, true);
        }

        if (protocol.Equals("POP3 SSL", StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPluginProtocol, "POP3 SSL"));
            return (MailProtocol.Pop3, TransportSecurity.ImplicitTls, false, 995, false);
        }

        if (protocol.Equals("POP3 APOP", StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountApopNotSupported));
            return (MailProtocol.Pop3, TransportSecurity.StartTlsRequired, true, 110, false);
        }

        if (protocol.Equals("POP3 SSL+APOP", StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountApopNotSupported));
            return (MailProtocol.Pop3, TransportSecurity.ImplicitTls, false, 995, false);
        }

        if (protocol.Equals("IMAP4rev1", StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPluginProtocol, "IMAP4rev1"));
            return (MailProtocol.Imap, TransportSecurity.StartTlsRequired, true, 143, false);
        }

        if (protocol.Equals("IMAP4rev1 (SSL)", StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPluginProtocol, "IMAP4rev1 (SSL)"));
            return (MailProtocol.Imap, TransportSecurity.ImplicitTls, false, 993, false);
        }

        return null;
    }

    /// <summary>IMAP plugin <c>Parameters</c>: <c>name = "value"</c> pairs separated by ';' (popman.md §4.3).</summary>
    private static List<string> MapParameters(string? parameters, MailProtocol protocol, List<ImportNotice> notices)
    {
        if (string.IsNullOrWhiteSpace(parameters))
        {
            return [];
        }

        if (protocol != MailProtocol.Imap)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountParameterNotImported, "Parameters"));
            return [];
        }

        var folders = new List<string>();
        foreach (Match match in ParameterPair().Matches(parameters))
        {
            var name = match.Groups["name"].Value;
            var value = match.Groups["value"].Value;
            if (name.Equals("Mailbox", StringComparison.OrdinalIgnoreCase))
            {
                var folder = ImportAccountBuilder.CleanText(value, 255);
                if (folder is not null && !folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
                {
                    folders.Add(folder);
                    notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountFolderFromParameters, folder));
                }
            }
            else if (name.Equals("Expunge", StringComparison.OrdinalIgnoreCase))
            {
                // Never imported as automatic expunge (spec 7.3).
                notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountExpungeNotImported));
            }
            else if (!name.Equals("TLS", StringComparison.OrdinalIgnoreCase))
            {
                notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountParameterNotImported, ImportAccountBuilder.CleanText(name, 40)));
            }
        }

        return folders;
    }

    private static void AddCaseMismatches(PopManKeyReader reader, string path, List<ImportNotice> notices)
    {
        foreach (var name in reader.CaseMismatches)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceValueNameCaseMismatch, path + "\\" + name));
        }
    }

    [GeneratedRegex(@"\AAcc(\d{1,9})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccountKeyName();

    [GeneratedRegex(@"(?<name>[A-Za-z][A-Za-z0-9_]*)\s*=\s*""(?<value>[^""]*)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ParameterPair();
}
