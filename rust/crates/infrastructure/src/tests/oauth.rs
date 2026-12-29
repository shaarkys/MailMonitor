use super::{Log, paths};
use crate::oauth::*;
use mailmonitor_core::{accounts::*, authentication::*, configuration::AppConfiguration};
use std::{
    fs,
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    },
};
use tempfile::TempDir;
use url::Url;

const MICROSOFT_CLIENT_ID: &str = "11111111-2222-3333-4444-555555555555";

struct Setup {
    temp: TempDir,
    log: Log,
}
impl Setup {
    fn new() -> Self {
        let temp = tempfile::tempdir().unwrap();
        fs::create_dir_all(temp.path().join("config")).unwrap();
        Self { temp, log: Log::start() }
    }
    fn loader(&self) -> OAuthRegistryLoader {
        OAuthRegistryLoader::new(&paths(self.temp.path()))
    }
    fn load(&self) -> OAuthRegistrySnapshot {
        self.loader().load(None)
    }
    fn load_with(&self, custom: Vec<OAuthProviderRegistration>) -> OAuthRegistrySnapshot {
        self.loader().load(Some(&configuration(custom)))
    }
    fn release(&self, providers: &str) {
        let content = format!("{{ \"providers\": [ {providers} ] }}");
        fs::write(paths(self.temp.path()).release_oauth_overrides_file(), content).unwrap();
    }
    fn developer(&self, content: &str) {
        fs::write(paths(self.temp.path()).local_oauth_overrides_file(), content).unwrap();
    }
}

fn configuration(custom: Vec<OAuthProviderRegistration>) -> AppConfiguration {
    AppConfiguration { custom_oauth_registrations: custom, ..Default::default() }
}
fn url(text: &str) -> Url {
    Url::parse(text).unwrap()
}
fn ids(snapshot: &OAuthRegistrySnapshot) -> Vec<&str> {
    snapshot.registrations.iter().map(|r| r.id.as_str()).collect()
}
fn resource() -> OAuthResource {
    OAuthResource {
        id: "imap".into(),
        protocols: vec![MailProtocol::Imap],
        allowed_hosts: vec!["imap.example.org".into()],
        scopes: OAuthScopeSets { read_only: vec!["mail".into()], manage: vec!["mail".into()] },
        requires_broad_scope: false,
    }
}
fn custom(id: &str) -> OAuthProviderRegistration {
    OAuthProviderRegistration {
        id: id.into(),
        display_name: "Custom".into(),
        client_kind: OAuthClientKind::NativeAppPkce,
        client_id: Some("abc".into()),
        client_secret: None,
        authority: None,
        tenant: None,
        account_types: OAuthAccountTypes::BOTH,
        authorization_endpoint: Some(url("https://login.example.org/auth")),
        token_endpoint: Some(url("https://login.example.org/token")),
        revocation_endpoint: None,
        redirect_uris: vec![url("http://127.0.0.1")],
        resources: vec![resource()],
        email_domains: vec!["example.org".into()],
        is_built_in: true, // must be forced to false
    }
}

