use super::test_support::*;
use super::*;
use crate::test_log;
use AuthenticationKind::{AppPassword, OAuth2, Password};
use MailProtocol::{GmailApi, Imap, MicrosoftGraph, Pop3};

const AUTOCONFIG_URL: &str = "https://autoconfig.example.com/mail/config-v1.1.xml";
const WELL_KNOWN_URL: &str = "https://example.com/.well-known/autoconfig/mail/config-v1.1.xml";
const ISPDB_URL: &str = "https://autoconfig.thunderbird.net/v1.1/example.com";

fn defaults() -> AccountDiscoveryOptions {
    AccountDiscoveryOptions::default()
}
fn with_ispdb() -> AccountDiscoveryOptions {
    AccountDiscoveryOptions { allow_ispdb_lookup: true, ..defaults() }
}
async fn run(harness: &DiscoveryHarness, address: &str, options: AccountDiscoveryOptions) -> AccountDiscoveryResult {
    harness.service.discover(address, &options, &CancellationToken::new()).await.unwrap()
}
async fn example(harness: &DiscoveryHarness) -> AccountDiscoveryResult {
    run(harness, "user@example.com", defaults()).await
}
fn first_step(result: &AccountDiscoveryResult, source: DiscoverySource) -> &DiscoveryStep {
    result.steps.iter().find(|s| s.source == source).unwrap()
}
fn detail(result: &AccountDiscoveryResult, source: DiscoverySource) -> Option<DiscoveryStepDetail> {
    first_step(result, source).detail
}
fn protocols(result: &AccountDiscoveryResult) -> Vec<MailProtocol> {
    result.candidates.iter().map(|c| c.protocol).collect()
}
fn tls(host: &str, port: i32) -> Option<ServerEndpoint> {
    Some(ServerEndpoint { host: host.into(), port, security: TransportSecurity::ImplicitTls })
}
fn imap_ssl(host: &str) -> Vec<String> {
    vec![server("imap", host, 993, "SSL")]
}
fn host(candidate: &DiscoveredConfiguration) -> &str {
    candidate.server.as_ref().map_or("", |s| &s.host)
}

// Validation

#[tokio::test]
async fn malformed_addresses_fail_without_echoing_the_input() {
    for input in ["not-an-address", "secret.person@[192.0.2.1]", ""] {
        let harness = DiscoveryHarness::new();
        let error = harness.service.discover(input, &defaults(), &CancellationToken::new()).await.unwrap_err();
        assert_eq!(error, DiscoveryError::InvalidAddress);
        assert!(!error.to_string().contains("secret.person"));
        assert!(harness.http.requests().is_empty());
    }
}

#[tokio::test]
async fn invalid_timeouts_are_rejected() {
    for seconds in [0, 121] {
        let options = AccountDiscoveryOptions { timeout: Duration::from_secs(seconds), ..defaults() };
        let result = DiscoveryHarness::new().service.discover("user@example.com", &options, &CancellationToken::new()).await;
        assert_eq!(result.unwrap_err(), DiscoveryError::InvalidTimeout);
    }
}

// Presets and registry

#[tokio::test]
async fn verified_preset_answers_without_any_network_lookup() {
    let harness = DiscoveryHarness::with([microsoft(None), google(Some("client-id"))]);
    let result = run(&harness, "Someone@GMAIL.com", with_ispdb()).await;

    assert!(harness.http.requests().is_empty());
    assert!(harness.mx.queries.lock().unwrap().is_empty());
    assert_eq!(result.email_address, "Someone@gmail.com");
    assert_eq!(result.domain, "gmail.com");
    assert_eq!(result.recognized_provider_id.as_deref(), Some("gmail"));
    assert_eq!(result.oauth_registration_id.as_deref(), Some("google"));
    assert_eq!(protocols(&result), [GmailApi, Imap, Pop3]);
    assert!(result.candidates.iter().all(|c| c.source == DiscoverySource::BuiltInPreset && c.is_verified));
    assert_eq!(result.candidates.iter().map(|c| c.recommended).collect::<Vec<_>>(), [true, false, false]);

    let imap = &result.candidates[1];
    assert_eq!(imap.server, tls("imap.gmail.com", 993));
    assert_eq!(imap.supported_authentication, [OAuth2, AppPassword]);
    assert_eq!(imap.oauth_registration_id.as_deref(), Some("google"));
    assert!(imap.requires_app_password);
    assert_eq!(imap.help_url.as_deref(), Some("https://support.google.com/accounts/answer/185833"));
    assert_eq!(imap.user_name.as_deref(), Some("Someone@gmail.com"));
    assert!(imap.notes.contains(&DiscoveryNote::OAuthBroadScope));
    for source in [DiscoverySource::MxHeuristic, DiscoverySource::DomainAutoconfig, DiscoverySource::Ispdb] {
        assert_eq!(detail(&result, source), Some(DiscoveryStepDetail::NotNeededVerifiedPreset));
    }
}

