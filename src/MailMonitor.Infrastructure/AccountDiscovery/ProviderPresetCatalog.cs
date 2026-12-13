using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.AccountDiscovery;

/// <summary>
/// Provider presets compiled into the assembly as the embedded resource
/// <c>Resources/provider-presets.json</c> (docs/providers/presets.md). Integrity comes from the
/// signed application binary; there are no remote preset updates in Phase 2. Every entry is
/// validated: hosts must be DNS names inside the provider's code-defined host suffixes (so a
/// tampered bundle cannot redirect credentials), security must be "tls" or "starttls", and
/// "oauth2" requires an OAuth registry identifier. Invalid entries are dropped with a warning.
/// </summary>
public sealed partial class ProviderPresetCatalog : IProviderPresetCatalog
{
    public const int SupportedSchemaVersion = 1;

    internal const string ResourceName = "MailMonitor.Infrastructure.Resources.provider-presets.json";

    private const int MaxPresetBytes = 1024 * 1024;

    /// <summary>
    /// Host suffixes each preset may point at, defined in code (presets.md section 2). A preset whose
    /// identifier is not listed here is rejected.
    /// </summary>
    private static readonly Dictionary<string, string[]> AllowedHostSuffixes = new(StringComparer.Ordinal)
    {
        ["outlook-com"] = ["office365.com"],
        ["microsoft-365"] = ["office365.com"],
        ["gmail"] = ["gmail.com"],
        ["google-workspace"] = ["gmail.com"],
        ["yahoo"] = ["mail.yahoo.com"],
        ["icloud"] = ["mail.me.com"],
        ["gmx"] = ["gmx.net"],
        ["gmx-com"] = ["gmx.com"],
        ["fastmail"] = ["fastmail.com"],
        ["seznam"] = ["seznam.cz"],
    };

    private readonly IReadOnlyList<ProviderPreset> _presets;

    public ProviderPresetCatalog(ILogger<ProviderPresetCatalog> logger)
        : this(OpenEmbeddedResource(), logger)
    {
    }

