using System.Text.Json;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>
/// Builds the merged OAuth provider registry. Layers, in order:
/// <list type="number">
/// <item>Built-in entries embedded in the assembly (no client IDs).</item>
/// <item>Release overrides "oauth-providers.json" next to the executable: may only set
/// <c>clientId</c>, <c>clientSecret</c> and <c>tenant</c> of existing built-in entries.</item>
/// <item>Developer-local overrides <see cref="AppPaths.LocalOAuthOverridesPath"/>: same restriction
/// for built-in entries; may additionally add complete non-built-in entries.</item>
/// <item><see cref="AppConfiguration.CustomOAuthRegistrations"/> (advanced mode): never built-in and
/// never allowed to reuse an existing identifier.</item>
/// </list>
/// Entries that are not built-in and list a token host of a built-in registration (for example
/// outlook.office365.com) must use that built-in's genuine authorization server (checklist T3).
/// Invalid entries or files are rejected with a logged reason; loading never fails because of them.
/// Files are JSON without comments.
/// </summary>
public sealed partial class OAuthRegistryLoader
{
    public const string ClientIdPlaceholder = "{clientId}";

    /// <summary>Upper bound for override files.</summary>
    public const long MaxOverrideFileBytes = 1024 * 1024;

    private const string BuiltInResourceName = "MailMonitor.Infrastructure.Resources.oauth-providers.json";

    private readonly string? _releaseOverridesPath;
    private readonly string? _localOverridesPath;
    private readonly ILogger<OAuthRegistryLoader> _logger;

    public OAuthRegistryLoader(AppPaths paths, ILogger<OAuthRegistryLoader> logger)
        : this(paths?.ReleaseOAuthOverridesPath, paths?.LocalOAuthOverridesPath, logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
    }

    internal OAuthRegistryLoader(string? releaseOverridesPath, string? localOverridesPath, ILogger<OAuthRegistryLoader> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _releaseOverridesPath = releaseOverridesPath;
        _localOverridesPath = localOverridesPath;
        _logger = logger;
    }

    /// <summary>Loads and merges every layer. Reads only small local files.</summary>
    public IReadOnlyList<OAuthProviderRegistration> Load(AppConfiguration? configuration) => LoadWithOrigins(configuration).Registrations;

    /// <summary>
    /// Loads and merges every layer like <see cref="Load"/> and also reports which layer supplied each accepted
    /// registration (or, for built-in entries, its client identity), for display in the advanced settings.
    /// </summary>
    public OAuthRegistrySnapshot LoadWithOrigins(AppConfiguration? configuration)
    {
        var origins = new Dictionary<string, OAuthRegistrationOrigin>(StringComparer.OrdinalIgnoreCase);
        var builtIns = LoadBuiltInEntries();
        var builtInIds = new HashSet<string>(builtIns.Select(e => e.Id!), StringComparer.OrdinalIgnoreCase);

        // Working set keeps insertion order: built-ins first, then additions.
        var entries = new List<(OAuthRegistrationEntry Entry, bool IsBuiltIn)>(builtIns.Select(e => (e, true)));

        ApplyOverrideFile(_releaseOverridesPath, "release", entries, builtInIds, allowNewEntries: false, origins, OAuthRegistrationOrigin.ReleaseFile);
        ApplyOverrideFile(_localOverridesPath, "developer", entries, builtInIds, allowNewEntries: true, origins, OAuthRegistrationOrigin.DeveloperFile);

        var result = new List<OAuthProviderRegistration>();
        foreach (var (entry, isBuiltIn) in entries)
        {
            var registration = Materialize(entry, isBuiltIn, out var reason);
            if (registration is not null)
            {
                reason = OAuthRegistrationValidator.Validate(registration);
                if (reason is null && !isBuiltIn)
                {
                    reason = OAuthRegistrationValidator.ValidateAgainstBuiltIns(registration, result.Where(r => r.IsBuiltIn));
                }
            }

            if (registration is null || reason is not null)
            {
                LogEntryRejected(_logger, SafeId(entry.Id), isBuiltIn ? "built-in" : "developer", reason ?? "invalid");
                continue;
            }

            result.Add(registration);
            origins.TryAdd(registration.Id, OAuthRegistrationOrigin.BuiltIn);
        }

        foreach (var custom in configuration?.CustomOAuthRegistrations ?? [])
        {
            if (custom is null)
            {
                continue;
            }

            if (result.Any(r => string.Equals(r.Id, custom.Id, StringComparison.OrdinalIgnoreCase)))
            {
                LogEntryRejected(_logger, SafeId(custom.Id), "custom", "the identifier is already used by another registration");
                continue;
            }

            var registration = custom with
            {
                IsBuiltIn = false,
                RedirectUris = ResolveRedirectUris(custom.RedirectUris?.Select(u => u?.OriginalString), custom.ClientId, out var redirectError),
            };
            var reason = redirectError
                ?? OAuthRegistrationValidator.Validate(registration)
                ?? OAuthRegistrationValidator.ValidateAgainstBuiltIns(registration, result.Where(r => r.IsBuiltIn));
            if (reason is not null)
            {
                LogEntryRejected(_logger, SafeId(custom.Id), "custom", reason);
                continue;
            }

            result.Add(registration);
            origins[registration.Id] = OAuthRegistrationOrigin.User;
        }

        var configuredCount = result.Count(r => r.IsConfigured);
        LogRegistryLoaded(_logger, result.Count, configuredCount);
        var acceptedOrigins = result.ToDictionary(r => r.Id, r => origins.GetValueOrDefault(r.Id, OAuthRegistrationOrigin.BuiltIn), StringComparer.OrdinalIgnoreCase);
        return new OAuthRegistrySnapshot(result, acceptedOrigins);
    }

