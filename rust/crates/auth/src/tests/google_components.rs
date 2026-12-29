use super::{google::*, *};
use crate::{
    BrowserFlowOptions, ExternalLauncherBrowser, OAuthProviderClient, browser, google as client,
    grant_store::{GrantKind, GrantStore},
    id_token,
    loopback::{parse_query, parse_request},
    token_endpoint::{self, EndpointError, RawTokenResponse},
};
use mailmonitor_core::platform::ExternalLauncher;
use oauth2::{CsrfToken, PkceCodeChallenge, PkceCodeVerifier};
use std::{sync::atomic::AtomicUsize, time::Duration};

#[test]
fn can_handle_only_google_native_app_registrations() {
    let client = Harness::new().client;
    let google = registration();
    assert!(client.can_handle(&google));
    assert!(client.can_handle(&OAuthProviderRegistration { id: "my-google".into(), is_built_in: false, ..google.clone() }));
    assert!(!client.can_handle(&OAuthProviderRegistration { client_kind: OAuthClientKind::Msal, ..google.clone() }));
    let with = |change: fn(&mut OAuthProviderRegistration)| {
        let mut r = registration();
        change(&mut r);
        r
    };
    for foreign in [
        with(|r| r.authorization_endpoint = Some(url("https://auth.example.net/authorize"))),
        with(|r| r.token_endpoint = Some(url("http://oauth2.googleapis.com/token"))),
        with(|r| r.token_endpoint = Some(url("https://oauth2.googleapis.com:8443/token"))),
        with(|r| r.revocation_endpoint = Some(url("https://revoke.example.net/"))),
    ] {
        assert!(!client.can_handle(&foreign));
    }
}

#[test]
fn refresh_token_reference_is_stable_per_registration_and_subject() {
    let reference = |registration, subject| GrantStore::reference(GrantKind::GoogleRefreshToken, registration, subject);
    let a = reference("google", "123");
    assert_eq!(a, reference("GOOGLE", "123"));
    assert_ne!(a, reference("google", "124"));
    assert_ne!(a, reference("my-google", "123"));
    assert_ne!(a, GrantStore::reference(GrantKind::MicrosoftRefreshToken, "google", "123"));
    assert!(SecretReference::parse(a.id()).is_some());
    // Computed with the .NET implementation: an existing Google sign-in keeps working.
    assert_eq!(reference("google", SUBJECT).id(), "secret:fa47ef9505c8e7ec4bc60d32cdeb08d5");
}

