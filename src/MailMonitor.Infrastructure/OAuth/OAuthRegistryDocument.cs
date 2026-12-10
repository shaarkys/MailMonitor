using System.Text.Json.Serialization;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Infrastructure.Configuration;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>
/// File form of the OAuth registry (embedded built-ins, release overrides and developer-local
/// overrides). Every member is optional so that override files can be checked for fields they are
/// not allowed to set. Redirect URIs may contain the "{clientId}" placeholder.
/// </summary>
internal sealed class OAuthRegistryDocument
{
    public List<OAuthRegistrationEntry>? Providers { get; set; }
}

internal sealed class OAuthRegistrationEntry
{
    public string? Id { get; set; }

    public string? DisplayName { get; set; }

    public OAuthClientKind? ClientKind { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string? Authority { get; set; }

    public string? Tenant { get; set; }

    public OAuthAccountTypes? AccountTypes { get; set; }

    public string? AuthorizationEndpoint { get; set; }

    public string? TokenEndpoint { get; set; }

    public string? RevocationEndpoint { get; set; }

    public List<string>? RedirectUris { get; set; }

    public List<OAuthResourceEntry>? Resources { get; set; }

    public List<string>? EmailDomains { get; set; }

    /// <summary>True when the entry sets anything besides the client identity fields.</summary>
    [JsonIgnore]
    public bool SetsMoreThanClientIdentity =>
        DisplayName is not null || ClientKind is not null || Authority is not null || AccountTypes is not null
        || AuthorizationEndpoint is not null || TokenEndpoint is not null || RevocationEndpoint is not null
        || RedirectUris is not null || Resources is not null || EmailDomains is not null;
}

internal sealed class OAuthResourceEntry
{
    public string? Id { get; set; }

    public List<MailProtocol>? Protocols { get; set; }

    public List<string>? AllowedHosts { get; set; }

    public OAuthScopeEntry? Scopes { get; set; }

    public bool RequiresBroadScope { get; set; }
}

internal sealed class OAuthScopeEntry
{
    public List<string>? ReadOnly { get; set; }

    public List<string>? Manage { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
    Converters =
    [
        typeof(StrictEnumConverter<MailProtocol>),
        typeof(StrictEnumConverter<OAuthClientKind>),
        typeof(StrictEnumConverter<OAuthAccountTypes>),
    ])]
[JsonSerializable(typeof(OAuthRegistryDocument))]
internal sealed partial class OAuthRegistryJsonContext : JsonSerializerContext;
