//! Provider presets compiled into the program (docs/providers/presets.md). Every entry is validated: hosts must lie inside
//! the provider's host suffixes defined in code, so a tampered bundle cannot redirect credentials.
use chrono::NaiveDate;
use mailmonitor_core::{
    account_setup::{DiscoveryNote, PresetIncomingServer, ProviderPreset, ProviderPresetCatalog, email},
    accounts::{AuthenticationKind, MailProtocol, ServerEndpoint, TransportSecurity},
};
use serde::Deserialize;
use std::{collections::HashSet, time::Duration};
use url::Url;

const SUPPORTED_SCHEMA_VERSION: i64 = 1;
const MAX_PRESET_BYTES: usize = 1024 * 1024;
const EMBEDDED: &str = include_str!("../../../../../src/MailMonitor.Infrastructure/Resources/provider-presets.json");

/// A preset whose identifier is not listed here is rejected.
fn allowed_host_suffix(preset_id: &str) -> Option<&'static str> {
    Some(match preset_id {
        "outlook-com" | "microsoft-365" => "office365.com",
        "gmail" | "google-workspace" => "gmail.com",
        "yahoo" => "mail.yahoo.com",
        "icloud" => "mail.me.com",
        "gmx" => "gmx.net",
        "gmx-com" => "gmx.com",
        "fastmail" => "fastmail.com",
        "seznam" => "seznam.cz",
        _ => return None,
    })
}

