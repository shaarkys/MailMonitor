//! Discovery pipeline of ADR 0015: shipped presets, OAuth registry domains, MX detection and HTTPS autoconfig in parallel,
//! the opt-in Mozilla ISPDB, and unverified guesses when nothing was found.
//!
//! Every answer is untrusted: plaintext entries are dropped, OAuth is offered only for hosts the registry allows, and
//! redirects stay on https and on the queried domain. Logs contain only the domain and outcomes.
mod autoconfig;
pub mod dns;
mod fetcher;
pub mod http;
mod presets;
#[cfg(test)]
pub(crate) mod test_support;
#[cfg(test)]
mod tests;

pub use presets::{EmbeddedPresetCatalog, PresetBundleError};

use async_trait::async_trait;
use autoconfig::AutoconfigServer;
use dns::MxResolver;
use fetcher::FetchError;
use http::HttpTransport;
use mailmonitor_core::{
    CancellationToken,
    account_setup::*,
    accounts::{AuthenticationKind, MailProtocol, ServerEndpoint, TransportSecurity},
    authentication::{OAuthProviderRegistration, OAuthProviderRegistry},
};
use std::{collections::HashSet, sync::Arc, time::Duration};
use tokio::time::{Instant, timeout_at};
use url::Url;

pub const MAX_CANDIDATES: usize = 16;
const AUTOCONFIG_PATH: &str = "/mail/config-v1.1.xml";
const WELL_KNOWN_PATH: &str = "/.well-known/autoconfig/mail/config-v1.1.xml";
const ISPDB_HOST: &str = "autoconfig.thunderbird.net";

pub struct AccountDiscovery {
    http: Arc<dyn HttpTransport>,
    mx: Arc<dyn MxResolver>,
    presets: Arc<dyn ProviderPresetCatalog>,
    registry: Arc<dyn OAuthProviderRegistry>,
}

#[derive(Default)]
struct StageResult {
    steps: Vec<DiscoveryStep>,
    candidates: Vec<DiscoveredConfiguration>,
    matched_preset: Option<ProviderPreset>,
}
impl StageResult {
    fn step(step: DiscoveryStep) -> Self {
        Self { steps: vec![step], ..Default::default() }
    }
}

fn step(
    source: DiscoverySource,
    target: &str,
    outcome: DiscoveryStepOutcome,
    detail: impl Into<Option<DiscoveryStepDetail>>,
) -> DiscoveryStep {
    DiscoveryStep { source, target: target.to_owned(), outcome, detail: detail.into(), candidate_count: 0 }
}

fn found(source: DiscoverySource, target: &str, candidate_count: usize) -> DiscoveryStep {
    DiscoveryStep { candidate_count, ..step(source, target, DiscoveryStepOutcome::Found, None) }
}

fn skipped(source: DiscoverySource, target: &str, allowed: bool, reason: DiscoveryStepDetail) -> DiscoveryStep {
    let detail = if allowed { reason } else { DiscoveryStepDetail::DisabledByOptions };
    step(source, target, DiscoveryStepOutcome::Skipped, detail)
}

#[async_trait]
impl AccountDiscoveryService for AccountDiscovery {
    async fn discover(
        &self,
        email_address: &str,
        options: &AccountDiscoveryOptions,
        cancel: &CancellationToken,
    ) -> Result<AccountDiscoveryResult, DiscoveryError> {
        if options.timeout.is_zero() || options.timeout > AccountDiscoveryOptions::MAX_TIMEOUT {
            return Err(DiscoveryError::InvalidTimeout);
        }
        let address = email::normalize(email_address).ok_or(DiscoveryError::InvalidAddress)?;
        // Dropping the pipeline cancels its requests.
        tokio::select! {
            biased;
            () = cancel.cancelled() => Err(DiscoveryError::Cancelled),
            result = self.run(&address, options) => Ok(result),
        }
    }
}

impl AccountDiscovery {
    pub fn new(
        http: Arc<dyn HttpTransport>,
        mx: Arc<dyn MxResolver>,
        presets: Arc<dyn ProviderPresetCatalog>,
        registry: Arc<dyn OAuthProviderRegistry>,
    ) -> Self {
        Self { http, mx, presets, registry }
    }