#[test]
fn built_in_entries_match_the_documented_values() {
    let snapshot = Setup::new().load();
    assert_eq!(ids(&snapshot), ["microsoft", "google"]);
    assert!(snapshot.registrations.iter().all(|r| r.is_built_in && !r.is_configured()));

    let microsoft = snapshot.find("microsoft").unwrap();
    assert_eq!(microsoft.client_kind, OAuthClientKind::Msal);
    assert_eq!(microsoft.authority.as_deref(), Some("https://login.microsoftonline.com/common"));
    assert_eq!(microsoft.account_types, OAuthAccountTypes::BOTH);
    assert_eq!(microsoft.redirect_uris, [url("http://localhost")]); // the broker URI needs a client ID
    assert_eq!(microsoft.email_domains, ["outlook.com", "hotmail.com", "live.com", "msn.com"]);
    let graph = microsoft.find_resource(MailProtocol::MicrosoftGraph).unwrap();
    assert_eq!((graph.id.as_str(), graph.allowed_hosts.as_slice()), ("graph", ["graph.microsoft.com".to_owned()].as_slice()));
    assert_eq!(graph.scopes.for_mode(AccessMode::ReadOnly), ["https://graph.microsoft.com/Mail.Read"]);
    assert_eq!(graph.scopes.for_mode(AccessMode::Manage), ["https://graph.microsoft.com/Mail.ReadWrite"]);
    let imap = microsoft.find_resource(MailProtocol::Imap).unwrap();
    assert_eq!((imap.id.as_str(), imap.allowed_hosts[0].as_str()), ("outlook-imap", "outlook.office365.com"));
    assert_eq!(imap.scopes.read_only, ["https://outlook.office.com/IMAP.AccessAsUser.All"]);
    assert_eq!(imap.scopes.manage, ["https://outlook.office.com/IMAP.AccessAsUser.All"]);
    let pop = microsoft.find_resource(MailProtocol::Pop3).unwrap();
    assert_eq!(pop.id, "outlook-pop");
    assert_eq!(pop.scopes.manage, ["https://outlook.office.com/POP.AccessAsUser.All"]);

    let google = snapshot.find("google").unwrap();
    assert_eq!(google.client_kind, OAuthClientKind::NativeAppPkce);
    assert_eq!(google.authorization_endpoint, Some(url("https://accounts.google.com/o/oauth2/v2/auth")));
    assert_eq!(google.token_endpoint, Some(url("https://oauth2.googleapis.com/token")));
    assert_eq!(google.revocation_endpoint, Some(url("https://oauth2.googleapis.com/revoke")));
    assert_eq!(google.redirect_uris, [url("http://127.0.0.1")]);
    assert_eq!(google.email_domains, ["gmail.com", "googlemail.com"]);
    let api = google.find_resource(MailProtocol::GmailApi).unwrap();
    assert_eq!(api.allowed_hosts, ["gmail.googleapis.com"]);
    assert_eq!(api.scopes.read_only, ["https://www.googleapis.com/auth/gmail.readonly"]);
    assert_eq!(api.scopes.manage, ["https://www.googleapis.com/auth/gmail.modify"]);
    assert!(!api.requires_broad_scope);
    let imap = google.find_resource(MailProtocol::Imap).unwrap();
    assert_eq!(Some(imap), google.find_resource(MailProtocol::Pop3));
    assert_eq!(imap.allowed_hosts, ["imap.gmail.com", "pop.gmail.com"]);
    assert_eq!(imap.scopes.read_only, ["https://mail.google.com/"]);
    assert!(imap.requires_broad_scope);
}

#[test]
fn registry_finds_by_id_and_email_domain() {
    let registry = OAuthRegistry::new(Setup::new().loader(), None);
    let by_id = |id: &str| registry.find(id).map(|r| r.id.clone());
    assert_eq!(by_id("MICROSOFT").as_deref(), Some("microsoft"));
    assert_eq!((by_id("unknown"), by_id("")), (None, None));
    for (email, expected) in [
        ("Someone@Hotmail.COM", Some("microsoft")),
        (" x@googlemail.com. ", Some("google")),
        ("x@example.org", None),
        ("not-an-address", None),
        ("user@", None),
        ("", None),
    ] {
        assert_eq!(registry.find_by_email_domain(email).map(|r| r.id.clone()).as_deref(), expected, "{email}");
    }
}

#[test]
fn release_override_sets_client_id_and_resolves_broker_redirect() {
    let s = Setup::new();
    s.release(&format!(
        r#"{{ "id": "microsoft", "clientId": "{MICROSOFT_CLIENT_ID}" }},
           {{ "id": "google", "clientId": "g.apps.googleusercontent.com", "clientSecret": "GOCSPX-public" }}"#
    ));
    let snapshot = s.load();
    let microsoft = snapshot.find("microsoft").unwrap();
    assert_eq!(microsoft.client_id.as_deref(), Some(MICROSOFT_CLIENT_ID));
    assert!(microsoft.is_configured());
    let broker = url(&format!("ms-appx-web://microsoft.aad.brokerplugin/{MICROSOFT_CLIENT_ID}"));
    assert_eq!(microsoft.redirect_uris, [url("http://localhost"), broker]);
    assert_eq!(microsoft.authority.as_deref(), Some("https://login.microsoftonline.com/common"));
    let google = snapshot.find("google").unwrap();
    assert_eq!(google.client_secret.as_deref(), Some("GOCSPX-public"));
    assert!(google.is_built_in);
    assert_eq!(snapshot.origin("google"), Some(OAuthRegistrationOrigin::ReleaseFile));
    assert!(s.log.text().contains("google") && !s.log.text().contains("GOCSPX"));
}