#[tokio::test]
async fn oauth_only_provider_without_client_registration_is_not_recommended() {
    let result = run(&DiscoveryHarness::new(), "user@hotmail.com", defaults()).await;
    assert_eq!(result.recognized_provider_id.as_deref(), Some("outlook-com"));
    assert_eq!(result.oauth_registration_id.as_deref(), Some("microsoft"));
    assert_eq!(protocols(&result), [MicrosoftGraph, Imap, Pop3]);
    for candidate in &result.candidates {
        assert_eq!(candidate.supported_authentication, [OAuth2]);
        assert!(candidate.notes.contains(&DiscoveryNote::OAuthNotConfigured));
        assert!(!candidate.recommended);
    }
}

#[tokio::test]
async fn configured_microsoft_registration_recommends_graph() {
    let result = run(&DiscoveryHarness::with([microsoft(Some("client-id"))]), "user@outlook.com", defaults()).await;
    let first = &result.candidates[0];
    assert_eq!((first.protocol, first.server.as_ref(), first.recommended), (MicrosoftGraph, None, true));
    assert!(result.candidates[1].notes.contains(&DiscoveryNote::OutlookEnableImapPop));
}

#[tokio::test]
async fn oauth_is_dropped_when_the_registry_lacks_the_presets_registration() {
    let result = run(&DiscoveryHarness::new(), "uzivatel@seznam.cz", defaults()).await;
    assert_eq!(result.oauth_registration_id, None);
    let imap = &result.candidates[0];
    assert_eq!(imap.protocol, Imap);
    assert_eq!(imap.supported_authentication, [AppPassword, Password]);
    assert_eq!(imap.oauth_registration_id, None);
    assert!(imap.recommended);
    let pop = &result.candidates[1];
    assert_eq!(pop.minimum_poll_interval, Some(Duration::from_secs(300)));
    assert!(!pop.requires_app_password);
}

#[tokio::test]
async fn upper_case_preset_domain_is_recognized_without_network_access() {
    let harness = DiscoveryHarness::new();
    let result = run(&harness, "uzivatel@SEZNAM.CZ", defaults()).await;
    assert_eq!(result.recognized_provider_id.as_deref(), Some("seznam"));
    assert!(harness.http.requests().is_empty());
    assert_eq!(protocols(&result), [Imap, Pop3]);
    let imap = &result.candidates[0];
    assert_eq!(host(imap), "imap.seznam.cz");
    assert_eq!(imap.user_name.as_deref(), Some("uzivatel@seznam.cz"));
    assert!(!imap.supported_authentication.contains(&OAuth2));
    assert!(imap.recommended);
    assert_eq!(result.candidates[1].minimum_poll_interval, Some(Duration::from_secs(300)));
}

#[tokio::test]
async fn username_template_uses_the_local_part_for_icloud() {
    let result = run(&DiscoveryHarness::new(), "john.appleseed@icloud.com", defaults()).await;
    assert_eq!(result.candidates.len(), 1);
    let imap = &result.candidates[0];
    assert_eq!(imap.user_name_template.as_deref(), Some("%EMAILLOCALPART%"));
    assert_eq!(imap.user_name.as_deref(), Some("john.appleseed"));
    assert!(imap.notes.contains(&DiscoveryNote::ICloudNoPop));
}