    async fn run(&self, address: &NormalizedEmailAddress, options: &AccountDiscoveryOptions) -> AccountDiscoveryResult {
        let started = Instant::now();
        let domain = address.domain.as_str();
        let mut candidates = Vec::new();

        let preset = self.presets.find_by_domain(domain);
        let preset_candidates =
            preset.map(|p| self.preset_candidates(p, DiscoverySource::BuiltInPreset, address, None)).unwrap_or_default();
        let registration = self.registry.find_by_email_domain(&address.address());
        let covered_by_preset = |r: &OAuthProviderRegistration| {
            preset.and_then(|p| p.oauth_registration_id.as_deref()).is_some_and(|id| id.eq_ignore_ascii_case(&r.id))
        };
        let from_registry = registration
            .as_ref()
            .filter(|r| !covered_by_preset(r))
            .map(|r| api_candidates(r, DiscoverySource::OAuthRegistry, None, None))
            .unwrap_or_default();
        let known = |source, is_known, count| match is_known {
            true => found(source, domain, count),
            false => step(source, domain, DiscoveryStepOutcome::NotFound, None),
        };
        let mut steps = vec![
            known(DiscoverySource::BuiltInPreset, preset.is_some(), preset_candidates.len()),
            known(DiscoverySource::OAuthRegistry, registration.is_some(), from_registry.len()),
        ];
        candidates.extend(preset_candidates);
        candidates.extend(from_registry);

        let mut mx_preset = None;
        if preset.is_some_and(|p| p.is_verified) {
            // A verified preset answers authoritatively; no need to disclose the domain to anyone.
            let reason = DiscoveryStepDetail::NotNeededVerifiedPreset;
            steps.push(skipped(DiscoverySource::MxHeuristic, domain, options.allow_mx_lookup, reason));
            steps.push(skipped(DiscoverySource::DomainAutoconfig, domain, options.allow_domain_autoconfig, reason));
            steps.push(skipped(DiscoverySource::Ispdb, ISPDB_HOST, options.allow_ispdb_lookup, reason));
        } else {
            let deadline = started + options.timeout;
            let (mx, autoconfig) = tokio::join!(
                self.mx_stage(address, options.allow_mx_lookup, deadline),
                self.autoconfig_stage(address, options, deadline),
            );
            let answered = !mx.candidates.is_empty() || !autoconfig.candidates.is_empty();
            mx_preset = mx.matched_preset;
            steps.extend(mx.steps);
            steps.extend(autoconfig.steps);
            candidates.extend(mx.candidates);
            candidates.extend(autoconfig.candidates);
            if !options.allow_ispdb_lookup || answered {
                let reason = DiscoveryStepDetail::NotNeededEarlierSource;
                steps.push(skipped(DiscoverySource::Ispdb, ISPDB_HOST, options.allow_ispdb_lookup, reason));
            } else if Instant::now() >= deadline {
                steps.push(step(DiscoverySource::Ispdb, ISPDB_HOST, DiscoveryStepOutcome::TimedOut, None));
            } else {
                let ispdb = self.ispdb_stage(address, deadline).await;
                steps.extend(ispdb.steps);
                candidates.extend(ispdb.candidates);
            }
        }

        if candidates.is_empty() {
            candidates = guesses(address);
            steps.push(known(DiscoverySource::Guess, !candidates.is_empty(), candidates.len()));
        } else {
            steps.push(skipped(DiscoverySource::Guess, domain, true, DiscoveryStepDetail::NotNeededEarlierSource));
        }
        let candidates = self.order_and_recommend(candidates, &mut steps);

        let recognized = preset.or(mx_preset.as_ref());
        let preset_registration =
            || recognized.and_then(|p| p.oauth_registration_id.as_deref()).and_then(|id| self.registry.find(id));
        let oauth_registration_id = registration.or_else(preset_registration).map(|r| r.id.clone());
        for step in &steps {
            let detail = step.detail.map(|d| d.to_string()).unwrap_or_default();
            tracing::debug!(domain, source = ?step.source, outcome = ?step.outcome, detail, candidates = step.candidate_count, "Account discovery step");
        }
        tracing::info!(
            domain,
            candidates = candidates.len(),
            provider = recognized.map_or("-", |p| p.id.as_str()),
            elapsed_ms = started.elapsed().as_millis() as u64,
            "Account discovery finished"
        );
        AccountDiscoveryResult {
            email_address: address.address(),
            domain: domain.to_owned(),
            candidates,
            recognized_provider_id: recognized.map(|p| p.id.clone()),
            oauth_registration_id,
            steps,
        }
    }

