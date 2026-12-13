using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.AccountSetup;

/// <summary>
/// One incoming server of a preset. Security is implicit TLS unless the provider documents only
/// STARTTLS; there is no plaintext option (<see cref="TransportSecurity"/>).
/// </summary>
public sealed record PresetIncomingServer
{
    public required MailProtocol Protocol { get; init; }

    public required ServerEndpoint Endpoint { get; init; }

    /// <summary>Authentication kinds the provider documents for this server, in preference order.</summary>
    public required IReadOnlyList<AuthenticationKind> Authentication { get; init; }

    /// <summary>Login-name template (<c>%EMAILADDRESS%</c>, <c>%EMAILLOCALPART%</c>).</summary>
    public required string UserNameTemplate { get; init; }

    /// <summary>The provider's preferred server for this preset.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Provider minimum between logins (for example POP3 LOGIN-DELAY), if documented or observed.</summary>
    public TimeSpan? MinimumPollInterval { get; init; }
}

/// <summary>
/// Verified provider preset shipped as an embedded resource (docs/providers/presets.md). Presets
/// never carry OAuth endpoints, client IDs or scopes: those live only in the OAuth provider registry,
/// referenced by <see cref="OAuthRegistrationId"/>.
/// </summary>
public sealed record ProviderPreset
{
    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Lower-case ASCII e-mail domains that select this preset by exact match.</summary>
    public required IReadOnlyList<string> Domains { get; init; }

    /// <summary>
    /// MX host patterns. An entry starting with "." matches sub-domains only; any other entry matches
    /// that host and its sub-domains.
    /// </summary>
    public IReadOnlyList<string> MxSuffixes { get; init; } = [];

    /// <summary>IMAP/POP3 servers in preference order.</summary>
    public required IReadOnlyList<PresetIncomingServer> IncomingServers { get; init; }

    /// <summary>OAuth registry entry for this provider; OAuth is offered only if the registry resolves it.</summary>
    public string? OAuthRegistrationId { get; init; }

    /// <summary>Password login needs a provider-issued app password; the normal password is rejected.</summary>
    public bool RequiresAppPassword { get; init; }

    /// <summary>Official provider help page (app passwords or enabling IMAP/POP).</summary>
    public string? HelpUrl { get; init; }

    /// <summary>Localization keys (<see cref="DiscoveryNoteKeys"/>) for steps the user must do at the provider.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Date on which the values were last verified against <see cref="SourceUrls"/>.</summary>
    public required DateOnly VerifiedOn { get; init; }

    /// <summary>Official provider sources of the values.</summary>
    public required IReadOnlyList<string> SourceUrls { get; init; }

    /// <summary>False when some value lacks an official source; such presets are never auto-applied or recommended.</summary>
    public bool IsVerified { get; init; }

    public bool MatchesMxHost(string mxHost)
    {
        ArgumentNullException.ThrowIfNull(mxHost);
        var host = mxHost.TrimEnd('.').ToLowerInvariant();
        foreach (var pattern in MxSuffixes)
        {
            if (pattern.StartsWith('.'))
            {
                if (host.EndsWith(pattern, StringComparison.Ordinal) && host.Length > pattern.Length)
                {
                    return true;
                }
            }
            else if (host == pattern || host.EndsWith("." + pattern, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Read access to the shipped provider presets.</summary>
public interface IProviderPresetCatalog
{
    IReadOnlyList<ProviderPreset> Presets { get; }

    ProviderPreset? Find(string presetId);

    /// <summary>Exact match on a lower-case ASCII (punycode) domain.</summary>
    ProviderPreset? FindByDomain(string asciiDomain);

    /// <summary>First preset (in catalog order) whose <see cref="ProviderPreset.MxSuffixes"/> match the MX host.</summary>
    ProviderPreset? FindByMxHost(string mxHost);
}