#[tokio::test]
async fn registry_email_domains_map_to_registrations() {
    let harness = DiscoveryHarness::new();
    let live = run(&harness, "a@live.com", defaults()).await;
    let googlemail = run(&harness, "a@googlemail.com", defaults()).await;
    assert_eq!(live.oauth_registration_id.as_deref(), Some("microsoft"));
    assert_eq!(googlemail.oauth_registration_id.as_deref(), Some("google"));
    assert_eq!(first_step(&live, DiscoverySource::OAuthRegistry).outcome, DiscoveryStepOutcome::Found);
}

#[tokio::test]
async fn registry_only_domain_yields_api_candidates_and_continues_discovery() {
    let mut corp = microsoft(Some("client-id"));
    corp.id = "corp".into();
    corp.email_domains = vec!["example.com".into()];
    corp.is_built_in = false;
    let harness = DiscoveryHarness::with([corp]);
    harness.http.xml(AUTOCONFIG_URL, &imap_ssl("imap.example.com"));

    let result = example(&harness).await;
    assert_eq!(result.oauth_registration_id.as_deref(), Some("corp"));
    assert_eq!(result.recognized_provider_id, None);
    let api = &result.candidates[0];
    assert_eq!((api.source, api.protocol), (DiscoverySource::OAuthRegistry, MicrosoftGraph));
    assert!(!api.is_verified && !api.recommended);
    assert!(result.candidates.iter().any(|c| c.source == DiscoverySource::DomainAutoconfig));
}

// Domain autoconfig

#[tokio::test]
async fn domain_autoconfig_is_https_only_and_sends_no_address_by_default() {
    let harness = DiscoveryHarness::new();
    let local = "%EMAILLOCALPART%";
    harness.http.xml(
        AUTOCONFIG_URL,
        &[
            server("pop3", "pop.example.com", 995, "SSL"),
            server_with("imap", "imap.example.com", 143, "STARTTLS", "password-cleartext", local),
            server_with("imap", "imap.example.com", 993, "SSL", "password-cleartext", local),
        ],
    );
    let result = example(&harness).await;
    assert_eq!(harness.http.requests(), [Url::parse(AUTOCONFIG_URL).unwrap()]);

    // IMAP before POP3, implicit TLS before STARTTLS.
    let [first, second, third] = &result.candidates[..] else { panic!("{:?}", result.candidates) };
    assert_eq!(first.server, tls("imap.example.com", 993));
    assert_eq!(first.user_name.as_deref(), Some("user"));
    assert_eq!(first.source, DiscoverySource::DomainAutoconfig);
    assert_eq!(first.supported_authentication, [Password]);
    assert!(!first.is_verified && first.recommended);
    assert!(first.notes.contains(&DiscoveryNote::DomainAsserted));
    assert_eq!(second.server.as_ref().unwrap().security, TransportSecurity::StartTlsRequired);
    assert!(second.notes.contains(&DiscoveryNote::StartTlsOnly) && !second.recommended);
    assert_eq!(third.protocol, Pop3);

    assert_eq!(first_step(&result, DiscoverySource::DomainAutoconfig).outcome, DiscoveryStepOutcome::Found);
    let not_needed = Some(DiscoveryStepDetail::NotNeededEarlierSource);
    assert_eq!(detail(&result, DiscoverySource::WellKnownAutoconfig), not_needed);
    assert_eq!(detail(&result, DiscoverySource::Ispdb), Some(DiscoveryStepDetail::DisabledByOptions));
    assert_eq!(first_step(&result, DiscoverySource::Guess).outcome, DiscoveryStepOutcome::Skipped);
}

#[tokio::test]
async fn internationalized_domains_are_queried_in_punycode_only() {
    let harness = DiscoveryHarness::new();
    harness.http.xml("https://autoconfig.xn--bcher-kva.example/mail/config-v1.1.xml", &imap_ssl("imap.xn--bcher-kva.example"));
    let result = run(&harness, "jan@BÜCHER.example", defaults()).await;
    assert_eq!(result.domain, "xn--bcher-kva.example");
    assert_eq!(result.email_address, "jan@xn--bcher-kva.example");
    assert_eq!(*harness.mx.queries.lock().unwrap(), ["xn--bcher-kva.example"]);
    assert!(harness.http.hosts().iter().all(|h| h.contains("xn--bcher-kva.example")));
    let candidate = &result.candidates[0];
    assert_eq!(host(candidate), "imap.xn--bcher-kva.example");
    assert!(!candidate.is_host_outside_email_domain && candidate.recommended);
}