#[derive(Debug, thiserror::Error)]
#[error("The provider preset bundle is invalid: {0}")]
pub struct PresetBundleError(&'static str);

pub struct EmbeddedPresetCatalog {
    presets: Vec<ProviderPreset>,
}
impl ProviderPresetCatalog for EmbeddedPresetCatalog {
    fn presets(&self) -> &[ProviderPreset] {
        &self.presets
    }
}
impl EmbeddedPresetCatalog {
    pub fn new() -> Result<Self, PresetBundleError> {
        Self::from_json(EMBEDDED).map(|(catalog, _)| catalog)
    }

    /// Invalid entries are dropped with a warning and returned as reasons.
    fn from_json(json: &str) -> Result<(Self, Vec<&'static str>), PresetBundleError> {
        if json.len() > MAX_PRESET_BYTES {
            return Err(PresetBundleError("it exceeds the size limit"));
        }
        let bundle: Bundle = serde_json::from_str(json).map_err(|_| PresetBundleError("it is not valid JSON"))?;
        let providers = bundle
            .providers
            .filter(|_| bundle.schema_version == SUPPORTED_SCHEMA_VERSION)
            .ok_or(PresetBundleError("unsupported schema version or no providers"))?;
        let mut presets: Vec<ProviderPreset> = Vec::new();
        let mut rejected = Vec::new();
        let mut domains = HashSet::new();
        for entry in providers {
            let id: String = entry.id.iter().flat_map(|i| i.chars()).take(64).collect();
            let preset = materialize(entry).and_then(|preset| {
                if presets.iter().any(|p| p.id == preset.id) {
                    return Err("duplicate id");
                }
                // Domains stay claimed even when the entry is rejected.
                if preset.domains.iter().filter(|d| !domains.insert((*d).clone())).count() > 0 {
                    return Err("domain already claimed by another preset");
                }
                Ok(preset)
            });
            match preset {
                Ok(preset) => presets.push(preset),
                Err(reason) => {
                    let id: String = id.chars().filter(|c| c.is_ascii_alphanumeric() || *c == '-').collect();
                    tracing::warn!(preset_id = id, reason, "Provider preset rejected");
                    rejected.push(reason);
                }
            }
        }
        Ok((Self { presets }, rejected))
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Bundle {
    #[serde(default)]
    schema_version: i64,
    #[serde(default, rename = "bundleVersion")]
    _bundle_version: i64,
    providers: Option<Vec<Entry>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Entry {
    id: Option<String>,
    display_name: Option<String>,
    domains: Option<Vec<String>>,
    mx_suffixes: Option<Vec<String>>,
    incoming: Option<Vec<ServerEntry>>,
    #[serde(rename = "oauthRegistrationId")]
    oauth_registration_id: Option<String>,
    #[serde(default)]
    requires_app_password: bool,
    help_url: Option<String>,
    notes: Option<Vec<String>>,
    sources: Option<Vec<String>>,
    verified_on: Option<String>,
    #[serde(default)]
    verified: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct ServerEntry {
    protocol: Option<String>,
    host: Option<String>,
    #[serde(default)]
    port: i32,
    security: Option<String>,
    auth: Option<Vec<String>>,
    username: Option<String>,
    #[serde(default)]
    default: bool,
    min_poll_seconds: Option<u32>,
}

fn materialize(entry: Entry) -> Result<ProviderPreset, &'static str> {
    let id = entry.id.unwrap_or_default();
    let host_suffix = allowed_host_suffix(&id).ok_or("unknown preset id")?;
    let display_name = entry.display_name.filter(|n| !n.trim().is_empty()).ok_or("missing display name")?.trim().to_owned();
    let domains = entry.domains.unwrap_or_default();
    let domains: Option<Vec<_>> = domains.iter().map(|d| email::normalize_host_name(d)).collect();
    let domains = domains.ok_or("invalid domain")?;
    let mx_suffixes: Option<Vec<_>> = entry
        .mx_suffixes
        .unwrap_or_default()
        .iter()
        .map(|raw| match raw.strip_prefix('.') {
            Some(suffix) => email::normalize_host_name(suffix).map(|s| format!(".{s}")),
            None => email::normalize_host_name(raw),
        })
        .collect();
    let mx_suffixes = mx_suffixes.ok_or("invalid MX suffix")?;
    if domains.is_empty() && mx_suffixes.is_empty() {
        return Err("preset has neither domains nor MX suffixes");
    }
    let oauth_registration_id = entry.oauth_registration_id.map(|i| i.trim().to_owned()).filter(|i| !i.is_empty());
    let mut incoming_servers = entry
        .incoming
        .unwrap_or_default()
        .into_iter()
        .map(|server| materialize_server(server, host_suffix, oauth_registration_id.is_some()))
        .collect::<Result<Vec<_>, _>>()?;
    if incoming_servers.is_empty() {
        return Err("no incoming servers");
    }
    incoming_servers.sort_by_key(|s| !s.is_default);
    let verified_on = entry
        .verified_on
        .filter(|d| d.len() == 10)
        .and_then(|d| NaiveDate::parse_from_str(&d, "%Y-%m-%d").ok())
        .ok_or("invalid verifiedOn")?;
    let source_urls = entry.sources.unwrap_or_default();
    if source_urls.is_empty() || !source_urls.iter().all(|s| is_https_url(s)) {
        return Err("sources must be https URLs");
    }
    if entry.help_url.as_deref().is_some_and(|h| !is_https_url(h)) {
        return Err("helpUrl must be an https URL");
    }
    let notes: Option<Vec<_>> = entry.notes.unwrap_or_default().iter().map(|n| DiscoveryNote::from_key(n)).collect();
    Ok(ProviderPreset {
        id,
        display_name,
        domains,
        mx_suffixes,
        incoming_servers,
        oauth_registration_id,
        requires_app_password: entry.requires_app_password,
        help_url: entry.help_url,
        notes: notes.ok_or("unknown note key")?,
        verified_on,
        source_urls,
        is_verified: entry.verified,
    })
}

fn materialize_server(entry: ServerEntry, host_suffix: &str, has_oauth: bool) -> Result<PresetIncomingServer, &'static str> {
    let protocol = match entry.protocol.as_deref() {
        Some("imap") => MailProtocol::Imap,
        Some("pop3") => MailProtocol::Pop3,
        _ => return Err("unsupported protocol"),
    };
    let security = match entry.security.as_deref() {
        Some("tls") => TransportSecurity::ImplicitTls,
        Some("starttls") => TransportSecurity::StartTlsRequired,
        // There is deliberately no "none" or "auto".
        _ => return Err("unsupported security"),
    };
    let host = email::normalize_host_name(entry.host.as_deref().unwrap_or_default())
        .filter(|h| email::is_same_or_subdomain(h, host_suffix))
        .ok_or("host not allowed for this preset")?;
    if !(1..=65535).contains(&entry.port) {
        return Err("invalid port");
    }
    let mut authentication = Vec::new();
    for method in entry.auth.unwrap_or_default() {
        let kind = match method.as_str() {
            "oauth2" if has_oauth => AuthenticationKind::OAuth2,
            "oauth2" => return Err("oauth2 without oauthRegistrationId"),
            "app-password" => AuthenticationKind::AppPassword,
            "password" => AuthenticationKind::Password,
            _ => return Err("unsupported auth method"),
        };
        if !authentication.contains(&kind) {
            authentication.push(kind);
        }
    }
    if authentication.is_empty() {
        return Err("no auth methods");
    }
    let user_name_template = entry
        .username
        .filter(|u| matches!(u.as_str(), "%EMAILADDRESS%" | "%EMAILLOCALPART%"))
        .ok_or("unsupported username template")?;
    if entry.min_poll_seconds.is_some_and(|s| s > 86_400) {
        return Err("invalid minPollSeconds");
    }
    Ok(PresetIncomingServer {
        protocol,
        endpoint: ServerEndpoint { host, port: entry.port, security },
        authentication,
        user_name_template,
        is_default: entry.default,
        minimum_poll_interval: entry.min_poll_seconds.filter(|s| *s > 0).map(|s| Duration::from_secs(s.into())),
    })
}

fn is_https_url(value: &str) -> bool {
    Url::parse(value).is_ok_and(|u| u.scheme() == "https" && u.username().is_empty() && u.password().is_none())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn embedded() -> EmbeddedPresetCatalog {
        EmbeddedPresetCatalog::new().unwrap()
    }

    #[test]
    fn embedded_bundle_loads_every_preset_without_rejections() {
        let (catalog, rejected) = EmbeddedPresetCatalog::from_json(EMBEDDED).unwrap();
        assert_eq!(
            catalog.presets.iter().map(|p| p.id.as_str()).collect::<Vec<_>>(),
            [
                "outlook-com",
                "microsoft-365",
                "gmail",
                "google-workspace",
                "yahoo",
                "icloud",
                "gmx",
                "gmx-com",
                "fastmail",
                "seznam"
            ]
        );
        assert!(rejected.is_empty(), "{rejected:?}");
        for preset in &catalog.presets {
            assert!(preset.is_verified);
            assert!(!preset.source_urls.is_empty());
            assert!(preset.source_urls.iter().all(|u| u.starts_with("https://")));
            assert!(preset.incoming_servers.iter().all(|s| s.endpoint.security == TransportSecurity::ImplicitTls));
        }
    }

    #[test]
    fn finds_presets_by_exact_domain_case_insensitively() {
        let catalog = embedded();
        for (domain, expected) in [
            ("gmail.com", Some("gmail")),
            ("GoogleMail.COM", Some("gmail")),
            ("hotmail.com", Some("outlook-com")),
            ("seznam.cz", Some("seznam")),
            ("email.cz", Some("seznam")),
            ("gmx.de", Some("gmx")),
            ("gmx.com", Some("gmx-com")),
            ("me.com", Some("icloud")),
            ("example.com", None),
            ("sub.gmail.com", None),
        ] {
            assert_eq!(catalog.find_by_domain(domain).map(|p| p.id.as_str()), expected, "{domain}");
        }
    }

    #[test]
    fn finds_presets_by_mx_host() {
        let catalog = embedded();
        for (host, expected) in [
            ("contoso-com.mail.protection.outlook.com", Some("microsoft-365")),
            ("contoso-com.o-v1.mx.microsoft", Some("microsoft-365")),
            ("eur.olc.protection.outlook.com", Some("outlook-com")),
            ("smtp.google.com", Some("google-workspace")),
            ("aspmx.l.google.com", Some("google-workspace")),
            ("alt1.aspmx.l.google.com", Some("google-workspace")),
            ("gmail-smtp-in.l.google.com", Some("gmail")),
            ("mx1.seznam.cz", Some("seznam")),
            ("mx00.emig.gmx.net", Some("gmx")),
            ("mx01.gmx.net", Some("gmx-com")),
            ("in2-smtp.messagingengine.com", Some("fastmail")),
            ("mx02.mail.icloud.com", Some("icloud")),
            ("mail.protection.outlook.com", None),
            ("mail.protection.outlook.com.evil.example", None),
            ("notsmtp.google.com.example", None),
            ("mx.example.net", None),
        ] {
            assert_eq!(catalog.find_by_mx_host(host).map(|p| p.id.as_str()), expected, "{host}");
        }
    }

    #[test]
    fn preset_details_match_the_verified_documentation() {
        let catalog = embedded();
        let seznam = catalog.find("seznam").unwrap();
        let pop: Vec<_> = seznam.incoming_servers.iter().filter(|s| s.protocol == MailProtocol::Pop3).collect();
        assert_eq!(pop.len(), 1);
        assert_eq!(
            pop[0].endpoint,
            ServerEndpoint { host: "pop3.seznam.cz".into(), port: 995, security: TransportSecurity::ImplicitTls }
        );
        assert_eq!(pop[0].minimum_poll_interval, Some(Duration::from_secs(300)));
        assert!(!pop[0].authentication.contains(&AuthenticationKind::OAuth2));
        assert_eq!(seznam.incoming_servers[0].protocol, MailProtocol::Imap);

        let icloud = catalog.find("icloud").unwrap();
        assert_eq!(icloud.incoming_servers.len(), 1);
        assert_eq!(icloud.incoming_servers[0].user_name_template, "%EMAILLOCALPART%");
        assert_eq!(icloud.incoming_servers[0].authentication, [AuthenticationKind::AppPassword]);

        let outlook = catalog.find("outlook-com").unwrap();
        assert!(outlook.incoming_servers.iter().all(|s| s.authentication == [AuthenticationKind::OAuth2]));
        assert_eq!(outlook.oauth_registration_id.as_deref(), Some("microsoft"));
        assert_eq!(outlook.verified_on, NaiveDate::from_ymd_opt(2026, 12, 9).unwrap());
    }

    fn bundle(provider: &str) -> String {
        format!(r#"{{ "schemaVersion": 1, "bundleVersion": 1, "providers": [ {provider} ] }}"#)
    }
    fn provider(id: &str, host: &str, security: &str, auth: &str) -> String {
        format!(
            r#"{{ "id": "{id}", "displayName": "X", "domains": [ "gmx.net" ], "mxSuffixes": [],
            "incoming": [ {{ "protocol": "imap", "host": "{host}", "port": 993, "security": "{security}", "auth": [ "{auth}" ], "username": "%EMAILADDRESS%", "default": true }} ],
            "requiresAppPassword": false, "notes": [], "sources": [ "https://example.org/source" ], "verifiedOn": "2026-12-09", "verified": true }}"#
        )
    }

    #[test]
    fn valid_custom_bundle_loads_and_keeps_the_unverified_flag() {
        let valid = provider("gmx", "imap.gmx.net", "tls", "password");
        let (catalog, _) = EmbeddedPresetCatalog::from_json(&bundle(&valid)).unwrap();
        assert_eq!(catalog.presets.len(), 1);
        assert_eq!(catalog.presets[0].id, "gmx");

        let unverified = valid.replace("\"verified\": true", "\"verified\": false");
        let (catalog, _) = EmbeddedPresetCatalog::from_json(&bundle(&unverified)).unwrap();
        assert!(!catalog.presets[0].is_verified);
    }

    #[test]
    fn tampered_entries_are_rejected() {
        for (id, host, security, auth) in [
            ("gmx", "imap.attacker.example", "tls", "password"),
            ("gmx", "192.0.2.1", "tls", "password"),
            ("gmx", "imap.gmx.net", "none", "password"),
            ("gmx", "imap.gmx.net", "auto", "password"),
            ("gmx", "imap.gmx.net", "tls", "oauth2"),
            ("gmx", "imap.gmx.net", "tls", "ntlm"),
            ("unknown-provider", "imap.gmx.net", "tls", "password"),
        ] {
            let (catalog, rejected) = EmbeddedPresetCatalog::from_json(&bundle(&provider(id, host, security, auth))).unwrap();
            assert!(catalog.presets.is_empty(), "{id} {host} {security} {auth}");
            assert_eq!(rejected.len(), 1);
        }
    }

    #[test]
    fn invalid_bundles_fail_closed() {
        for json in [
            r#"{ "schemaVersion": 2, "providers": [] }"#,
            r#"{ "schemaVersion": 1, "providers": [] /* comment */ }"#,
            r#"{ "schemaVersion": 1, "providers": [], "unexpected": true }"#,
            "not json",
        ] {
            assert!(EmbeddedPresetCatalog::from_json(json).is_err(), "{json}");
        }
    }
}