#[test]
fn pkce_challenge_matches_rfc7636_appendix_b() {
    let verifier = PkceCodeVerifier::new("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk".into());
    let challenge = PkceCodeChallenge::from_code_verifier_sha256(&verifier);
    assert_eq!(challenge.as_str(), "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
    assert_ne!(browser::random_value().secret(), browser::random_value().secret());
}

#[test]
fn parse_query_rejects_duplicates_and_bad_encoding() {
    for query in ["a=1&a=2", "a=%ZZ", "a=%4", "a=%FF"] {
        assert!(parse_query(query).is_none(), "{query}");
    }
}

#[test]
fn parse_request_rejects_malformed_and_duplicate_host() {
    for bad in [
        "GET / HTTP/2\r\nHost: 127.0.0.1:1",
        "GET http://x/ HTTP/1.1\r\nHost: 127.0.0.1:1",
        "GET / HTTP/1.1\r\nHost: a\r\nHost: b",
        "GET /\u{e9} HTTP/1.1\r\nHost: a",
    ] {
        assert!(parse_request(bad.as_bytes()).is_none(), "{bad}");
    }
    let ok = parse_request(b"GET /?code=a%2Bb&state=s+t HTTP/1.1\r\nHost: 127.0.0.1:5000\r\nUser-Agent: x").unwrap();
    let query = ok.query.unwrap();
    assert_eq!((query["code"].as_str(), query["state"].as_str()), ("a+b", "s t"));
    assert_eq!(ok.host, Some("127.0.0.1:5000"));
}

fn read(token: &str) -> Result<id_token::GoogleIdentity, id_token::IdTokenError> {
    id_token::read_google(Some(token), CLIENT_ID, "n", now(), TimeDelta::minutes(5))
}

#[test]
fn id_token_valid_token_yields_identity() {
    let identity = read(&jwt(&claims("n", now()))).unwrap();
    assert_eq!((identity.subject.as_str(), identity.email.as_str()), (SUBJECT, EMAIL));
    assert!(!format!("{identity:?}").contains(EMAIL));
}

#[test]
fn id_token_legacy_issuer_is_accepted() {
    let mut claims = claims("n", now());
    claims["iss"] = "accounts.google.com".into();
    read(&jwt(&claims)).unwrap();
}

#[test]
fn id_token_invalid_claims_are_rejected() {
    let with = |name: &str, value: serde_json::Value| {
        let mut claims = claims("n", now());
        claims[name] = value;
        jwt(&claims)
    };
    let tokens = [
        with("iss", "https://evil.example.net".into()),
        with("aud", "other-client".into()),
        with("aud", serde_json::json!(["other-client", "third-client"])),
        with("azp", "other-client".into()),
        jwt(&claims("n", now() - TimeDelta::hours(2))),
        jwt(&claims("n", now() + TimeDelta::hours(1))),
        jwt(&claims("wrong", now())),
        with("sub", serde_json::Value::Null),
        "not-a-jwt".into(),
        "a.%%%.c".into(),
        "a.bm90IGpzb24.c".into(),
    ];
    for (index, token) in tokens.iter().enumerate() {
        assert!(read(token).is_err(), "case {index}");
    }
    assert!(id_token::read_google(None, CLIENT_ID, "n", now(), TimeDelta::zero()).is_err());
}

fn parse(json: &str) -> Result<token_endpoint::Tokens, EndpointError> {
    serde_json::from_str::<RawTokenResponse>(json)
        .map_err(|_| EndpointError::Transport("malformed"))
        .and_then(token_endpoint::tokens)
}

#[test]
fn token_response_debug_is_redacted() {
    let response = parse(&token_json(Some("x.y.z"), &read_only_grant(), true)).unwrap();
    let text = format!("{response:?}");
    assert!(!text.contains(ACCESS_TOKEN) && !text.contains(REFRESH_TOKEN));
    assert_eq!(response.refresh_token.as_ref().unwrap().as_str(), REFRESH_TOKEN);
}

#[test]
fn token_response_strict_parsing_rejects_malformed_bodies() {
    for json in [
        r#"{"access_token":"a","token_type":"mac","expires_in":10}"#,
        r#"{"access_token":"a","token_type":"Bearer"}"#,
        r#"{"access_token":"a","token_type":"Bearer","expires_in":-5}"#,
        r#"{"access_token":"a","token_type":"Bearer","expires_in":0}"#,
        r#"{"access_token":"","token_type":"Bearer","expires_in":10}"#,
        r#"{"access_token":"a","token_type":"Bearer","expires_in":10,"refresh_token":5}"#,
        "[1]",
    ] {
        assert!(parse(json).is_err(), "{json}");
    }
}

#[test]
fn authorization_url_escapes_all_parameters() {
    let auth = url("https://accounts.google.com/o/oauth2/v2/auth");
    let oauth = token_endpoint::oauth_client("client id&x=1", None, &auth, &url("https://oauth2.googleapis.com/token"));
    let value = |v: &str| CsrfToken::new(v.into());
    let (challenge, _) = PkceCodeChallenge::new_random_sha256();
    let result = client::authorization_url(
        &oauth,
        "http://127.0.0.1:5000/",
        &strings(&["openid", "email"]),
        &value("st"),
        &value("no"),
        challenge,
        Some("user+tag@example.com"),
    );
    let p: Map = result.query_pairs().into_owned().collect();
    assert_eq!(p["client_id"], "client id&x=1");
    assert_eq!(p["login_hint"], "user+tag@example.com");
    assert_eq!(p["scope"], "openid email");
    assert_eq!((p["state"].as_str(), p["nonce"].as_str()), ("st", "no"));
    assert!(!p.contains_key("x"));
}

#[tokio::test]
async fn external_launcher_browser_opens_only_https() {
    #[derive(Default)]
    struct Launcher(AtomicUsize);
    impl ExternalLauncher for Launcher {
        fn open_url(&self, _: &Url) -> bool {
            self.0.fetch_add(1, SeqCst);
            true
        }
        fn open_file(&self, _: &std::path::Path) -> bool {
            unreachable!()
        }
    }
    let launcher = Arc::new(Launcher::default());
    let browser = ExternalLauncherBrowser::new(launcher.clone());
    assert!(browser.open(&url("https://accounts.google.com/o/oauth2/v2/auth?x=1")).await);
    assert!(!browser.open(&url("http://accounts.google.com/")).await);
    assert_eq!(launcher.0.load(SeqCst), 1);
}

#[tokio::test]
async fn https_transport_refuses_plain_http() {
    let transport = HttpsTransport::new().unwrap();
    let result = transport.post_form(&url("http://127.0.0.1:9/token"), Default::default(), 1024).await;
    assert_eq!(result.unwrap_err(), HttpFailure::NotHttps);
}

#[test]
fn invalid_options_are_rejected() {
    assert!(BrowserFlowOptions::default().validate().is_ok());
    assert!(BrowserFlowOptions { interactive_timeout: Duration::ZERO, ..Default::default() }.validate().is_err());
}