#[tokio::test]
async fn well_known_location_is_tried_after_the_autoconfig_host() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(WELL_KNOWN_URL, &imap_ssl("mail.example.com"));
    let result = example(&harness).await;
    assert_eq!(harness.http.requests().iter().map(Url::as_str).collect::<Vec<_>>(), [AUTOCONFIG_URL, WELL_KNOWN_URL]);
    let first = first_step(&result, DiscoverySource::DomainAutoconfig);
    assert_eq!(first.outcome, DiscoveryStepOutcome::NotFound);
    assert_eq!(first.detail.unwrap().to_string(), "http-status-404");
    assert_eq!(result.candidates[0].source, DiscoverySource::WellKnownAutoconfig);
}

#[tokio::test]
async fn email_address_parameter_is_sent_only_when_opted_in() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(WELL_KNOWN_URL, &imap_ssl("imap.example.com"));
    let options = AccountDiscoveryOptions { send_email_address_to_autoconfig: true, ..defaults() };
    let result = run(&harness, "user@example.com", options).await;
    assert_eq!(harness.http.requests().len(), 2);
    assert!(harness.http.requests().iter().all(|r| r.query() == Some("emailaddress=user%40example.com")));
    assert!(result.steps.iter().all(|s| !s.target.contains("user")));
}

#[tokio::test]
async fn plain_only_autoconfig_offers_nothing_but_unrecommended_guesses() {
    let harness = DiscoveryHarness::new();
    let plain = [server("imap", "imap.example.com", 143, "plain"), server("pop3", "pop.example.com", 110, "plain")];
    harness.http.xml(AUTOCONFIG_URL, &plain);
    let result = example(&harness).await;
    for expected in [DiscoveryStepDetail::PlainSocketDropped, DiscoveryStepDetail::NoUsableServers] {
        assert!(result.steps.iter().any(|s| s.source == DiscoverySource::DomainAutoconfig && s.detail == Some(expected)));
    }
    for candidate in &result.candidates {
        assert_eq!(candidate.source, DiscoverySource::Guess);
        assert!(!candidate.recommended);
        assert!(candidate.notes.contains(&DiscoveryNote::GuessRequiresConnectionTest));
    }
    let servers: Vec<_> = result.candidates.iter().map(|c| c.server.clone()).collect();
    assert_eq!(servers, [tls("imap.example.com", 993), tls("pop.example.com", 995)]);
}

#[tokio::test]
async fn autoconfig_oauth_is_offered_only_for_hosts_the_registry_allows() {
    let harness = DiscoveryHarness::new();
    let oauth = |host| server_with("imap", host, 993, "SSL", "OAuth2", "%EMAILADDRESS%");
    harness.http.xml(AUTOCONFIG_URL, &[oauth("outlook.office365.com"), oauth("imap.example.com")]);
    let result = example(&harness).await;
    assert_eq!(result.candidates.len(), 1);
    let office = &result.candidates[0];
    assert_eq!((office.source, host(office)), (DiscoverySource::DomainAutoconfig, "outlook.office365.com"));
    assert_eq!(office.oauth_registration_id.as_deref(), Some("microsoft"));
    assert!(!office.is_host_outside_email_domain); // a verified preset host
    assert!(result.steps.iter().any(|s| s.detail == Some(DiscoveryStepDetail::OAuthNotInRegistry)));
}

#[tokio::test]
async fn hosts_outside_the_email_domain_are_flagged_and_not_recommended() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(AUTOCONFIG_URL, &imap_ssl("imap.hoster.example.net"));
    let result = example(&harness).await;
    assert_eq!(result.candidates.len(), 1);
    let candidate = &result.candidates[0];
    assert!(candidate.is_host_outside_email_domain && !candidate.recommended);
    assert!(candidate.notes.contains(&DiscoveryNote::HostOutsideEmailDomain));
}

