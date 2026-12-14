using System.Globalization;
using System.Net;
using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Import;

namespace MailMonitor.Infrastructure.Import;

/// <summary>Source-independent facts about one imported IMAP/POP3 account, before provider binding.</summary>
internal sealed record ImportedServerAccount
{
    public required string ItemId { get; init; }

    public required string SourceName { get; init; }

    public required MailProtocol Protocol { get; init; }

    /// <summary>Raw host from the source (validated by the builder).</summary>
    public required string? Host { get; init; }

    public required int Port { get; init; }

    public required TransportSecurity Security { get; init; }

    /// <summary>The source used a plaintext connection that the builder upgraded to TLS.</summary>
    public bool SecurityUpgraded { get; init; }

    public string? UserName { get; init; }

    public string? EmailAddress { get; init; }

    public bool IsEnabled { get; init; } = true;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Account colour from the source (PopMan <c>CustomColor</c> when <c>UseCustomColor</c> is set); null when the source
    /// has none. Anything that is not <c>#RRGGBB</c> is dropped by <see cref="ImportAccountBuilder.Build"/>.
    /// </summary>
    public string? Color { get; init; }

    public IReadOnlyList<string> MonitoredFolders { get; init; } = [];

    /// <summary>Per-account sound: null = global default, empty = silent.</summary>
    public string? SoundName { get; init; }

    /// <summary>The source used OAuth 2.0 for this account.</summary>
    public bool SourceUsesOAuth { get; init; }

    public bool? SourceHadSavedPassword { get; init; }

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    /// <summary>Forces <see cref="ImportItemStatus.NeedsReview"/> (missing keys, case mismatches, ...).</summary>
    public bool NeedsReview { get; init; }
}

/// <summary>
/// Turns <see cref="ImportedServerAccount"/> into an <see cref="ImportedAccountDraft"/>: validates host and port,
/// binds Microsoft and Google hosts to the application's OAuth registrations (fresh sign-in, never reused tokens;
/// Gmail through the Gmail API per ADR 0007), and leaves every other account as "password required". Plaintext is never
/// produced: <see cref="TransportSecurity"/> has no plaintext value.
/// </summary>
internal sealed class ImportAccountBuilder
{
    internal const string MicrosoftRegistrationId = "microsoft";
    internal const string GoogleRegistrationId = "google";
    internal const string MicrosoftHost = "outlook.office365.com";
    internal const string GmailImapHost = "imap.gmail.com";
    internal const string GmailPop3Host = "pop.gmail.com";

    private static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(24);

    /// <summary>Host suffixes of Microsoft consumer and Microsoft 365 mail servers (popman.md §4.1).</summary>
    private static readonly string[] MicrosoftHostSuffixes = ["office365.com", "outlook.com", "hotmail.com", "live.com"];

    /// <summary>Host suffixes of Gmail servers (PopMan itself tested for ".gmail." in the server name).</summary>
    private static readonly string[] GoogleHostSuffixes = ["gmail.com", "googlemail.com"];

    private static readonly string[] OutlookConsumerDomains = ["outlook.com", "hotmail.com", "live.com", "msn.com"];

    private readonly IProviderPresetCatalog? _presets;
    private readonly IOAuthProviderRegistry? _oauthRegistry;

    public ImportAccountBuilder(IProviderPresetCatalog? presets, IOAuthProviderRegistry? oauthRegistry)
    {
        _presets = presets;
        _oauthRegistry = oauthRegistry;
    }

    /// <summary>Default port of a protocol and security combination.</summary>
    public static int DefaultPort(MailProtocol protocol, TransportSecurity security) => (protocol, security) switch
    {
        (MailProtocol.Imap, TransportSecurity.ImplicitTls) => 993,
        (MailProtocol.Imap, _) => 143,
        (MailProtocol.Pop3, TransportSecurity.ImplicitTls) => 995,
        _ => 110,
    };

