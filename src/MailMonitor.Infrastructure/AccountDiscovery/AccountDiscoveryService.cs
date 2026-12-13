using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.AccountDiscovery;

/// <summary>
/// Discovery pipeline of ADR 0015 / docs/providers/autoconfig.md:
/// <list type="number">
/// <item>validate and normalize the address (IDN domain to punycode);</item>
/// <item>built-in preset by exact domain;</item>
/// <item>OAuth registry <c>EmailDomains</c>;</item>
/// <item>unless a verified preset matched: MX-based preset detection and HTTPS-only domain
/// autoconfig, in parallel (each if allowed by the options);</item>
/// <item>opt-in Mozilla ISPDB lookup when the earlier network sources found nothing;</item>
/// <item>unverified host-name guesses when nothing at all was found.</item>
/// </list>
/// Every response is untrusted: plaintext entries are dropped, OAuth is offered only for hosts the
/// OAuth registry allows, redirects stay on https and on the queried domain, and nothing discovered
/// is ever applied without user confirmation. Logs contain only the domain and outcomes.
/// </summary>
public sealed partial class AccountDiscoveryService : IAccountDiscoveryService
{
    /// <summary>Name of the <see cref="IHttpClientFactory"/> client used for autoconfig and ISPDB requests.</summary>
    public const string HttpClientName = "MailMonitor.AccountDiscovery";

    /// <summary>Upper bound of proposals in one result.</summary>
    public const int MaxCandidates = 16;

    internal const string AutoconfigPath = "/mail/config-v1.1.xml";
    internal const string WellKnownPath = "/.well-known/autoconfig/mail/config-v1.1.xml";
    internal static readonly Uri IspdbBaseUri = new("https://autoconfig.thunderbird.net/v1.1/");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMxResolver _mxResolver;
    private readonly IProviderPresetCatalog _presets;
    private readonly IOAuthProviderRegistry _registry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AccountDiscoveryService> _logger;