    private static List<OAuthRegistrationEntry> LoadBuiltInEntries()
    {
        using var stream = typeof(OAuthRegistryLoader).Assembly.GetManifestResourceStream(BuiltInResourceName)
            ?? throw new InvalidOperationException("The built-in OAuth provider registry resource is missing.");
        var document = JsonSerializer.Deserialize(stream, OAuthRegistryJsonContext.Default.OAuthRegistryDocument)
            ?? throw new InvalidOperationException("The built-in OAuth provider registry is empty.");
        return document.Providers?.Where(p => p is not null).ToList() ?? [];
    }

    private void ApplyOverrideFile(
        string? path,
        string origin,
        List<(OAuthRegistrationEntry Entry, bool IsBuiltIn)> entries,
        HashSet<string> builtInIds,
        bool allowNewEntries,
        Dictionary<string, OAuthRegistrationOrigin> origins,
        OAuthRegistrationOrigin layer)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return;
        }

        OAuthRegistryDocument? document;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxOverrideFileBytes)
            {
                LogFileRejected(_logger, origin, "the file is too large");
                return;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            document = JsonSerializer.Deserialize(stream, OAuthRegistryJsonContext.Default.OAuthRegistryDocument);
        }
        catch (JsonException ex)
        {
            LogFileRejected(_logger, origin, $"invalid JSON at line {ex.LineNumber}");
            return;
        }
        catch (IOException ex)
        {
            LogFileRejected(_logger, origin, ex.GetType().Name);
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            LogFileRejected(_logger, origin, ex.GetType().Name);
            return;
        }

        var seenInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document?.Providers ?? [])
        {
            if (entry is null || !OAuthRegistrationValidator.IsValidId(entry.Id))
            {
                LogEntryRejected(_logger, SafeId(entry?.Id), origin, "the identifier is missing or invalid");
                continue;
            }

            if (!seenInFile.Add(entry.Id!))
            {
                LogEntryRejected(_logger, SafeId(entry.Id), origin, "the identifier appears more than once in the file");
                continue;
            }

            var index = entries.FindIndex(e => string.Equals(e.Entry.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            if (builtInIds.Contains(entry.Id!))
            {
                if (ApplyClientIdentityOverride(entries, index, entry, origin))
                {
                    origins[entry.Id!] = layer;
                }
            }
            else if (!allowNewEntries)
            {
                LogEntryRejected(_logger, SafeId(entry.Id), origin, "only built-in registrations can be overridden here");
            }
            else if (index >= 0)
            {
                LogEntryRejected(_logger, SafeId(entry.Id), origin, "the identifier is already defined");
            }
            else
            {
                entries.Add((entry, false));
                origins[entry.Id!] = layer;
                LogEntryAdded(_logger, entry.Id!, origin);
            }
        }
    }

    /// <summary>
    /// Applies client ID / secret / tenant to a built-in entry and returns whether it was applied. Anything else (endpoints, hosts,
    /// scopes, redirects) rejects the whole override, and an override that would make the entry
    /// invalid is discarded so the built-in stays usable.
    /// </summary>
    private bool ApplyClientIdentityOverride(
        List<(OAuthRegistrationEntry Entry, bool IsBuiltIn)> entries,
        int index,
        OAuthRegistrationEntry overrideEntry,
        string origin)
    {
        if (overrideEntry.SetsMoreThanClientIdentity)
        {
            LogEntryRejected(_logger, SafeId(overrideEntry.Id), origin,
                "overrides of built-in registrations may only set clientId, clientSecret and tenant");
            return false;
        }

        var current = entries[index].Entry;
        var candidate = Clone(current);
        candidate.ClientId = overrideEntry.ClientId ?? current.ClientId;
        candidate.ClientSecret = overrideEntry.ClientSecret ?? current.ClientSecret;
        candidate.Tenant = overrideEntry.Tenant ?? current.Tenant;

        var registration = Materialize(candidate, isBuiltIn: true, out var reason);
        reason ??= registration is null ? "invalid" : OAuthRegistrationValidator.Validate(registration);
        if (reason is not null)
        {
            LogEntryRejected(_logger, SafeId(overrideEntry.Id), origin, reason);
            return false;
        }

        entries[index] = (candidate, true);
        LogOverrideApplied(_logger, overrideEntry.Id!, origin);
        return true;
    }

    private static OAuthProviderRegistration? Materialize(OAuthRegistrationEntry entry, bool isBuiltIn, out string? reason)
    {
        reason = null;
        if (entry.Id is null || entry.DisplayName is null || entry.ClientKind is null || entry.Resources is null)
        {
            reason = "required fields (id, displayName, clientKind, resources) are missing";
            return null;
        }

        var resources = new List<OAuthResource>();
        foreach (var resource in entry.Resources)
        {
            if (resource?.Id is null || resource.Protocols is null || resource.AllowedHosts is null
                || resource.Scopes?.ReadOnly is null || resource.Scopes.Manage is null)
            {
                reason = "a resource is missing required fields (id, protocols, allowedHosts, scopes)";
                return null;
            }

            resources.Add(new OAuthResource
            {
                Id = resource.Id,
                Protocols = [.. resource.Protocols],
                AllowedHosts = [.. resource.AllowedHosts],
                Scopes = new OAuthScopeSets([.. resource.Scopes.ReadOnly], [.. resource.Scopes.Manage]),
                RequiresBroadScope = resource.RequiresBroadScope,
            });
        }

        var redirectUris = ResolveRedirectUris(entry.RedirectUris, entry.ClientId, out reason);
        if (reason is not null)
        {
            return null;
        }

        Uri? authorizationEndpoint = null, tokenEndpoint = null, revocationEndpoint = null;
        if (!TryParseOptionalUri(entry.AuthorizationEndpoint, out authorizationEndpoint)
            || !TryParseOptionalUri(entry.TokenEndpoint, out tokenEndpoint)
            || !TryParseOptionalUri(entry.RevocationEndpoint, out revocationEndpoint))
        {
            reason = "an endpoint is not an absolute URL";
            return null;
        }

        return new OAuthProviderRegistration
        {
            Id = entry.Id,
            DisplayName = entry.DisplayName,
            ClientKind = entry.ClientKind.Value,
            ClientId = string.IsNullOrWhiteSpace(entry.ClientId) ? null : entry.ClientId,
            ClientSecret = string.IsNullOrEmpty(entry.ClientSecret) ? null : entry.ClientSecret,
            Authority = entry.Authority,
            Tenant = string.IsNullOrWhiteSpace(entry.Tenant) ? null : entry.Tenant,
            AccountTypes = entry.AccountTypes ?? OAuthAccountTypes.Both,
            AuthorizationEndpoint = authorizationEndpoint,
            TokenEndpoint = tokenEndpoint,
            RevocationEndpoint = revocationEndpoint,
            RedirectUris = redirectUris,
            Resources = resources,
            EmailDomains = entry.EmailDomains?.Select(d => d?.Trim().ToLowerInvariant() ?? string.Empty).ToArray() ?? [],
            IsBuiltIn = isBuiltIn,
        };
    }

    /// <summary>
    /// Substitutes "{clientId}" (used by the WAM broker redirect URI). Without a client ID such URIs
    /// are omitted, because a broker redirect is meaningless without the application registration.
    /// </summary>
    private static Uri[] ResolveRedirectUris(IEnumerable<string?>? values, string? clientId, out string? reason)
    {
        reason = null;
        var result = new List<Uri>();
        foreach (var value in values ?? [])
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                reason = "a redirect URI is empty";
                return [];
            }

            var text = value;
            if (text.Contains(ClientIdPlaceholder, StringComparison.Ordinal)
                || text.Contains(Uri.EscapeDataString(ClientIdPlaceholder), StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(clientId))
                {
                    continue;
                }

                text = text.Replace(ClientIdPlaceholder, clientId, StringComparison.Ordinal)
                    .Replace(Uri.EscapeDataString(ClientIdPlaceholder), clientId, StringComparison.OrdinalIgnoreCase);
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                reason = "a redirect URI is not an absolute URI";
                return [];
            }

            result.Add(uri);
        }

        return [.. result];
    }

    private static bool TryParseOptionalUri(string? value, out Uri? uri)
    {
        uri = null;
        return value is null || Uri.TryCreate(value, UriKind.Absolute, out uri);
    }

    private static OAuthRegistrationEntry Clone(OAuthRegistrationEntry source) => new()
    {
        Id = source.Id,
        DisplayName = source.DisplayName,
        ClientKind = source.ClientKind,
        ClientId = source.ClientId,
        ClientSecret = source.ClientSecret,
        Authority = source.Authority,
        Tenant = source.Tenant,
        AccountTypes = source.AccountTypes,
        AuthorizationEndpoint = source.AuthorizationEndpoint,
        TokenEndpoint = source.TokenEndpoint,
        RevocationEndpoint = source.RevocationEndpoint,
        RedirectUris = source.RedirectUris,
        Resources = source.Resources,
        EmailDomains = source.EmailDomains,
    };

    // Identifiers come from untrusted files; log them only when they have the expected shape.
    private static string SafeId(string? id) => OAuthRegistrationValidator.IsValidId(id) ? id! : "<invalid id>";

    [LoggerMessage(EventId = 3000, Level = LogLevel.Warning, Message = "OAuth registration '{RegistrationId}' from the {Origin} layer was rejected: {Reason}.")]
    private static partial void LogEntryRejected(ILogger logger, string registrationId, string origin, string reason);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Warning, Message = "The {Origin} OAuth registry file was ignored: {Reason}.")]
    private static partial void LogFileRejected(ILogger logger, string origin, string reason);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Information, Message = "OAuth registration '{RegistrationId}' received its client configuration from the {Origin} layer.")]
    private static partial void LogOverrideApplied(ILogger logger, string registrationId, string origin);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information, Message = "OAuth registration '{RegistrationId}' was added by the {Origin} layer.")]
    private static partial void LogEntryAdded(ILogger logger, string registrationId, string origin);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Information, Message = "OAuth provider registry loaded: {Count} registration(s), {ConfiguredCount} with a client ID.")]
    private static partial void LogRegistryLoaded(ILogger logger, int count, int configuredCount);
}