#[tokio::test]
async fn unsafe_response_bodies_are_rejected() {
    let valid = document(&imap_ssl("imap.example.com"));
    let dtd = r#"<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><clientConfig>&e;</clientConfig>"#;
    let invalid_utf8 = [b"<clientConfig>".as_slice(), &[0xC3, 0x28], b"</clientConfig>"].concat();
    for (content_type, body, expected) in [
        ("text/html", valid.clone().into_bytes(), DiscoveryStepDetail::NotXml),
        ("application/xml; charset=iso-8859-1", valid.into_bytes(), DiscoveryStepDetail::InvalidEncoding),
        ("application/xml", vec![0; fetcher::MAX_RESPONSE_BYTES + 10], DiscoveryStepDetail::TooLarge),
        ("text/xml", dtd.as_bytes().to_vec(), DiscoveryStepDetail::DtdProhibited),
        ("text/xml", invalid_utf8, DiscoveryStepDetail::InvalidEncoding),
    ] {
        let harness = DiscoveryHarness::new();
        harness.http.body(AUTOCONFIG_URL, content_type, body);
        let result = example(&harness).await;
        let step = first_step(&result, DiscoverySource::DomainAutoconfig);
        assert_eq!((step.outcome, step.detail), (DiscoveryStepOutcome::Rejected, Some(expected)));
    }
}

#[tokio::test]
async fn accepted_content_types_and_byte_order_mark() {
    for content_type in ["application/xml", "Text/XML; charset=\"UTF-8\"", "application/autoconfig+xml;charset=us-ascii"] {
        let harness = DiscoveryHarness::new();
        harness.http.body(AUTOCONFIG_URL, content_type, format!("\u{feff}{}", document(&imap_ssl("imap.example.com"))));
        let result = example(&harness).await;
        assert_eq!(first_step(&result, DiscoverySource::DomainAutoconfig).outcome, DiscoveryStepOutcome::Found, "{content_type}");
    }
}

// Redirects

#[tokio::test]
async fn https_redirects_within_the_domain_are_followed() {
    for (location, target, status) in [
        ("https://config.example.com/mail/config-v1.1.xml", "https://config.example.com/mail/config-v1.1.xml", 301),
        ("/v2/config.xml", "https://autoconfig.example.com/v2/config.xml", 307),
    ] {
        let harness = DiscoveryHarness::new();
        harness.http.redirect(AUTOCONFIG_URL, location, status);
        harness.http.xml(target, &imap_ssl("imap.example.com"));
        let result = example(&harness).await;
        assert_eq!(first_step(&result, DiscoverySource::DomainAutoconfig).outcome, DiscoveryStepOutcome::Found);
        assert_eq!(harness.http.requests().len(), 2);
    }
}

#[tokio::test]
async fn unsafe_redirects_are_not_followed() {
    for (location, expected) in [
        ("http://autoconfig.example.com/mail/config-v1.1.xml", DiscoveryStepDetail::RedirectNotHttps),
        ("https://user:pw@autoconfig.example.com/x.xml", DiscoveryStepDetail::RedirectNotHttps),
        ("https://attacker.example.net/config.xml", DiscoveryStepDetail::RedirectForeignHost),
        ("https://example.com.attacker.example/config.xml", DiscoveryStepDetail::RedirectForeignHost),
    ] {
        let harness = DiscoveryHarness::new();
        harness.http.redirect(AUTOCONFIG_URL, location, 302);
        let result = example(&harness).await;
        let step = first_step(&result, DiscoverySource::DomainAutoconfig);
        assert_eq!((step.outcome, step.detail), (DiscoveryStepOutcome::Rejected, Some(expected)));
        assert!(harness.http.requests().iter().all(|r| r.scheme() == "https"));
        assert!(harness.http.hosts().iter().all(|h| !h.contains("attacker")));
    }
}

#[tokio::test]
async fn redirect_chains_are_limited() {
    let harness = DiscoveryHarness::new();
    let url = |n: u32| format!("https://autoconfig.example.com/{n}");
    harness.http.redirect(AUTOCONFIG_URL, &url(1), 302);
    for n in 1..4 {
        harness.http.redirect(&url(n), &url(n + 1), 302);
    }
    harness.http.xml(&url(4), &imap_ssl("imap.example.com"));
    let result = example(&harness).await;
    assert_eq!(detail(&result, DiscoverySource::DomainAutoconfig), Some(DiscoveryStepDetail::TooManyRedirects));
    assert!(harness.http.requests().iter().all(|r| r.path() != "/4"));
}

// ISPDB