    public AccountDiscoveryService(
        IHttpClientFactory httpClientFactory,
        IMxResolver mxResolver,
        IProviderPresetCatalog presets,
        IOAuthProviderRegistry registry,
        TimeProvider timeProvider,
        ILogger<AccountDiscoveryService> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(mxResolver);
        ArgumentNullException.ThrowIfNull(presets);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _mxResolver = mxResolver;
        _presets = presets;
        _registry = registry;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<AccountDiscoveryResult> DiscoverAsync(string emailAddress, AccountDiscoveryOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > AccountDiscoveryOptions.MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The discovery timeout must be positive and at most two minutes.");
        }

        // The message deliberately does not echo the address.
        if (!EmailAddressNormalizer.TryNormalize(emailAddress, out var address))
        {
            throw new ArgumentException("The e-mail address is not valid.", nameof(emailAddress));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var started = _timeProvider.GetTimestamp();
        var domain = address.Domain;
        var steps = new List<DiscoveryStep>();
        var candidates = new List<DiscoveredConfiguration>();

        // Stage 0: shipped preset by exact domain.
        var preset = _presets.FindByDomain(domain);
        steps.Add(new DiscoveryStep(DiscoverySource.BuiltInPreset, domain, preset is null ? DiscoveryStepOutcome.NotFound : DiscoveryStepOutcome.Found));

        // Stage 0b: OAuth registry e-mail domains.
        var domainRegistration = _registry.FindByEmailDomain(address.Address);
        steps.Add(new DiscoveryStep(DiscoverySource.OAuthRegistry, domain, domainRegistration is null ? DiscoveryStepOutcome.NotFound : DiscoveryStepOutcome.Found));

        if (preset is not null)
        {
            var presetCandidates = FromPreset(preset, DiscoverySource.BuiltInPreset, address, []).ToList();
            candidates.AddRange(presetCandidates);
            steps[0] = steps[0] with { CandidateCount = presetCandidates.Count };
        }

        if (domainRegistration is not null && (preset is null || !SameId(preset.OAuthRegistrationId, domainRegistration.Id)))
        {
            var apiCandidates = ApiCandidates(domainRegistration, DiscoverySource.OAuthRegistry, presetId: null, []).ToList();
            candidates.AddRange(apiCandidates);
            steps[1] = steps[1] with { CandidateCount = apiCandidates.Count };
        }

        ProviderPreset? mxPreset = null;
        if (preset is { IsVerified: true })
        {
            // A verified preset answers authoritatively; no need to disclose the domain to anyone.
            AddSkippedNetworkSteps(steps, domain, options, DiscoveryStepDetails.NotNeededVerifiedPreset);
        }
        else
        {
            using var overall = new CancellationTokenSource(options.Timeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, overall.Token);
            var token = linked.Token;

            var mxTask = options.AllowMxLookup
                ? RunMxStageAsync(address, token, cancellationToken)
                : Task.FromResult(StageResult.Skipped(DiscoverySource.MxHeuristic, domain, DiscoveryStepDetails.DisabledByOptions));
            var autoconfigTask = options.AllowDomainAutoconfig
                ? RunAutoconfigStageAsync(address, options.SendEmailAddressToAutoconfig, token, cancellationToken)
                : Task.FromResult(StageResult.Skipped(DiscoverySource.DomainAutoconfig, domain, DiscoveryStepDetails.DisabledByOptions));

            await Task.WhenAll(mxTask, autoconfigTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var mx = await mxTask.ConfigureAwait(false);
            var autoconfig = await autoconfigTask.ConfigureAwait(false);
            mxPreset = mx.MatchedPreset;
            steps.AddRange(mx.Steps);
            steps.AddRange(autoconfig.Steps);
            candidates.AddRange(mx.Candidates);
            candidates.AddRange(autoconfig.Candidates);

            if (!options.AllowIspdbLookup)
            {
                steps.Add(new DiscoveryStep(DiscoverySource.Ispdb, IspdbBaseUri.Host, DiscoveryStepOutcome.Skipped, DiscoveryStepDetails.DisabledByOptions));
            }
            else if (mx.Candidates.Count > 0 || autoconfig.Candidates.Count > 0)
            {
                steps.Add(new DiscoveryStep(DiscoverySource.Ispdb, IspdbBaseUri.Host, DiscoveryStepOutcome.Skipped, DiscoveryStepDetails.NotNeededEarlierSource));
            }
            else if (overall.IsCancellationRequested)
            {
                steps.Add(new DiscoveryStep(DiscoverySource.Ispdb, IspdbBaseUri.Host, DiscoveryStepOutcome.TimedOut));
            }
            else
            {
                var ispdb = await RunIspdbStageAsync(address, token, cancellationToken).ConfigureAwait(false);
                steps.AddRange(ispdb.Steps);
                candidates.AddRange(ispdb.Candidates);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!candidates.Any(c => c.Source != DiscoverySource.Guess))
        {
            var guesses = Guesses(address).ToList();
            candidates.AddRange(guesses);
            steps.Add(new DiscoveryStep(DiscoverySource.Guess, domain, guesses.Count > 0 ? DiscoveryStepOutcome.Found : DiscoveryStepOutcome.NotFound, CandidateCount: guesses.Count));
        }
        else
        {
            steps.Add(new DiscoveryStep(DiscoverySource.Guess, domain, DiscoveryStepOutcome.Skipped, DiscoveryStepDetails.NotNeededEarlierSource));
        }

        var ordered = OrderAndRecommend(candidates, steps);
        var recognized = preset ?? mxPreset;
        var oauthRegistrationId = domainRegistration?.Id
            ?? (recognized?.OAuthRegistrationId is { } presetOAuthId ? _registry.Find(presetOAuthId)?.Id : null);

        foreach (var step in steps)
        {
            LogStep(_logger, domain, step.Source, step.Outcome, step.Detail ?? "-", step.CandidateCount);
        }

        var elapsedMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
        LogCompleted(_logger, domain, ordered.Count, recognized?.Id ?? "-", elapsedMs);

        return new AccountDiscoveryResult
        {
            EmailAddress = address.Address,
            Domain = domain,
            Candidates = ordered,
            RecognizedProviderId = recognized?.Id,
            OAuthRegistrationId = oauthRegistrationId,
            Steps = steps,
        };
    }

    private sealed record StageResult(IReadOnlyList<DiscoveryStep> Steps, IReadOnlyList<DiscoveredConfiguration> Candidates, ProviderPreset? MatchedPreset = null)
    {
        public static StageResult Skipped(DiscoverySource source, string target, string detail) =>
            new([new DiscoveryStep(source, target, DiscoveryStepOutcome.Skipped, detail)], []);
    }

    private static void AddSkippedNetworkSteps(List<DiscoveryStep> steps, string domain, AccountDiscoveryOptions options, string reason)
    {
        steps.Add(new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.Skipped,
            options.AllowMxLookup ? reason : DiscoveryStepDetails.DisabledByOptions));
        steps.Add(new DiscoveryStep(DiscoverySource.DomainAutoconfig, domain, DiscoveryStepOutcome.Skipped,
            options.AllowDomainAutoconfig ? reason : DiscoveryStepDetails.DisabledByOptions));
        steps.Add(new DiscoveryStep(DiscoverySource.Ispdb, IspdbBaseUri.Host, DiscoveryStepOutcome.Skipped,
            options.AllowIspdbLookup ? reason : DiscoveryStepDetails.DisabledByOptions));
    }

    private async Task<StageResult> RunMxStageAsync(NormalizedEmailAddress address, CancellationToken token, CancellationToken callerToken)
    {
        var domain = address.Domain;
        IReadOnlyList<MxHost> records;
        try
        {
            using var dnsTimeout = new CancellationTokenSource(DnsClientMxResolver.QueryTimeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, dnsTimeout.Token);
            records = await _mxResolver.ResolveMxAsync(domain, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return new StageResult([new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.TimedOut)], []);
        }
        catch (MxLookupException ex)
        {
            LogMxFailed(_logger, domain, ex.GetType().Name);
            return new StageResult([new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.Failed, DiscoveryStepDetails.DnsError)], []);
        }

        // DNS answers are untrusted: validate every host; a null MX (".", RFC 7505) is not a valid host.
        var hosts = records
            .OrderBy(r => r.Preference)
            .Select(r => EmailAddressNormalizer.TryNormalizeHostName(r.Host, out var h) ? h : null)
            .OfType<string>()
            .ToList();
        if (hosts.Count == 0)
        {
            return new StageResult([new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.NotFound)], []);
        }

        var matched = hosts.Select(_presets.FindByMxHost).FirstOrDefault(p => p is not null);
        if (matched is null)
        {
            return new StageResult([new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.NotFound, DiscoveryStepDetails.MxNoKnownProvider)], []);
        }