#[test]
fn release_override_cannot_change_anything_but_client_identity() {
    for entry in [
        r#"{ "id": "google", "clientId": "x", "tokenEndpoint": "https://evil.example.com/token" }"#,
        r#"{ "id": "google", "clientId": "x", "redirectUris": [ "http://127.0.0.1" ] }"#,
        r#"{ "id": "google", "clientId": "x", "resources": [] }"#,
        r#"{ "id": "google", "clientId": "x", "emailDomains": [ "evil.example" ] }"#,
        r#"{ "id": "google", "clientId": "bad id with spaces" }"#,
    ] {
        let s = Setup::new();
        s.release(entry);
        let snapshot = s.load();
        let google = snapshot.find("google").unwrap();
        assert_eq!(google.client_id, None, "{entry}");
        assert_eq!(google.token_endpoint, Some(url("https://oauth2.googleapis.com/token")));
        assert_eq!(google.email_domains, ["gmail.com", "googlemail.com"]);
        assert_eq!(snapshot.origin("google"), Some(OAuthRegistrationOrigin::BuiltIn));
        assert!(s.log.has_warning());
    }
}

fn entry(id: &str, endpoint: &str, redirects: &str, host: &str) -> String {
    format!(
        r#"{{ "id": "{id}", "displayName": "Dev", "clientKind": "NativeAppPkce", "clientId": "dev",
             "authorizationEndpoint": "{endpoint}", "tokenEndpoint": "https://a.example.org/token",
             "redirectUris": [ {redirects} ], "emailDomains": [ "Example.ORG" ],
             "resources": [ {{ "id": "r", "protocols": [ "Imap" ], "allowedHosts": [ "{host}" ],
                              "scopes": {{ "readOnly": [ "s" ], "manage": [ "s", "t" ] }} }} ] }}"#
    )
}
const ENDPOINT: &str = "https://a.example.org/auth";
const LOOPBACK: &str = "\"http://127.0.0.1\"";