#[tokio::test]
async fn ispdb_is_off_by_default() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(ISPDB_URL, &imap_ssl("imap.example.com"));
    let result = example(&harness).await;
    assert!(!harness.http.hosts().iter().any(|h| h == ISPDB_HOST));
    assert_eq!(detail(&result, DiscoverySource::Ispdb), Some(DiscoveryStepDetail::DisabledByOptions));
}

#[tokio::test]
async fn ispdb_opt_in_sends_only_the_domain() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(ISPDB_URL, &imap_ssl("imap.example.com"));
    let options = AccountDiscoveryOptions { send_email_address_to_autoconfig: true, ..with_ispdb() };
    let result = run(&harness, "user@example.com", options).await;
    let requests = harness.http.requests();
    let ispdb: Vec<_> = requests.iter().filter(|r| r.host_str() == Some(ISPDB_HOST)).map(Url::as_str).collect();
    assert_eq!(ispdb, [ISPDB_URL]);
    assert_eq!(result.candidates.len(), 1);
    assert_eq!(result.candidates[0].source, DiscoverySource::Ispdb);
    assert!(result.candidates[0].notes.contains(&DiscoveryNote::ThirdPartyDatabase));
}

#[tokio::test]
async fn ispdb_is_skipped_when_the_domain_answered() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(AUTOCONFIG_URL, &imap_ssl("imap.example.com"));
    let result = run(&harness, "user@example.com", with_ispdb()).await;
    assert!(!harness.http.hosts().iter().any(|h| h == ISPDB_HOST));
    assert_eq!(detail(&result, DiscoverySource::Ispdb), Some(DiscoveryStepDetail::NotNeededEarlierSource));
}

// MX

#[tokio::test]
async fn mx_detects_google_workspace() {
    let harness = DiscoveryHarness::with([google(Some("client-id"))]);
    harness.mx_answers(MxAnswer::Hosts(vec!["smtp.google.com."]));
    let result = example(&harness).await;
    assert_eq!(*harness.mx.queries.lock().unwrap(), ["example.com"]);
    assert_eq!(result.recognized_provider_id.as_deref(), Some("google-workspace"));
    assert_eq!(result.oauth_registration_id.as_deref(), Some("google"));
    assert_eq!(protocols(&result), [GmailApi, Imap, Pop3]);
    for candidate in &result.candidates {
        assert_eq!(candidate.source, DiscoverySource::MxHeuristic);
        assert_eq!(candidate.preset_id.as_deref(), Some("google-workspace"));
        assert!(candidate.notes.contains(&DiscoveryNote::DetectedByMx));
    }
    assert!(result.candidates[0].recommended);
}

#[tokio::test]
async fn mx_detects_microsoft_365_and_outranks_autoconfig() {
    let harness = DiscoveryHarness::new();
    harness.mx_answers(MxAnswer::Hosts(vec!["example-com.mail.protection.outlook.com"]));
    harness.http.xml(AUTOCONFIG_URL, &imap_ssl("imap.example.com"));
    let result = example(&harness).await;
    assert_eq!(result.recognized_provider_id.as_deref(), Some("microsoft-365"));
    assert_eq!(result.oauth_registration_id.as_deref(), Some("microsoft"));
    let mx = DiscoverySource::MxHeuristic;
    assert_eq!(result.candidates.iter().map(|c| c.source).collect::<Vec<_>>(), [mx, mx, mx, DiscoverySource::DomainAutoconfig]);
    // Microsoft is OAuth-only and there is no client ID, so the domain's own server is the usable recommendation.
    assert!(result.candidates[3].recommended);
}

#[tokio::test]
async fn autoconfig_password_for_a_microsoft_host_is_dropped_and_never_recommended() {
    let harness = DiscoveryHarness::new();
    harness.mx_answers(MxAnswer::Hosts(vec!["example-com.mail.protection.outlook.com"]));
    let both = "OAuth2</authentication><authentication>password-cleartext";
    harness.http.xml(
        AUTOCONFIG_URL,
        &[
            server_with("imap", "outlook.office365.com", 993, "SSL", both, "%EMAILADDRESS%"),
            server("pop3", "outlook.office365.com", 995, "SSL"),
        ],
    );
    let result = example(&harness).await;
    assert!(!result.candidates.is_empty());
    let office = result.candidates.iter().filter(|c| host(c) == "outlook.office365.com");
    assert!(office.into_iter().all(|c| c.supported_authentication == [OAuth2]));
    assert!(result.steps.iter().any(|s| s.source == DiscoverySource::DomainAutoconfig
        && s.outcome == DiscoveryStepOutcome::Rejected
        && s.detail == Some(DiscoveryStepDetail::PasswordRefusedForOAuthOnlyHost)));
}