    /// <summary>
    /// Removes control and bidirectional formatting characters, trims and bounds a display text from an import file.
    /// Returns null when nothing printable remains.
    /// </summary>
    public static string? CleanText(string? value, int maxLength = 200)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value)
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                continue;
            }

            builder.Append(c);
            if (builder.Length >= maxLength)
            {
                break;
            }
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>True when <paramref name="value"/> is a syntactically valid e-mail address.</summary>
    public static string? AsEmailAddress(string? value) =>
        EmailAddressNormalizer.TryNormalize(value, out var address) ? address.Address : null;

    /// <summary>Clamps a poll interval to the supported range; reports a notice when it changed.</summary>
    public static TimeSpan ClampPollInterval(TimeSpan interval, List<ImportNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(notices);
        if (interval < AccountSettings.MinimumPollInterval)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPollIntervalClamped, AccountSettings.MinimumPollInterval.TotalMinutes.ToString(CultureInfo.InvariantCulture)));
            return AccountSettings.MinimumPollInterval;
        }

        if (interval > MaxPollInterval)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPollIntervalClamped, MaxPollInterval.TotalMinutes.ToString(CultureInfo.InvariantCulture)));
            return MaxPollInterval;
        }

        return interval;
    }

    /// <summary>Builds the draft, or returns an unsupported item when the account cannot be imported.</summary>
    public (ImportedAccountDraft? Draft, ImportUnsupportedItem? Unsupported) Build(ImportedServerAccount source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var notices = new List<ImportNotice>(source.Notices);
        var needsReview = source.NeedsReview;

        if (!TryValidateHost(source.Host, notices, out var host))
        {
            return (null, Unsupported(source, notices, ImportNoticeCodes.AccountHostInvalid));
        }

        var userName = CleanText(source.UserName, ImportLimits.MaxFieldChars);
        var email = AsEmailAddress(source.EmailAddress) ?? AsEmailAddress(userName);
        var displayName = CleanText(source.SourceName) ?? email ?? host;

        var port = source.Port;
        if (port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountPortInvalid, port.ToString(CultureInfo.InvariantCulture)));
            port = DefaultPort(source.Protocol, source.Security);
            needsReview = true;
        }

        var baseSettings = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = displayName,
            Protocol = source.Protocol,
            EmailAddress = email,
            UserName = userName,
            Server = new ServerEndpoint(host, port, source.Security),
            AccessMode = AccessMode.ReadOnly,
            IsEnabled = source.IsEnabled,
            MonitoredFolders = source.MonitoredFolders,
            PollInterval = source.PollInterval,
            Notifications = new AccountNotificationSettings { SoundName = source.SoundName },
            // A source colour wins. Without one the draft keeps no colour, so the apply step can choose a palette colour
            // that existing and other imported accounts do not use yet (AccountColorPalette.NextColor).
            Color = AccountColorPalette.Normalize(source.Color),
        };

        if (!source.IsEnabled)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountDisabledInSource));
        }

        if (IsHostIn(host, MicrosoftHostSuffixes) || (_presets?.IsOAuthOnlyHost(host) ?? false))
        {
            return (BuildMicrosoft(source, baseSettings, notices, needsReview), null);
        }

        if (IsHostIn(host, GoogleHostSuffixes))
        {
            return (BuildGoogle(source, baseSettings, notices, needsReview), null);
        }

        return (BuildGeneric(source, baseSettings, notices, needsReview), null);
    }

    private static ImportUnsupportedItem Unsupported(ImportedServerAccount source, List<ImportNotice> notices, string code) =>
        new()
        {
            Category = "account",
            Name = CleanText(source.SourceName) ?? source.ItemId,
            Reason = notices.LastOrDefault(n => n.Code == code) ?? ImportNotice.Error(code),
        };

    private static bool TryValidateHost(string? rawHost, List<ImportNotice> notices, out string host)
    {
        host = string.Empty;
        var trimmed = rawHost?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > ImportLimits.MaxFieldChars)
        {
            notices.Add(ImportNotice.Error(ImportNoticeCodes.AccountHostInvalid));
            return false;
        }

        if (EmailAddressNormalizer.TryNormalizeHostName(trimmed, out var normalized))
        {
            host = normalized;
            return true;
        }

        // IP literals are valid servers, but certificate validation then needs the IP in the certificate.
        var literal = trimmed.StartsWith('[') && trimmed.EndsWith(']') ? trimmed[1..^1] : trimmed;
        if (IPAddress.TryParse(literal, out var address) && !literal.Contains('%', StringComparison.Ordinal))
        {
            host = address.ToString();
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountHostIpLiteral));
            return true;
        }

        notices.Add(ImportNotice.Error(ImportNoticeCodes.AccountHostInvalid));
        return false;
    }

    private static bool IsHostIn(string host, string[] suffixes) =>
        suffixes.Any(suffix => EmailAddressNormalizer.IsSameOrSubdomain(host, suffix));

    private static ImportItemStatus StatusFor(bool needsReview) => needsReview ? ImportItemStatus.NeedsReview : ImportItemStatus.Ready;

    private ImportedAccountDraft BuildGeneric(ImportedServerAccount source, AccountSettings settings, List<ImportNotice> notices, bool needsReview)
    {
        var preset = FindPreset(settings.Server!.Host, settings.Protocol);
        settings = settings with
        {
            // Providers that reject the normal password (preset RequiresAppPassword) get an app password instead.
            Authentication = new AuthenticationSettings
            {
                Kind = preset?.RequiresAppPassword == true ? AuthenticationKind.AppPassword : AuthenticationKind.Password,
            },
            PresetId = preset?.Id,
        };

        if (source.SourceUsesOAuth)
        {
            // OAuth for a provider without an application registration: the user needs an app password instead.
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountOAuthProviderUnsupported));
            needsReview = true;
        }

        if (string.IsNullOrEmpty(settings.UserName))
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountUserNameMissing));
            needsReview = true;
        }

        notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountPasswordRequired));

        AccountSettings? alternative = null;
        if (source.SecurityUpgraded)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSecurityUpgraded));
            if (settings.Server.Security == TransportSecurity.StartTlsRequired)
            {
                var implicitPort = DefaultPort(settings.Protocol, TransportSecurity.ImplicitTls);
                alternative = settings with { Server = new ServerEndpoint(settings.Server.Host, implicitPort, TransportSecurity.ImplicitTls) };
                notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountImplicitTlsAvailable, implicitPort.ToString(CultureInfo.InvariantCulture)));
            }
        }

        return new ImportedAccountDraft
        {
            ItemId = source.ItemId,
            SourceName = CleanText(source.SourceName) ?? source.ItemId,
            Settings = settings,
            Alternative = alternative,
            Status = StatusFor(needsReview),
            RequiresPassword = true,
            SourceHadSavedPassword = source.SourceHadSavedPassword,
            SecurityUpgraded = source.SecurityUpgraded,
            Notices = WithPasswordNotice(notices, source.SourceHadSavedPassword),
        };
    }

    private ImportedAccountDraft BuildMicrosoft(ImportedServerAccount source, AccountSettings settings, List<ImportNotice> notices, bool needsReview)
    {
        var email = settings.EmailAddress;
        var domain = email?[(email.LastIndexOf('@') + 1)..];
        var presetId = domain is not null && OutlookConsumerDomains.Contains(domain, StringComparer.Ordinal) ? "outlook-com" : "microsoft-365";
        var endpoint = PresetEndpoint(presetId, settings.Protocol)
            ?? new ServerEndpoint(MicrosoftHost, DefaultPort(settings.Protocol, TransportSecurity.ImplicitTls), TransportSecurity.ImplicitTls);

        // Microsoft accepts only OAuth on IMAP/POP: never a password (docs/authentication/overview.md §2.1).
        settings = settings with
        {
            PresetId = presetId,
            Server = endpoint,
            UserName = settings.UserName ?? email,
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = MicrosoftRegistrationId, Mode = OAuthConfigurationMode.Standard },
            },
        };

        notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountMicrosoftOAuth));
        notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSignInRequired));
        if (source.SecurityUpgraded)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSecurityUpgraded));
        }

        needsReview |= CheckRegistration(MicrosoftRegistrationId, notices);
        return new ImportedAccountDraft
        {
            ItemId = source.ItemId,
            SourceName = CleanText(source.SourceName) ?? source.ItemId,
            Settings = settings,
            Status = StatusFor(needsReview),
            RequiresSignIn = true,
            SourceHadSavedPassword = source.SourceHadSavedPassword,
            SecurityUpgraded = source.SecurityUpgraded,
            Notices = WithPasswordNotice(notices, source.SourceHadSavedPassword),
        };
    }

    private ImportedAccountDraft BuildGoogle(ImportedServerAccount source, AccountSettings settings, List<ImportNotice> notices, bool needsReview)
    {
        var email = settings.EmailAddress;
        var domain = email?[(email.LastIndexOf('@') + 1)..];
        var presetId = domain is "gmail.com" or "googlemail.com" ? "gmail" : "google-workspace";

        // Fallback: the source protocol on Google's documented TLS endpoint with an app password (ADR 0007 item 5).
        var fallbackEndpoint = PresetEndpoint(presetId, settings.Protocol)
            ?? new ServerEndpoint(
                settings.Protocol == MailProtocol.Imap ? GmailImapHost : GmailPop3Host,
                DefaultPort(settings.Protocol, TransportSecurity.ImplicitTls),
                TransportSecurity.ImplicitTls);
        var appPasswordSettings = settings with
        {
            PresetId = presetId,
            Server = fallbackEndpoint,
            UserName = settings.UserName ?? email,
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.AppPassword },
        };

        if (email is null)
        {
            // The Gmail API account needs the address; without it only the app-password variant is possible.
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountPasswordRequired));
            return new ImportedAccountDraft
            {
                ItemId = source.ItemId,
                SourceName = CleanText(source.SourceName) ?? source.ItemId,
                Settings = appPasswordSettings,
                Status = ImportItemStatus.NeedsReview,
                RequiresPassword = true,
                SourceHadSavedPassword = source.SourceHadSavedPassword,
                SecurityUpgraded = source.SecurityUpgraded,
                Notices = WithPasswordNotice(notices, source.SourceHadSavedPassword),
            };
        }

        // ADR 0007: standard mode uses the Gmail API with the application's own registration and fresh consent.
        var apiSettings = settings with
        {
            Protocol = MailProtocol.GmailApi,
            PresetId = presetId,
            Server = null,
            UserName = null,
            MonitoredFolders = [],
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = GoogleRegistrationId, Mode = OAuthConfigurationMode.Standard },
            },
        };

        notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountGoogleGmailApi));
        notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSignInRequired));
        if (source.SecurityUpgraded)
        {
            notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountSecurityUpgraded));
        }

        needsReview |= CheckRegistration(GoogleRegistrationId, notices);
        return new ImportedAccountDraft
        {
            ItemId = source.ItemId,
            SourceName = CleanText(source.SourceName) ?? source.ItemId,
            Settings = apiSettings,
            Alternative = appPasswordSettings,
            Status = StatusFor(needsReview),
            RequiresSignIn = true,
            SourceHadSavedPassword = source.SourceHadSavedPassword,
            SecurityUpgraded = source.SecurityUpgraded,
            Notices = WithPasswordNotice(notices, source.SourceHadSavedPassword),
        };
    }

    private static List<ImportNotice> WithPasswordNotice(List<ImportNotice> notices, bool? hadPassword)
    {
        if (hadPassword == true)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.AccountPasswordWasSaved));
        }

        return notices;
    }

    /// <summary>Returns true (needs review) when the registry is known and lacks the registration.</summary>
    private bool CheckRegistration(string registrationId, List<ImportNotice> notices)
    {
        if (_oauthRegistry is null || _oauthRegistry.Find(registrationId) is not null)
        {
            return false;
        }

        notices.Add(ImportNotice.Warning(ImportNoticeCodes.AccountOAuthRegistrationUnavailable, registrationId));
        return true;
    }

    private ServerEndpoint? PresetEndpoint(string presetId, MailProtocol protocol)
    {
        var preset = _presets?.Find(presetId);
        return preset?.IncomingServers.FirstOrDefault(s => s.Protocol == protocol)?.Endpoint;
    }

    private ProviderPreset? FindPreset(string host, MailProtocol protocol) =>
        _presets?.Presets.FirstOrDefault(p => p.IsVerified && p.IncomingServers.Any(s =>
            s.Protocol == protocol && string.Equals(s.Endpoint.Host, host, StringComparison.OrdinalIgnoreCase)));
}