#[test]
fn only_the_developer_file_can_add_entries() {
    let s = Setup::new();
    let added = entry("dev-idp", ENDPOINT, "\"http://[::1]\", \"http://localhost\"", "imap.example.org");
    s.release(&format!(r#"{added}, {{ "id": "microsoft", "clientId": "{MICROSOFT_CLIENT_ID}" }}"#));
    assert!(s.load().find("dev-idp").is_none());

    let other = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    s.developer(&format!(
        r#"{{ "providers": [ {{ "id": "microsoft", "clientId": "{other}", "tenant": "contoso.onmicrosoft.com" }}, {added} ] }}"#
    ));
    let registry = OAuthRegistry::new(s.loader(), None);
    let microsoft = registry.find("microsoft").unwrap();
    assert_eq!((microsoft.client_id.as_deref(), microsoft.tenant.as_deref()), (Some(other), Some("contoso.onmicrosoft.com")));
    let dev = registry.find("dev-idp").unwrap();
    assert!(!dev.is_built_in);
    assert_eq!(dev.email_domains, ["example.org"]);
    assert_eq!(registry.find_by_email_domain("me@example.org").unwrap().id, "dev-idp");
    assert_eq!(registry.snapshot().origin("DEV-IDP"), Some(OAuthRegistrationOrigin::DeveloperFile));
}

#[test]
fn developer_entries_failing_validation_are_rejected() {
    for (endpoint, redirect, host) in [
        ("http://a.example.org/auth", LOOPBACK, "imap.example.org"),
        (ENDPOINT, "\"http://evil.example.org\"", "imap.example.org"),
        (ENDPOINT, "\"https://127.0.0.1\"", "imap.example.org"),
        (ENDPOINT, "\"http://127.0.0.1/a/../../b\"", "imap.example.org"),
        (ENDPOINT, "\"http://127.0.0.1/a/..\"", "imap.example.org"),
        (ENDPOINT, LOOPBACK, "*.example.org"),
        (ENDPOINT, LOOPBACK, "10.0.0.1"),
        (ENDPOINT, LOOPBACK, "IMAP.Example.org"),
        ("https://user:pw@a.example.org/auth", LOOPBACK, "imap.example.org"),
        // Tokens for a Google host may only come from Google.
        (ENDPOINT, LOOPBACK, "imap.gmail.com"),
    ] {
        let s = Setup::new();
        s.developer(&format!("{{ \"providers\": [ {} ] }}", entry("dev-idp", endpoint, redirect, host)));
        assert_eq!(ids(&s.load()), ["microsoft", "google"], "{endpoint} {redirect} {host}");
        assert!(s.log.has_warning());
    }
}

#[test]
fn malformed_override_files_are_ignored() {
    for content in [
        "{ \"providers\": [ /* comment */ ] }",
        "{ \"providers\": [ ], }",
        "not json",
        "{ \"providers\": [ { \"id\": \"google\", \"clientKind\": 1 } ] }",
        &" ".repeat(MAX_OVERRIDE_FILE_BYTES as usize + 1),
    ] {
        let s = Setup::new();
        s.developer(content);
        assert_eq!(ids(&s.load()), ["microsoft", "google"]);
        assert!(s.log.has_warning());
    }
}

#[test]
fn custom_registrations_are_never_built_in_and_cannot_reuse_ids() {
    let s = Setup::new();
    let with_resources = |id, resources| OAuthProviderRegistration { resources, ..custom(id) };
    let snapshot = s.load_with(vec![
        custom("custom-idp"),
        custom("microsoft"),
        custom("custom-idp"),
        with_resources("wild", vec![OAuthResource { allowed_hosts: vec!["*.example.org".into()], ..resource() }]),
        OAuthProviderRegistration { token_endpoint: Some(url("http://login.example.org/token")), ..custom("plain-http") },
        with_resources(
            "no-scopes",
            vec![OAuthResource { scopes: OAuthScopeSets { read_only: vec![], manage: vec!["x".into()] }, ..resource() }],
        ),
        OAuthProviderRegistration { client_kind: OAuthClientKind::Msal, ..custom("msal-no-authority") },
        with_resources("dup-resources", vec![resource(), OAuthResource { protocols: vec![MailProtocol::Pop3], ..resource() }]),
    ]);
    assert_eq!(ids(&snapshot), ["microsoft", "google", "custom-idp"]);
    assert!(!snapshot.find("custom-idp").unwrap().is_built_in);
    assert_eq!(snapshot.origin("custom-idp"), Some(OAuthRegistrationOrigin::User));
    assert!(!snapshot.find("microsoft").unwrap().is_configured());
}

#[test]
fn custom_msal_registration_with_broker_redirect_is_accepted() {
    let registration = OAuthProviderRegistration {
        client_kind: OAuthClientKind::Msal,
        client_id: Some(MICROSOFT_CLIENT_ID.into()),
        authority: Some("https://login.microsoftonline.com/organizations".into()),
        authorization_endpoint: None,
        token_endpoint: None,
        redirect_uris: vec![url("http://localhost"), url("ms-appx-web://microsoft.aad.brokerplugin/{clientId}")],
        ..custom("my-entra")
    };
    let s = Setup::new();
    let snapshot = s.load_with(vec![registration.clone()]);
    let broker = format!("ms-appx-web://microsoft.aad.brokerplugin/{MICROSOFT_CLIENT_ID}");
    assert_eq!(snapshot.find("my-entra").unwrap().redirect_uris[1], url(&broker));
    let foreign = OAuthProviderRegistration { authority: Some("https://login.example.org/common".into()), ..registration };
    assert_eq!(ids(&s.load_with(vec![foreign])), ["microsoft", "google"]);
}

#[test]
fn reload_replaces_the_snapshot_and_notifies() {
    let registry = OAuthRegistry::new(Setup::new().loader(), None);
    let raised = Arc::new(AtomicUsize::new(0));
    let counter = raised.clone();
    registry.on_reloaded(move || {
        counter.fetch_add(1, Ordering::Relaxed);
    });
    registry.reload(&configuration(vec![custom("custom-idp")]));
    assert_eq!(raised.load(Ordering::Relaxed), 1);
    assert!(registry.find("custom-idp").is_some());
    registry.reload(&AppConfiguration::default());
    assert!(registry.find("custom-idp").is_none());
}

#[test]
fn own_registrations_are_checked_and_described_before_use() {
    let existing = Setup::new().load().registrations;
    assert_eq!(validate_custom(&custom("mine"), &existing), None);
    assert!(validate_custom(&custom("Google"), &existing).unwrap().contains("already used"));
    let foreign = OAuthProviderRegistration {
        resources: vec![OAuthResource { allowed_hosts: vec!["imap.gmail.com".into()], ..resource() }],
        ..custom("mine")
    };
    assert!(validate_custom(&foreign, &existing).unwrap().contains("'google'"));
    let hosts = describe_recipients(&custom("mine"));
    assert_eq!((hosts.authorization.as_deref(), hosts.token.as_deref()), (Some("login.example.org"), Some("login.example.org")));
    assert_eq!((hosts.revocation, hosts.resources), (None, vec!["imap.example.org".to_owned()]));
}