#[tokio::test]
async fn ispdb_password_for_a_microsoft_host_is_dropped() {
    let harness = DiscoveryHarness::new();
    harness.http.xml(ISPDB_URL, &imap_ssl("outlook.office365.com"));
    let result = run(&harness, "user@example.com", with_ispdb()).await;
    assert!(result.candidates.iter().all(|c| host(c) != "outlook.office365.com"));
}

#[tokio::test]
async fn unknown_or_invalid_mx_hosts_select_nothing() {
    let harness = DiscoveryHarness::new();
    harness.mx_answers(MxAnswer::Hosts(vec![".", "192.0.2.1", "mx.example.net"]));
    let result = example(&harness).await;
    assert_eq!(result.recognized_provider_id, None);
    assert_eq!(detail(&result, DiscoverySource::MxHeuristic), Some(DiscoveryStepDetail::MxNoKnownProvider));
}

#[tokio::test]
async fn mx_failure_is_reported_and_discovery_continues() {
    let harness = DiscoveryHarness::new();
    harness.mx_answers(MxAnswer::Fail);
    let result = example(&harness).await;
    let step = first_step(&result, DiscoverySource::MxHeuristic);
    assert_eq!((step.outcome, step.detail), (DiscoveryStepOutcome::Failed, Some(DiscoveryStepDetail::DnsError)));
    assert!(result.candidates.iter().all(|c| c.source == DiscoverySource::Guess));
}

#[tokio::test]
async fn network_lookups_can_be_disabled() {
    let harness = DiscoveryHarness::new();
    let options = AccountDiscoveryOptions { allow_domain_autoconfig: false, allow_mx_lookup: false, ..defaults() };
    let result = run(&harness, "user@example.com", options).await;
    assert!(harness.http.requests().is_empty());
    assert!(harness.mx.queries.lock().unwrap().is_empty());
    let disabled = Some(DiscoveryStepDetail::DisabledByOptions);
    assert_eq!(detail(&result, DiscoverySource::MxHeuristic), disabled);
    assert_eq!(detail(&result, DiscoverySource::DomainAutoconfig), disabled);
    assert_eq!(result.candidates.len(), 2);
}

// Network failures, cancellation and timeouts

#[tokio::test]
async fn network_errors_are_reported_as_failed_steps() {
    let harness = DiscoveryHarness::new();
    harness.http.route(AUTOCONFIG_URL, Answer::Fail);
    harness.http.status(WELL_KNOWN_URL, 500);
    let result = example(&harness).await;
    assert_eq!(detail(&result, DiscoverySource::DomainAutoconfig), Some(DiscoveryStepDetail::NetworkError));
    let well_known = first_step(&result, DiscoverySource::WellKnownAutoconfig);
    assert_eq!(well_known.detail.unwrap().to_string(), "http-status-500");
    assert_eq!(well_known.outcome, DiscoveryStepOutcome::Failed);
}

#[tokio::test(start_paused = true)]
async fn caller_cancellation_ends_the_run() {
    let harness = DiscoveryHarness::new();
    harness.http.route(AUTOCONFIG_URL, Answer::Hang);
    let cancel = CancellationToken::new();
    let (service, token) = (harness.service.clone(), cancel.clone());
    let task = tokio::spawn(async move { service.discover("user@example.com", &defaults(), &token).await });
    while harness.http.requests().is_empty() {
        tokio::task::yield_now().await;
    }
    cancel.cancel();
    assert_eq!(task.await.unwrap().unwrap_err(), DiscoveryError::Cancelled);
}

#[tokio::test]
async fn already_cancelled_token_fails_before_any_lookup() {
    let harness = DiscoveryHarness::new();
    let cancel = CancellationToken::new();
    cancel.cancel();
    let result = harness.service.discover("user@example.com", &defaults(), &cancel).await;
    assert_eq!(result.unwrap_err(), DiscoveryError::Cancelled);
    assert!(harness.http.requests().is_empty());
}