    async fn mx_stage(&self, address: &NormalizedEmailAddress, allowed: bool, deadline: Instant) -> StageResult {
        const SOURCE: DiscoverySource = DiscoverySource::MxHeuristic;
        let domain = address.domain.as_str();
        let result = |outcome, detail| StageResult::step(step(SOURCE, domain, outcome, detail));
        if !allowed {
            return result(DiscoveryStepOutcome::Skipped, Some(DiscoveryStepDetail::DisabledByOptions));
        }
        let limit = deadline.min(Instant::now() + dns::QUERY_TIMEOUT);
        let mut records = match timeout_at(limit, self.mx.resolve_mx(domain)).await {
            Err(_) => return result(DiscoveryStepOutcome::TimedOut, None),
            Ok(Err(error)) => {
                tracing::warn!(domain, code = error.0, "MX lookup failed");
                return result(DiscoveryStepOutcome::Failed, Some(DiscoveryStepDetail::DnsError));
            }
            Ok(Ok(records)) => records,
        };
        records.sort_by_key(|r| r.preference);
        // DNS answers are untrusted; a null MX (".", RFC 7505) is not a valid host.
        let hosts: Vec<String> = records.iter().filter_map(|r| email::normalize_host_name(&r.host)).collect();
        if hosts.is_empty() {
            return result(DiscoveryStepOutcome::NotFound, None);
        }
        let Some(preset) = hosts.iter().find_map(|h| self.presets.find_by_mx_host(h)) else {
            return result(DiscoveryStepOutcome::NotFound, Some(DiscoveryStepDetail::MxNoKnownProvider));
        };
        let candidates = self.preset_candidates(preset, SOURCE, address, Some(DiscoveryNote::DetectedByMx));
        StageResult { steps: vec![found(SOURCE, domain, candidates.len())], candidates, matched_preset: Some(preset.clone()) }
    }

    async fn autoconfig_stage(
        &self,
        address: &NormalizedEmailAddress,
        options: &AccountDiscoveryOptions,
        deadline: Instant,
    ) -> StageResult {
        let domain = address.domain.as_str();
        if !options.allow_domain_autoconfig {
            let reason = DiscoveryStepDetail::DisabledByOptions;
            return StageResult::step(skipped(DiscoverySource::DomainAutoconfig, domain, false, reason));
        }
        let query =
            options.send_email_address_to_autoconfig.then(|| format!("emailaddress={}", escape_query_value(&address.address())));
        let mut result = StageResult::default();
        for (source, target) in [
            (DiscoverySource::DomainAutoconfig, format!("https://autoconfig.{domain}{AUTOCONFIG_PATH}")),
            (DiscoverySource::WellKnownAutoconfig, format!("https://{domain}{WELL_KNOWN_PATH}")),
        ] {
            if !result.candidates.is_empty() {
                result.steps.push(skipped(source, &target, true, DiscoveryStepDetail::NotNeededEarlierSource));
                continue;
            }
            // Redirects may stay within the e-mail domain only.
            let allowed = |host: &str| email::is_same_or_subdomain(host, domain);
            let note = DiscoveryNote::DomainAsserted;
            let fetched = self.fetch_document(source, &target, query.as_deref(), address, note, allowed, deadline).await;
            result.steps.extend(fetched.steps);
            result.candidates.extend(fetched.candidates);
        }
        result
    }

    async fn ispdb_stage(&self, address: &NormalizedEmailAddress, deadline: Instant) -> StageResult {
        // Domain only, never the address.
        let target = format!("https://{ISPDB_HOST}/v1.1/{}", address.domain);
        let allowed = |host: &str| host == ISPDB_HOST;
        self.fetch_document(DiscoverySource::Ispdb, &target, None, address, DiscoveryNote::ThirdPartyDatabase, allowed, deadline)
            .await
    }