        var candidates = FromPreset(matched, DiscoverySource.MxHeuristic, address, [DiscoveryNoteKeys.DetectedByMx]).ToList();
        return new StageResult(
            [new DiscoveryStep(DiscoverySource.MxHeuristic, domain, DiscoveryStepOutcome.Found, CandidateCount: candidates.Count)],
            candidates,
            matched);
    }

    private async Task<StageResult> RunAutoconfigStageAsync(NormalizedEmailAddress address, bool sendAddress, CancellationToken token, CancellationToken callerToken)
    {
        var domain = address.Domain;
        var query = sendAddress ? "?emailaddress=" + Uri.EscapeDataString(address.Address) : string.Empty;
        var sources = new (DiscoverySource Source, Uri Uri)[]
        {
            (DiscoverySource.DomainAutoconfig, new Uri("https://autoconfig." + domain + AutoconfigPath + query)),
            (DiscoverySource.WellKnownAutoconfig, new Uri("https://" + domain + WellKnownPath + query)),
        };

        var steps = new List<DiscoveryStep>();
        var candidates = new List<DiscoveredConfiguration>();
        foreach (var (source, uri) in sources)
        {
            var target = uri.GetLeftPart(UriPartial.Path);
            if (candidates.Count > 0)
            {
                steps.Add(new DiscoveryStep(source, target, DiscoveryStepOutcome.Skipped, DiscoveryStepDetails.NotNeededEarlierSource));
                continue;
            }

            // Redirects may stay within the e-mail domain only (stricter than the eTLD+1 rule; no Public Suffix List needed).
            var result = await FetchDocumentAsync(source, uri, target, address, DiscoveryNoteKeys.DomainAsserted,
                redirect => EmailAddressNormalizer.IsSameOrSubdomain(redirect.IdnHost, domain), token, callerToken).ConfigureAwait(false);
            steps.AddRange(result.Steps);
            candidates.AddRange(result.Candidates);
        }

        return new StageResult(steps, candidates);
    }

    private Task<StageResult> RunIspdbStageAsync(NormalizedEmailAddress address, CancellationToken token, CancellationToken callerToken)
    {
        // Domain only, never the address (autoconfig.md section 4 rule 8).
        var uri = new Uri(IspdbBaseUri, Uri.EscapeDataString(address.Domain));
        return FetchDocumentAsync(DiscoverySource.Ispdb, uri, uri.GetLeftPart(UriPartial.Path), address, DiscoveryNoteKeys.ThirdPartyDatabase,
            redirect => string.Equals(redirect.IdnHost, IspdbBaseUri.Host, StringComparison.OrdinalIgnoreCase), token, callerToken);
    }

    private async Task<StageResult> FetchDocumentAsync(
        DiscoverySource source,
        Uri uri,
        string target,
        NormalizedEmailAddress address,
        string provenanceNote,
        Func<Uri, bool> isRedirectAllowed,
        CancellationToken token,
        CancellationToken callerToken)
    {
        FetchResult fetched;
        try
        {
            var fetcher = new DiscoveryHttpFetcher(_httpClientFactory.CreateClient(HttpClientName), _timeProvider);
            fetched = await fetcher.GetXmlAsync(uri, isRedirectAllowed, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            fetched = new FetchResult(FetchStatus.TimedOut);
        }

        switch (fetched.Status)
        {
            case FetchStatus.Success:
                break;
            case FetchStatus.TimedOut:
                return new StageResult([new DiscoveryStep(source, target, DiscoveryStepOutcome.TimedOut)], []);
            case FetchStatus.NotFound:
                return new StageResult([new DiscoveryStep(source, target, DiscoveryStepOutcome.NotFound, fetched.DetailCode)], []);
            case FetchStatus.HttpError:
            case FetchStatus.NetworkError:
                return new StageResult([new DiscoveryStep(source, target, DiscoveryStepOutcome.Failed, fetched.DetailCode)], []);
            default:
                return new StageResult([new DiscoveryStep(source, target, DiscoveryStepOutcome.Rejected, fetched.DetailCode)], []);
        }

        var parsed = AutoconfigXmlParser.Parse(fetched.Content!, address.Domain);
        if (!parsed.IsValidDocument)
        {
            return new StageResult([new DiscoveryStep(source, target, DiscoveryStepOutcome.Rejected, parsed.Warnings.Count > 0 ? parsed.Warnings[0] : DiscoveryStepDetails.InvalidXml)], []);
        }

        var warnings = new List<string>(parsed.Warnings);
        var candidates = new List<DiscoveredConfiguration>();
        foreach (var server in parsed.Servers
                     .OrderBy(s => s.Protocol == MailProtocol.Imap ? 0 : 1)
                     .ThenBy(s => s.Security == TransportSecurity.ImplicitTls ? 0 : 1))
        {
            var candidate = FromDiscoveredServer(server, source, address, provenanceNote, warnings);
            if (candidate is not null)
            {
                candidates.Add(candidate);
            }
        }

        var steps = new List<DiscoveryStep>
        {
            candidates.Count > 0
                ? new DiscoveryStep(source, target, DiscoveryStepOutcome.Found, CandidateCount: candidates.Count)
                : new DiscoveryStep(source, target, DiscoveryStepOutcome.Rejected, DiscoveryStepDetails.NoUsableServers),
        };
        steps.AddRange(warnings.Distinct(StringComparer.Ordinal).Select(w => new DiscoveryStep(source, target, DiscoveryStepOutcome.Rejected, w)));
        return new StageResult(steps, candidates);
    }

    private DiscoveredConfiguration? FromDiscoveredServer(
        AutoconfigServer server,
        DiscoverySource source,
        NormalizedEmailAddress address,
        string provenanceNote,
        List<string> warnings)
    {
        var auth = new List<AuthenticationKind>();
        OAuthProviderRegistration? registration = null;
        if (server.Authentication.HasFlag(AutoconfigAuth.OAuth2))
        {
            // OAuth only through a registry entry that already allows this exact host (token audience guard).
            registration = _registry.Registrations.FirstOrDefault(r => IsOAuthAllowed(r, server.Protocol, server.Host));
            if (registration is not null)
            {
                auth.Add(AuthenticationKind.OAuth2);
            }
            else
            {
                warnings.Add(DiscoveryStepDetails.OAuthNotInRegistry);
            }
        }

        if (server.Authentication.HasFlag(AutoconfigAuth.Password))
        {
            if (_presets.IsOAuthOnlyHost(server.Host))
            {
                // Microsoft-hosted mailboxes: never ask for (or send) the account password, whatever the file says.
                warnings.Add(DiscoveryStepDetails.PasswordRefusedForOAuthOnlyHost);
            }
            else
            {
                auth.Add(AuthenticationKind.Password);
            }
        }

        if (auth.Count == 0)
        {
            return null;
        }

        var outside = !EmailAddressNormalizer.IsSameOrSubdomain(server.Host, address.Domain) && !IsVerifiedPresetHost(server.Host);
        var notes = new List<string> { provenanceNote };
        if (outside)
        {
            notes.Add(DiscoveryNoteKeys.HostOutsideEmailDomain);
        }

        if (server.Security == TransportSecurity.StartTlsRequired)
        {
            notes.Add(DiscoveryNoteKeys.StartTlsOnly);
        }

        AddOAuthNotes(notes, registration, server.Protocol);
        return new DiscoveredConfiguration
        {
            Source = source,
            Protocol = server.Protocol,
            Server = new ServerEndpoint(server.Host, server.Port, server.Security),
            SupportedAuthentication = auth,
            OAuthRegistrationId = registration?.Id,
            UserNameTemplate = server.UserNameTemplate,
            UserName = ResolveUserName(server.UserNameTemplate, address),
            Notes = notes,
            IsVerified = false,
            IsHostOutsideEmailDomain = outside,
        };
    }

    private IEnumerable<DiscoveredConfiguration> FromPreset(ProviderPreset preset, DiscoverySource source, NormalizedEmailAddress address, IReadOnlyList<string> extraNotes)
    {
        var registration = preset.OAuthRegistrationId is { } id ? _registry.Find(id) : null;
        if (registration is not null)
        {
            foreach (var api in ApiCandidates(registration, source, preset.Id, extraNotes))
            {
                yield return api with { IsVerified = api.IsVerified && preset.IsVerified };
            }
        }

        foreach (var server in preset.IncomingServers)
        {
            var host = server.Endpoint.Host;
            var auth = server.Authentication
                .Where(k => k != AuthenticationKind.OAuth2 || (registration is not null && IsOAuthAllowed(registration, server.Protocol, host)))
                .ToList();
            if (auth.Count == 0)
            {
                continue;
            }

            var usesOAuth = auth.Contains(AuthenticationKind.OAuth2);
            var notes = new List<string>(preset.Notes);
            notes.AddRange(extraNotes);
            if (!preset.IsVerified)
            {
                notes.Add(DiscoveryNoteKeys.UnverifiedPreset);
            }

            if (server.Endpoint.Security == TransportSecurity.StartTlsRequired)
            {
                notes.Add(DiscoveryNoteKeys.StartTlsOnly);
            }

            AddOAuthNotes(notes, usesOAuth ? registration : null, server.Protocol);
            yield return new DiscoveredConfiguration
            {
                Source = source,
                Protocol = server.Protocol,
                Server = server.Endpoint,
                SupportedAuthentication = auth,
                OAuthRegistrationId = usesOAuth ? registration!.Id : null,
                UserNameTemplate = server.UserNameTemplate,
                UserName = ResolveUserName(server.UserNameTemplate, address),
                PresetId = preset.Id,
                RequiresAppPassword = preset.RequiresAppPassword && auth.Contains(AuthenticationKind.AppPassword),
                HelpUrl = preset.HelpUrl,
                Notes = [.. notes.Distinct(StringComparer.Ordinal)],
                MinimumPollInterval = server.MinimumPollInterval,
                IsVerified = preset.IsVerified,
            };
        }
    }

    private static IEnumerable<DiscoveredConfiguration> ApiCandidates(OAuthProviderRegistration registration, DiscoverySource source, string? presetId, IReadOnlyList<string> extraNotes)
    {
        foreach (var resource in registration.Resources)
        {
            foreach (var protocol in resource.Protocols.Where(p => p is MailProtocol.MicrosoftGraph or MailProtocol.GmailApi))
            {
                var notes = new List<string>(extraNotes);
                AddOAuthNotes(notes, registration, protocol);
                yield return new DiscoveredConfiguration
                {
                    Source = source,
                    Protocol = protocol,
                    Server = null,
                    SupportedAuthentication = [AuthenticationKind.OAuth2],
                    OAuthRegistrationId = registration.Id,
                    PresetId = presetId,
                    Notes = notes,
                    IsVerified = registration.IsBuiltIn,
                };
            }
        }
    }

    private static IEnumerable<DiscoveredConfiguration> Guesses(NormalizedEmailAddress address)
    {
        var guesses = new (MailProtocol Protocol, string Prefix, int Port)[]
        {
            (MailProtocol.Imap, "imap.", 993),
            (MailProtocol.Pop3, "pop.", 995),
        };

        foreach (var (protocol, prefix, port) in guesses)
        {
            if (!EmailAddressNormalizer.TryNormalizeHostName(prefix + address.Domain, out var host))
            {
                continue;
            }

            // Implicit TLS only; never a STARTTLS or plaintext guess (no downgrade).
            yield return new DiscoveredConfiguration
            {
                Source = DiscoverySource.Guess,
                Protocol = protocol,
                Server = new ServerEndpoint(host, port, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.Password, AuthenticationKind.AppPassword],
                UserNameTemplate = "%EMAILADDRESS%",
                UserName = address.Address,
                Notes = [DiscoveryNoteKeys.GuessRequiresConnectionTest],
                IsVerified = false,
            };
        }
    }

    private List<DiscoveredConfiguration> OrderAndRecommend(List<DiscoveredConfiguration> candidates, List<DiscoveryStep> steps)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<DiscoveredConfiguration>();
        foreach (var candidate in candidates
                     .Select((c, index) => (Candidate: c, Index: index))
                     .OrderBy(x => SourceRank(x.Candidate.Source))
                     .ThenBy(x => x.Index)
                     .Select(x => x.Candidate))
        {
            var key = candidate.Server is { } server
                ? $"{candidate.Protocol}|{server.Host}|{server.Port}|{server.Security}"
                : $"{candidate.Protocol}|api|{candidate.OAuthRegistrationId}";
            if (!seen.Add(key))
            {
                continue;
            }

            if (ordered.Count == MaxCandidates)
            {
                steps.Add(new DiscoveryStep(candidate.Source, "-", DiscoveryStepOutcome.Rejected, DiscoveryStepDetails.CandidateLimitReached));
                break;
            }

            ordered.Add(candidate with { Recommended = false });
        }

        var recommendedIndex = ordered.FindIndex(IsRecommendable);
        if (recommendedIndex >= 0)
        {
            ordered[recommendedIndex] = ordered[recommendedIndex] with { Recommended = true };
        }

        return ordered;
    }

    private bool IsRecommendable(DiscoveredConfiguration candidate)
    {
        if (candidate.Source == DiscoverySource.Guess || candidate.IsHostOutsideEmailDomain)
        {
            return false;
        }

        // Preset- and registry-derived data must be verified to be recommended.
        if (candidate.Source is DiscoverySource.BuiltInPreset or DiscoverySource.OAuthRegistry or DiscoverySource.MxHeuristic
            && !candidate.IsVerified)
        {
            return false;
        }

        if (candidate.SupportedAuthentication.Any(k => k != AuthenticationKind.OAuth2))
        {
            return true;
        }

        // OAuth-only proposals are usable only when this build has a client registration.
        return candidate.OAuthRegistrationId is { } id && _registry.Find(id) is { IsConfigured: true } registration
            && registration.FindResource(candidate.Protocol) is { RequiresBroadScope: false };
    }

    private static int SourceRank(DiscoverySource source) => source switch
    {
        DiscoverySource.BuiltInPreset or DiscoverySource.OAuthRegistry => 0,
        DiscoverySource.MxHeuristic => 1,
        DiscoverySource.DomainAutoconfig or DiscoverySource.WellKnownAutoconfig => 2,
        DiscoverySource.SrvRecord => 3,
        DiscoverySource.Ispdb => 4,
        _ => 5,
    };

    private static void AddOAuthNotes(List<string> notes, OAuthProviderRegistration? registration, MailProtocol protocol)
    {
        if (registration is null)
        {
            return;
        }

        if (!registration.IsConfigured)
        {
            notes.Add(DiscoveryNoteKeys.OAuthNotConfigured);
        }

        if (registration.FindResource(protocol) is { RequiresBroadScope: true })
        {
            notes.Add(DiscoveryNoteKeys.OAuthBroadScope);
        }
    }

    private static bool IsOAuthAllowed(OAuthProviderRegistration registration, MailProtocol protocol, string host) =>
        registration.FindResource(protocol)?.AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase) == true;

    private bool IsVerifiedPresetHost(string host) =>
        _presets.Presets.Any(p => p.IsVerified && p.IncomingServers.Any(s => string.Equals(s.Endpoint.Host, host, StringComparison.OrdinalIgnoreCase)));

    private static bool SameId(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Resolves <c>%EMAILADDRESS%</c>, <c>%EMAILLOCALPART%</c> and <c>%EMAILDOMAIN%</c>; null if other placeholders remain.</summary>
    internal static string? ResolveUserName(string? template, NormalizedEmailAddress address)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        var resolved = template
            .Replace("%EMAILADDRESS%", address.Address, StringComparison.Ordinal)
            .Replace("%EMAILLOCALPART%", address.LocalPart, StringComparison.Ordinal)
            .Replace("%EMAILDOMAIN%", address.Domain, StringComparison.Ordinal);
        return resolved.Contains('%', StringComparison.Ordinal) ? null : resolved;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Account discovery for {Domain}: {Source} {Outcome} ({Detail}, {CandidateCount} candidate(s)).")]
    private static partial void LogStep(ILogger logger, string domain, DiscoverySource source, DiscoveryStepOutcome outcome, string detail, int candidateCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account discovery for {Domain} finished: {CandidateCount} candidate(s), provider {ProviderId}, {ElapsedMs} ms.")]
    private static partial void LogCompleted(ILogger logger, string domain, int candidateCount, string providerId, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MX lookup for {Domain} failed ({ErrorType}).")]
    private static partial void LogMxFailed(ILogger logger, string domain, string errorType);
}