#[tokio::test(start_paused = true)]
async fn overall_timeout_returns_partial_results() {
    let harness = DiscoveryHarness::new();
    harness.http.route(AUTOCONFIG_URL, Answer::Hang);
    harness.mx_answers(MxAnswer::Hang);
    let started = Instant::now();
    let options = AccountDiscoveryOptions { timeout: Duration::from_secs(3), ..with_ispdb() };
    let result = run(&harness, "user@example.com", options).await;
    assert!(started.elapsed() < Duration::from_secs(4));
    for source in [
        DiscoverySource::MxHeuristic,
        DiscoverySource::DomainAutoconfig,
        DiscoverySource::WellKnownAutoconfig,
        DiscoverySource::Ispdb,
    ] {
        assert_eq!(first_step(&result, source).outcome, DiscoveryStepOutcome::TimedOut, "{source:?}");
    }
    // Nothing is requested after the budget is used up.
    assert_eq!(harness.http.requests().len(), 1);
    assert!(result.candidates.iter().all(|c| c.source == DiscoverySource::Guess));
}

#[tokio::test(start_paused = true)]
async fn per_request_timeout_moves_on_to_the_next_source() {
    let harness = DiscoveryHarness::new();
    harness.http.route(AUTOCONFIG_URL, Answer::Hang);
    harness.http.xml(WELL_KNOWN_URL, &imap_ssl("imap.example.com"));
    let started = Instant::now();
    let result = example(&harness).await;
    assert!((10..11).contains(&started.elapsed().as_secs()));
    assert_eq!(first_step(&result, DiscoverySource::DomainAutoconfig).outcome, DiscoveryStepOutcome::TimedOut);
    assert_eq!(first_step(&result, DiscoverySource::WellKnownAutoconfig).outcome, DiscoveryStepOutcome::Found);
}

// Transparency and privacy

#[tokio::test]
async fn steps_are_complete_and_logs_never_contain_the_address() {
    test_log::start();
    let harness = DiscoveryHarness::new();
    harness.http.xml(AUTOCONFIG_URL, &imap_ssl("imap.example.com"));
    let options = AccountDiscoveryOptions { send_email_address_to_autoconfig: true, ..defaults() };
    let result = run(&harness, "private.person@example.com", options).await;

    use DiscoverySource::*;
    assert_eq!(
        result.steps.iter().map(|s| s.source).collect::<Vec<_>>(),
        [BuiltInPreset, OAuthRegistry, MxHeuristic, DomainAutoconfig, WellKnownAutoconfig, Ispdb, Guess]
    );
    assert!(result.steps.iter().all(|s| !s.target.contains("private.person") && !s.target.contains('?')));
    let text = test_log::lines_of("mailmonitor_setup::discovery");
    assert!(!text.contains("private.person"), "{text}");
    assert!(text.contains("example.com"), "{text}");
}

#[tokio::test]
async fn candidate_count_is_capped_and_duplicates_removed() {
    let harness = DiscoveryHarness::new();
    let servers: Vec<_> = (1..=40).map(|i| server("imap", &format!("imap{}.example.com", i % 20), 993, "SSL")).collect();
    harness.http.xml(AUTOCONFIG_URL, &servers);
    let result = example(&harness).await;
    assert_eq!(result.candidates.len(), MAX_CANDIDATES);
    assert_eq!(result.candidates.iter().map(host).collect::<HashSet<_>>().len(), MAX_CANDIDATES);
    assert!(result.steps.iter().any(|s| s.detail == Some(DiscoveryStepDetail::CandidateLimitReached)));
}

#[test]
fn username_templates_are_resolved() {
    let address = NormalizedEmailAddress { local_part: "user".into(), domain: "example.com".into() };
    for (template, expected) in [
        ("%EMAILADDRESS%", Some("user@example.com")),
        ("%EMAILLOCALPART%", Some("user")),
        ("%EMAILLOCALPART%@%EMAILDOMAIN%", Some("user@example.com")),
        ("fixed-login", Some("fixed-login")),
        ("%REALNAME%", None),
        ("", None),
    ] {
        assert_eq!(resolve_user_name(template, &address).as_deref(), expected);
    }
}