    #[allow(clippy::too_many_arguments)]
    async fn fetch_document(
        &self,
        source: DiscoverySource,
        target: &str,
        query: Option<&str>,
        address: &NormalizedEmailAddress,
        provenance: DiscoveryNote,
        is_redirect_host_allowed: impl Fn(&str) -> bool + Send,
        deadline: Instant,
    ) -> StageResult {
        let result = |outcome, detail| StageResult::step(step(source, target, outcome, detail));
        let Ok(mut url) = Url::parse(target) else {
            return result(DiscoveryStepOutcome::Failed, Some(DiscoveryStepDetail::NetworkError));
        };
        url.set_query(query);
        let xml = match fetcher::get_xml(self.http.as_ref(), url, is_redirect_host_allowed, deadline).await {
            Ok(xml) => xml,
            Err(FetchError::TimedOut) => return result(DiscoveryStepOutcome::TimedOut, None),
            Err(FetchError::NotFound(status)) => {
                return result(DiscoveryStepOutcome::NotFound, Some(DiscoveryStepDetail::HttpStatus(status)));
            }
            Err(FetchError::Failed(detail)) => return result(DiscoveryStepOutcome::Failed, Some(detail)),
            Err(FetchError::Rejected(detail)) => return result(DiscoveryStepOutcome::Rejected, Some(detail)),
        };
        let mut document = match autoconfig::parse(&xml, &address.domain) {
            Ok(document) => document,
            Err(reason) => return result(DiscoveryStepOutcome::Rejected, Some(reason)),
        };
        document.servers.sort_by_key(|s| (s.protocol != MailProtocol::Imap, s.security != TransportSecurity::ImplicitTls));
        let mut warnings = document.warnings;
        let candidates: Vec<_> = document
            .servers
            .into_iter()
            .filter_map(|server| self.server_candidate(server, source, address, provenance, &mut warnings))
            .collect();
        let mut steps = vec![if candidates.is_empty() {
            step(source, target, DiscoveryStepOutcome::Rejected, DiscoveryStepDetail::NoUsableServers)
        } else {
            found(source, target, candidates.len())
        }];
        let mut seen = HashSet::new();
        warnings.retain(|w| seen.insert(*w));
        steps.extend(warnings.into_iter().map(|w| step(source, target, DiscoveryStepOutcome::Rejected, w)));
        StageResult { steps, candidates, matched_preset: None }
    }

    fn server_candidate(
        &self,
        server: AutoconfigServer,
        source: DiscoverySource,
        address: &NormalizedEmailAddress,
        provenance: DiscoveryNote,
        warnings: &mut Vec<DiscoveryStepDetail>,
    ) -> Option<DiscoveredConfiguration> {
        let mut authentication = Vec::new();
        let mut registration = None;
        if server.oauth2 {
            // OAuth only through a registry entry that already allows this exact host (token audience guard).
            registration = self.registry.registrations().into_iter().find(|r| is_oauth_allowed(r, server.protocol, &server.host));
            match registration {
                Some(_) => authentication.push(AuthenticationKind::OAuth2),
                None => warnings.push(DiscoveryStepDetail::OAuthNotInRegistry),
            }
        }
        if server.password {
            // Microsoft-hosted mailboxes: never ask for the account password, whatever the file says.
            if self.presets.is_oauth_only_host(&server.host) {
                warnings.push(DiscoveryStepDetail::PasswordRefusedForOAuthOnlyHost);
            } else {
                authentication.push(AuthenticationKind::Password);
            }
        }
        if authentication.is_empty() {
            return None;
        }
        let outside = !email::is_same_or_subdomain(&server.host, &address.domain) && !self.is_verified_preset_host(&server.host);
        let mut notes = vec![provenance];
        if outside {
            notes.push(DiscoveryNote::HostOutsideEmailDomain);
        }
        if server.security == TransportSecurity::StartTlsRequired {
            notes.push(DiscoveryNote::StartTlsOnly);
        }
        add_oauth_notes(&mut notes, registration.as_deref(), server.protocol);
        Some(DiscoveredConfiguration {
            supported_authentication: authentication,
            oauth_registration_id: registration.map(|r| r.id.clone()),
            user_name: server.user_name_template.as_deref().and_then(|t| resolve_user_name(t, address)),
            user_name_template: server.user_name_template,
            notes,
            is_host_outside_email_domain: outside,
            server: Some(ServerEndpoint { host: server.host, port: server.port.into(), security: server.security }),
            ..proposal(source, server.protocol)
        })
    }