    internal ProviderPresetCatalog(Stream json, ILogger<ProviderPresetCatalog> logger)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(logger);
        _presets = Load(json, logger);
    }

    public IReadOnlyList<ProviderPreset> Presets => _presets;

    public ProviderPreset? Find(string presetId) =>
        string.IsNullOrWhiteSpace(presetId)
            ? null
            : _presets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));

    public ProviderPreset? FindByDomain(string asciiDomain)
    {
        if (!EmailAddressNormalizer.TryNormalizeHostName(asciiDomain, out var domain))
        {
            return null;
        }

        return _presets.FirstOrDefault(p => p.Domains.Contains(domain, StringComparer.Ordinal));
    }

    public ProviderPreset? FindByMxHost(string mxHost)
    {
        if (!EmailAddressNormalizer.TryNormalizeHostName(mxHost, out var host))
        {
            return null;
        }

        return _presets.FirstOrDefault(p => p.MatchesMxHost(host));
    }

    private static Stream OpenEmbeddedResource() =>
        typeof(ProviderPresetCatalog).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException("The embedded provider preset bundle is missing from the assembly.");

    private static List<ProviderPreset> Load(Stream json, ILogger logger)
    {
        PresetBundleDocument? document;
        using (json)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = json.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaxPresetBytes)
                {
                    throw new InvalidDataException("The provider preset bundle exceeds the size limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            try
            {
                document = JsonSerializer.Deserialize(buffer.ToArray(), PresetJsonContext.Default.PresetBundleDocument);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("The provider preset bundle is not valid JSON.", ex);
            }
        }

        if (document is null || document.SchemaVersion != SupportedSchemaVersion || document.Providers is null)
        {
            throw new InvalidDataException("The provider preset bundle has an unsupported schema version or no providers.");
        }

        var result = new List<ProviderPreset>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.Providers)
        {
            var preset = Materialize(entry, out var reason);
            if (preset is not null && !seenIds.Add(preset.Id))
            {
                (preset, reason) = (null, "duplicate id");
            }

            if (preset is not null && preset.Domains.Any(d => !seenDomains.Add(d)))
            {
                (preset, reason) = (null, "domain already claimed by another preset");
            }

            if (preset is null)
            {
                LogPresetRejected(logger, SafeId(entry.Id), reason ?? "invalid");
                continue;
            }

            result.Add(preset);
        }

        return result;
    }

    private static ProviderPreset? Materialize(PresetEntry entry, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(entry.Id) || !AllowedHostSuffixes.TryGetValue(entry.Id, out var hostSuffixes))
        {
            reason = "unknown preset id";
            return null;
        }

        if (string.IsNullOrWhiteSpace(entry.DisplayName))
        {
            reason = "missing display name";
            return null;
        }

        var domains = new List<string>();
        foreach (var raw in entry.Domains ?? [])
        {
            if (!EmailAddressNormalizer.TryNormalizeHostName(raw, out var domain))
            {
                reason = "invalid domain";
                return null;
            }

            domains.Add(domain);
        }

        var mxSuffixes = new List<string>();
        foreach (var raw in entry.MxSuffixes ?? [])
        {
            var leadingDot = raw?.StartsWith('.') == true;
            if (!EmailAddressNormalizer.TryNormalizeHostName(leadingDot ? raw![1..] : raw, out var suffix))
            {
                reason = "invalid MX suffix";
                return null;
            }

            mxSuffixes.Add(leadingDot ? "." + suffix : suffix);
        }

        if (domains.Count == 0 && mxSuffixes.Count == 0)
        {
            reason = "preset has neither domains nor MX suffixes";
            return null;
        }

        var oauthId = string.IsNullOrWhiteSpace(entry.OAuthRegistrationId) ? null : entry.OAuthRegistrationId.Trim();
        var servers = new List<PresetIncomingServer>();
        foreach (var incoming in entry.Incoming ?? [])
        {
            var server = MaterializeServer(incoming, hostSuffixes, oauthId, out reason);
            if (server is null)
            {
                return null;
            }

            servers.Add(server);
        }

        if (servers.Count == 0)
        {
            reason = "no incoming servers";
            return null;
        }

        if (!DateOnly.TryParseExact(entry.VerifiedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var verifiedOn))
        {
            reason = "invalid verifiedOn";
            return null;
        }

        var sources = (entry.Sources ?? []).Where(IsHttpsUrl).ToList();
        if (sources.Count == 0 || sources.Count != (entry.Sources?.Count ?? 0))
        {
            reason = "sources must be https URLs";
            return null;
        }

        if (entry.HelpUrl is not null && !IsHttpsUrl(entry.HelpUrl))
        {
            reason = "helpUrl must be an https URL";
            return null;
        }

        var notes = entry.Notes ?? [];
        if (notes.Any(n => !DiscoveryNoteKeys.All.Contains(n)))
        {
            reason = "unknown note key";
            return null;
        }

        return new ProviderPreset
        {
            Id = entry.Id,
            DisplayName = entry.DisplayName.Trim(),
            Domains = domains,
            MxSuffixes = mxSuffixes,
            IncomingServers = [.. servers.OrderByDescending(s => s.IsDefault)],
            OAuthRegistrationId = oauthId,
            RequiresAppPassword = entry.RequiresAppPassword,
            HelpUrl = entry.HelpUrl,
            Notes = [.. notes],
            VerifiedOn = verifiedOn,
            SourceUrls = sources,
            IsVerified = entry.Verified,
        };
    }

    private static PresetIncomingServer? MaterializeServer(PresetServerEntry incoming, string[] hostSuffixes, string? oauthId, out string? reason)
    {
        reason = null;
        MailProtocol protocol;
        switch (incoming.Protocol)
        {
            case "imap":
                protocol = MailProtocol.Imap;
                break;
            case "pop3":
                protocol = MailProtocol.Pop3;
                break;
            default:
                reason = "unsupported protocol";
                return null;
        }

        TransportSecurity security;
        switch (incoming.Security)
        {
            case "tls":
                security = TransportSecurity.ImplicitTls;
                break;
            case "starttls":
                security = TransportSecurity.StartTlsRequired;
                break;
            default:
                // There is deliberately no "none" or "auto" (presets.md section 2).
                reason = "unsupported security";
                return null;
        }

        if (!EmailAddressNormalizer.TryNormalizeHostName(incoming.Host, out var host)
            || !hostSuffixes.Any(s => EmailAddressNormalizer.IsSameOrSubdomain(host, s)))
        {
            reason = "host not allowed for this preset";
            return null;
        }

        if (incoming.Port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort)
        {
            reason = "invalid port";
            return null;
        }

        var auth = new List<AuthenticationKind>();
        foreach (var raw in incoming.Auth ?? [])
        {
            AuthenticationKind kind;
            switch (raw)
            {
                case "oauth2":
                    kind = AuthenticationKind.OAuth2;
                    break;
                case "app-password":
                    kind = AuthenticationKind.AppPassword;
                    break;
                case "password":
                    kind = AuthenticationKind.Password;
                    break;
                default:
                    reason = "unsupported auth method";
                    return null;
            }

            if (kind == AuthenticationKind.OAuth2 && oauthId is null)
            {
                reason = "oauth2 without oauthRegistrationId";
                return null;
            }

            if (!auth.Contains(kind))
            {
                auth.Add(kind);
            }
        }

        if (auth.Count == 0)
        {
            reason = "no auth methods";
            return null;
        }

        if (incoming.Username is not ("%EMAILADDRESS%" or "%EMAILLOCALPART%"))
        {
            reason = "unsupported username template";
            return null;
        }

        if (incoming.MinPollSeconds is < 0 or > 86_400)
        {
            reason = "invalid minPollSeconds";
            return null;
        }

        return new PresetIncomingServer
        {
            Protocol = protocol,
            Endpoint = new ServerEndpoint(host, incoming.Port, security),
            Authentication = auth,
            UserNameTemplate = incoming.Username,
            IsDefault = incoming.Default,
            MinimumPollInterval = incoming.MinPollSeconds is > 0 ? TimeSpan.FromSeconds(incoming.MinPollSeconds.Value) : null,
        };
    }

    private static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    private static string SafeId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? "(none)" : new string([.. id.Take(64).Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')]);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider preset {PresetId} rejected: {Reason}.")]
    private static partial void LogPresetRejected(ILogger logger, string presetId, string reason);
}

internal sealed class PresetBundleDocument
{
    public int SchemaVersion { get; set; }

    public long BundleVersion { get; set; }

    public List<PresetEntry>? Providers { get; set; }
}

internal sealed class PresetEntry
{
    public string? Id { get; set; }

    public string? DisplayName { get; set; }

    public List<string>? Domains { get; set; }

    public List<string>? MxSuffixes { get; set; }

    public List<PresetServerEntry>? Incoming { get; set; }

    [JsonPropertyName("oauthRegistrationId")]
    public string? OAuthRegistrationId { get; set; }

    public bool RequiresAppPassword { get; set; }

    public string? HelpUrl { get; set; }

    public List<string>? Notes { get; set; }

    public List<string>? Sources { get; set; }

    public string? VerifiedOn { get; set; }

    public bool Verified { get; set; }
}

internal sealed class PresetServerEntry
{
    public string? Protocol { get; set; }

    public string? Host { get; set; }

    public int Port { get; set; }

    public string? Security { get; set; }

    public List<string>? Auth { get; set; }

    public string? Username { get; set; }

    public bool Default { get; set; }

    public int? MinPollSeconds { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    MaxDepth = 16)]
[JsonSerializable(typeof(PresetBundleDocument))]
internal sealed partial class PresetJsonContext : JsonSerializerContext;