    fn preset_candidates(
        &self,
        preset: &ProviderPreset,
        source: DiscoverySource,
        address: &NormalizedEmailAddress,
        extra_note: Option<DiscoveryNote>,
    ) -> Vec<DiscoveredConfiguration> {
        let registration = preset.oauth_registration_id.as_deref().and_then(|id| self.registry.find(id));
        let mut result = Vec::new();
        if let Some(registration) = &registration {
            for mut api in api_candidates(registration, source, Some(&preset.id), extra_note) {
                api.is_verified &= preset.is_verified;
                result.push(api);
            }
        }
        for server in &preset.incoming_servers {
            let registration = registration.as_deref().filter(|r| {
                server.authentication.contains(&AuthenticationKind::OAuth2)
                    && is_oauth_allowed(r, server.protocol, &server.endpoint.host)
            });
            let mut authentication = server.authentication.clone();
            authentication.retain(|k| *k != AuthenticationKind::OAuth2 || registration.is_some());
            if authentication.is_empty() {
                continue;
            }
            let mut notes = preset.notes.clone();
            notes.extend(extra_note);
            if !preset.is_verified {
                notes.push(DiscoveryNote::UnverifiedPreset);
            }
            if server.endpoint.security == TransportSecurity::StartTlsRequired {
                notes.push(DiscoveryNote::StartTlsOnly);
            }
            add_oauth_notes(&mut notes, registration, server.protocol);
            let mut seen = HashSet::new();
            notes.retain(|n| seen.insert(*n));
            result.push(DiscoveredConfiguration {
                server: Some(server.endpoint.clone()),
                oauth_registration_id: registration.map(|r| r.id.clone()),
                user_name_template: Some(server.user_name_template.clone()),
                user_name: resolve_user_name(&server.user_name_template, address),
                preset_id: Some(preset.id.clone()),
                requires_app_password: preset.requires_app_password && authentication.contains(&AuthenticationKind::AppPassword),
                supported_authentication: authentication,
                help_url: preset.help_url.clone(),
                notes,
                minimum_poll_interval: server.minimum_poll_interval,
                is_verified: preset.is_verified,
                ..proposal(source, server.protocol)
            });
        }
        result
    }

    fn order_and_recommend(
        &self,
        mut candidates: Vec<DiscoveredConfiguration>,
        steps: &mut Vec<DiscoveryStep>,
    ) -> Vec<DiscoveredConfiguration> {
        candidates.sort_by_key(|c| source_rank(c.source));
        let mut seen = HashSet::new();
        let mut ordered = Vec::new();
        for candidate in candidates {
            let target = match &candidate.server {
                Some(s) => format!("{}|{}|{:?}", s.host, s.port, s.security),
                None => format!("api|{}", candidate.oauth_registration_id.as_deref().unwrap_or_default()),
            };
            if !seen.insert((candidate.protocol, target.to_ascii_lowercase())) {
                continue;
            }
            if ordered.len() == MAX_CANDIDATES {
                let detail = DiscoveryStepDetail::CandidateLimitReached;
                steps.push(step(candidate.source, "-", DiscoveryStepOutcome::Rejected, detail));
                break;
            }
            ordered.push(candidate);
        }
        if let Some(best) = ordered.iter_mut().find(|c| self.is_recommendable(c)) {
            best.recommended = true;
        }
        ordered
    }

    fn is_recommendable(&self, candidate: &DiscoveredConfiguration) -> bool {
        use DiscoverySource::*;
        let needs_verification = matches!(candidate.source, BuiltInPreset | OAuthRegistry | MxHeuristic);
        if candidate.source == Guess || candidate.is_host_outside_email_domain || (needs_verification && !candidate.is_verified) {
            return false;
        }
        if candidate.supported_authentication.iter().any(|k| *k != AuthenticationKind::OAuth2) {
            return true;
        }
        // OAuth-only proposals are usable only when this build has a client registration.
        let registration = candidate.oauth_registration_id.as_deref().and_then(|id| self.registry.find(id));
        registration.is_some_and(|r| {
            r.is_configured() && r.find_resource(candidate.protocol).is_some_and(|resource| !resource.requires_broad_scope)
        })
    }

    fn is_verified_preset_host(&self, host: &str) -> bool {
        let presets = self.presets.presets().iter().filter(|p| p.is_verified);
        presets.flat_map(|p| &p.incoming_servers).any(|s| s.endpoint.host.eq_ignore_ascii_case(host))
    }
}

fn source_rank(source: DiscoverySource) -> u8 {
    match source {
        DiscoverySource::BuiltInPreset | DiscoverySource::OAuthRegistry => 0,
        DiscoverySource::MxHeuristic => 1,
        DiscoverySource::DomainAutoconfig | DiscoverySource::WellKnownAutoconfig => 2,
        DiscoverySource::SrvRecord => 3,
        DiscoverySource::Ispdb => 4,
        DiscoverySource::Guess => 5,
    }
}

/// An unverified proposal without details.
fn proposal(source: DiscoverySource, protocol: MailProtocol) -> DiscoveredConfiguration {
    DiscoveredConfiguration {
        source,
        protocol,
        server: None,
        supported_authentication: vec![],
        oauth_registration_id: None,
        user_name_template: None,
        user_name: None,
        preset_id: None,
        requires_app_password: false,
        help_url: None,
        notes: vec![],
        minimum_poll_interval: None::<Duration>,
        is_verified: false,
        is_host_outside_email_domain: false,
        recommended: false,
    }
}

fn api_candidates(
    registration: &OAuthProviderRegistration,
    source: DiscoverySource,
    preset_id: Option<&str>,
    extra_note: Option<DiscoveryNote>,
) -> Vec<DiscoveredConfiguration> {
    let protocols = registration.resources.iter().flat_map(|r| &r.protocols).copied();
    protocols
        .filter(|p| matches!(p, MailProtocol::MicrosoftGraph | MailProtocol::GmailApi))
        .map(|protocol| {
            let mut notes: Vec<_> = extra_note.into_iter().collect();
            add_oauth_notes(&mut notes, Some(registration), protocol);
            DiscoveredConfiguration {
                supported_authentication: vec![AuthenticationKind::OAuth2],
                oauth_registration_id: Some(registration.id.clone()),
                preset_id: preset_id.map(str::to_owned),
                notes,
                is_verified: registration.is_built_in,
                ..proposal(source, protocol)
            }
        })
        .collect()
}

/// Implicit TLS only; never a STARTTLS or plaintext guess.
fn guesses(address: &NormalizedEmailAddress) -> Vec<DiscoveredConfiguration> {
    [(MailProtocol::Imap, "imap", 993), (MailProtocol::Pop3, "pop", 995)]
        .into_iter()
        .filter_map(|(protocol, prefix, port)| {
            let host = email::normalize_host_name(&format!("{prefix}.{}", address.domain))?;
            Some(DiscoveredConfiguration {
                server: Some(ServerEndpoint { host, port, security: TransportSecurity::ImplicitTls }),
                supported_authentication: vec![AuthenticationKind::Password, AuthenticationKind::AppPassword],
                user_name_template: Some("%EMAILADDRESS%".into()),
                user_name: Some(address.address()),
                notes: vec![DiscoveryNote::GuessRequiresConnectionTest],
                ..proposal(DiscoverySource::Guess, protocol)
            })
        })
        .collect()
}

fn add_oauth_notes(notes: &mut Vec<DiscoveryNote>, registration: Option<&OAuthProviderRegistration>, protocol: MailProtocol) {
    let Some(registration) = registration else {
        return;
    };
    if !registration.is_configured() {
        notes.push(DiscoveryNote::OAuthNotConfigured);
    }
    if registration.find_resource(protocol).is_some_and(|r| r.requires_broad_scope) {
        notes.push(DiscoveryNote::OAuthBroadScope);
    }
}

fn is_oauth_allowed(registration: &OAuthProviderRegistration, protocol: MailProtocol, host: &str) -> bool {
    registration.find_resource(protocol).is_some_and(|r| r.allowed_hosts.iter().any(|h| h.eq_ignore_ascii_case(host)))
}

/// `None` when the template is empty or other placeholders remain.
fn resolve_user_name(template: &str, address: &NormalizedEmailAddress) -> Option<String> {
    let resolved = template
        .replace("%EMAILADDRESS%", &address.address())
        .replace("%EMAILLOCALPART%", &address.local_part)
        .replace("%EMAILDOMAIN%", &address.domain);
    (!template.trim().is_empty() && !resolved.contains('%')).then_some(resolved)
}

/// RFC 3986: everything except unreserved characters is percent-encoded.
fn escape_query_value(value: &str) -> String {
    let mut result = String::with_capacity(value.len());
    for byte in value.bytes() {
        if byte.is_ascii_alphanumeric() || b"-._~".contains(&byte) {
            result.push(byte.into());
        } else {
            result.push_str(&format!("%{byte:02X}"));
        }
    }
    result
}
