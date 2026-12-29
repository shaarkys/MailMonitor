use super::{google::*, *};
use crate::{GoogleSignOutOutcome, OAuthProviderClient, ProviderSignInRequest, http::HttpFailure};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;
use sha2::{Digest, Sha256};

async fn run(h: &Harness, request: &ProviderSignInRequest) -> Result<OAuthSignInResult, TokenError> {
    h.client.sign_in_interactive(&h.registration, request, &CancellationToken::new()).await
}
async fn sign_in(h: &Harness) -> Result<OAuthSignInResult, TokenError> {
    run(h, &sign_in_request(gmail_api())).await
}
async fn failure(h: &Harness) -> TokenFailureKind {
    sign_in(h).await.unwrap_err().kind
}
async fn silent(h: &Harness, subject: &str) -> Result<AccessToken, TokenError> {
    let request = token_request(gmail_api(), AccessMode::ReadOnly);
    h.client.get_token_silent(&h.registration, &bound("google", Some(subject)), &request, &CancellationToken::new()).await
}

#[tokio::test]
async fn happy_path_runs_the_pkce_loopback_flow_stores_the_refresh_token_and_returns_the_identity() {
    let h = Harness::new();
    h.respond_normally();
    let result = sign_in(&h).await.unwrap();
    assert_eq!((result.provider_account_id.as_str(), result.email_address.as_str()), (SUBJECT, EMAIL));
    assert!(result.granted_scopes.iter().any(|s| s == READ_ONLY));

    // Authorization request (RFC 8252, RFC 7636, google.md section 2.1).
    let (p, address) = (h.browser.parameters(), h.browser.url().unwrap());
    assert_eq!((address.scheme(), address.host_str()), ("https", Some("accounts.google.com")));
    for (name, value) in [
        ("client_id", CLIENT_ID),
        ("response_type", "code"),
        ("code_challenge_method", "S256"),
        ("access_type", "offline"),
        ("prompt", "select_account consent"),
        ("login_hint", EMAIL),
    ] {
        assert_eq!(p[name], value, "{name}");
    }
    assert_eq!(h.browser.scopes(), ["openid", "email", READ_ONLY]);
    assert!(!p.contains_key("include_granted_scopes"));
    assert!(p["state"].len() >= 43 && p["nonce"].len() >= 43);
    assert_ne!(p["state"], p["nonce"]);
    let redirect = url(&p["redirect_uri"]);
    assert_eq!((redirect.scheme(), redirect.host_str(), redirect.path()), ("http", Some("127.0.0.1"), "/"));
    assert!(redirect.port().is_some_and(|port| port != 0));

    // Token request: code, verifier matching the challenge, identical redirect URI, desktop client secret.
    let requests = h.http.to("/token");
    assert_eq!(requests.len(), 1);
    let form = &requests[0].form;
    for (name, value) in [
        ("grant_type", "authorization_code"),
        ("code", CODE),
        ("redirect_uri", &p["redirect_uri"]),
        ("client_id", CLIENT_ID),
        ("client_secret", CLIENT_SECRET),
    ] {
        assert_eq!(form[name], value, "{name}");
    }
    let verifier = &form["code_verifier"];
    assert!((43..=128).contains(&verifier.len()));
    assert_eq!(p["code_challenge"], URL_SAFE_NO_PAD.encode(Sha256::digest(verifier)));

    // The refresh token is only in the secret store, under the reference of this grant.
    assert_eq!(h.stored(SUBJECT).as_deref(), Some(REFRESH_TOKEN));

    // The browser got the static page: no code, no external resources, strict CSP.
    let hits = h.browser.hits().await;
    assert_eq!(hits.len(), 1);
    assert_eq!(hits[0].status, 200);
    assert!(!hits[0].body.contains(CODE) && !hits[0].body.to_lowercase().contains("http"));
    assert!(hits[0].headers.contains("Content-Security-Policy: default-src 'none'"));
    assert!(hits[0].headers.contains("Cache-Control: no-store"));
}

#[tokio::test]
async fn happy_path_access_token_is_cached_for_silent_use() {
    let h = Harness::new();
    h.respond_normally();
    sign_in(&h).await.unwrap();
    let token = silent(&h, SUBJECT).await.unwrap();
    assert_eq!((token.value.as_str(), token.resource_id.as_str()), (ACCESS_TOKEN, "gmail-api"));
    assert_eq!(h.http.count(), 1); // Only the code exchange; no refresh needed.
}

#[tokio::test]
async fn manage_mode_requests_the_modify_scope_only() {
    let h = Harness::new();
    h.respond_with_tokens(&format!("{EMAIL_SCOPE} {MODIFY}"), SUBJECT, true);
    run(&h, &ProviderSignInRequest { access_mode: AccessMode::Manage, ..sign_in_request(gmail_api()) }).await.unwrap();
    assert_eq!(h.browser.scopes(), ["openid", "email", MODIFY]);
    assert!(!h.browser.url().unwrap().as_str().contains("mail.google.com"));
}

#[tokio::test]
async fn state_mismatch_is_rejected_without_token_request_and_does_not_consume_the_pending_flow() {
    let h = Harness::new();
    h.respond_normally();
    h.browser.script(|p| {
        vec![
            step(callback(&[("code", "ATTACKER-code"), ("state", "forged-state-value")])),
            step(callback(&[("code", CODE), ("state", &p["state"])])),
        ]
    });
    let result = sign_in(&h).await.unwrap();
    let hits = h.browser.hits().await;
    assert_eq!(hits.iter().map(|x| x.status).collect::<Vec<_>>(), [400, 200]);
    let requests = h.http.to("/token");
    assert_eq!(requests.len(), 1);
    assert_eq!(requests[0].form["code"], CODE);
    assert_eq!(result.provider_account_id, SUBJECT);
}

#[tokio::test]
async fn only_forged_states_abort_after_the_limit_without_token_request() {
    let h = Harness::with(|o| o.max_invalid_callback_requests = 3);
    h.browser.script(|_| (0..3).map(|i| step(format!("/?code=x{i}&state=forged{i}"))).collect());
    assert_eq!(failure(&h).await, Unknown);
    assert_eq!((h.http.count(), h.secrets.len()), (0, 0));
}

#[tokio::test]
async fn wrong_path_method_host_and_missing_state_are_rejected_then_a_valid_callback_succeeds() {
    let h = Harness::new();
    h.respond_normally();
    h.browser.script(|p| {
        let state = p["state"].as_str();
        let good = callback(&[("code", CODE), ("state", state)]);
        vec![
            step("/favicon.ico"),
            step(format!("/other{}", &good[1..])),
            Step { method: "POST", ..step(good.clone()) },
            Step { host: Some("attacker.example.net"), ..step(good.clone()) },
            step(callback(&[("code", CODE)])),
            step(callback(&[("state", state), ("state", "duplicate"), ("code", "c")])),
            step(good),
        ]
    });
    sign_in(&h).await.unwrap();
    let statuses: Vec<u16> = h.browser.hits().await.iter().map(|x| x.status).collect();
    assert_eq!(statuses, [404, 404, 405, 400, 400, 400, 200]);
    assert_eq!(h.http.to("/token").len(), 1);
}

#[tokio::test]
async fn oversized_callback_headers_are_rejected() {
    let h = Harness::new();
    h.respond_normally();
    h.browser.script(|p| {
        vec![step(format!("/?code={}", "x".repeat(8192))), step(callback(&[("code", CODE), ("state", &p["state"])]))]
    });
    // The first connection may be reset before its answer is read; only the outcome counts.
    sign_in(&h).await.unwrap();
}

#[tokio::test]
async fn authorization_error_callback_is_mapped_and_no_token_request_is_made() {
    for (error, expected) in [
        ("access_denied", Cancelled),
        ("admin_policy_enforced", PolicyBlocked),
        ("org_internal", PolicyBlocked),
        ("invalid_scope", NotConfigured),
        ("server_error", Network),
        ("something_new", Unknown),
    ] {
        let h = Harness::new();
        h.browser.script(move |p| {
            let state = p["state"].as_str();
            let iss = "https://accounts.google.com";
            vec![step(callback(&[("error", error), ("error_description", "<script>"), ("state", state), ("iss", iss)]))]
        });
        let failure = sign_in(&h).await.unwrap_err();
        assert_eq!(failure.kind, expected, "{error}");
        assert!(!failure.message.contains("script"));
        assert_eq!(h.http.count(), 0);
    }
}

#[tokio::test]
async fn token_endpoint_errors_are_mapped_and_nothing_is_stored() {
    for (status, body, expected) in [
        (400, r#"{"error":"invalid_grant","error_description":"Bad Request"}"#, InteractionRequired),
        (401, r#"{"error":"invalid_client"}"#, NotConfigured),
        (400, r#"{"error":"admin_policy_enforced"}"#, PolicyBlocked),
        (403, r#"{"error":"access_denied"}"#, ConsentRequired),
        (502, "<html>proxy</html>", Network),
        (200, r#"{"access_token":1}"#, Network),
        (200, "not json", Network),
        (302, "", Network),
    ] {
        let h = Harness::new();
        h.http.respond(move |_| json(status, body));
        assert_eq!(failure(&h).await, expected, "{status} {body}");
        assert_eq!(h.secrets.len(), 0);
    }
}

#[tokio::test]
async fn network_failure_is_mapped_to_network() {
    let h = Harness::new();
    h.http.respond(|_| Err(HttpFailure::Connect));
    assert_eq!(failure(&h).await, Network);
}

#[tokio::test]
async fn oversized_token_response_is_rejected() {
    let h = Harness::with(|o| o.max_response_bytes = 2048);
    h.http.respond(|_| json(200, &format!(r#"{{"access_token":"{}"}}"#, "a".repeat(4096))));
    assert_eq!(failure(&h).await, Network);
}

#[tokio::test]
async fn timeout_when_the_browser_never_redirects_is_reported_as_cancelled() {
    let h = Harness::new();
    h.browser.script(|_| vec![]);
    let advance = async {
        h.browser.opened.notified().await;
        tokio::time::pause();
        tokio::time::advance(std::time::Duration::from_secs(601)).await;
    };
    let (kind, ()) = tokio::join!(failure(&h), advance);
    assert_eq!(kind, Cancelled);
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn caller_cancellation_stops_the_flow() {
    let h = Harness::new();
    h.browser.script(|_| vec![]);
    let cancel = CancellationToken::new();
    let request = sign_in_request(gmail_api());
    let stop = async {
        h.browser.opened.notified().await;
        cancel.cancel();
    };
    let (result, ()) = tokio::join!(h.client.sign_in_interactive(&h.registration, &request, &cancel), stop);
    assert_eq!(result.unwrap_err().kind, Cancelled);
    // The loopback port is closed once the flow ends (checklist R3).
    assert!(hit(&url(&h.browser.parameters()["redirect_uri"]), &step("/")).await.is_err());
}

#[tokio::test]
async fn browser_that_cannot_be_opened_fails_without_waiting() {
    let h = Harness::new();
    h.browser.refuse.store(true, SeqCst);
    assert_eq!(failure(&h).await, Unknown);
}

#[tokio::test]
async fn issuer_mismatch_is_rejected_before_the_token_request() {
    let h = Harness::new();
    h.browser.script(|p| vec![step(callback(&[("code", "c"), ("state", &p["state"]), ("iss", "https://evil.example.net")]))]);
    assert_eq!(failure(&h).await, Unknown);
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn missing_issuer_is_accepted_by_default_and_rejected_when_required() {
    let script = |p: &Map| vec![step(callback(&[("code", CODE), ("state", &p["state"])]))];
    let lenient = Harness::new();
    lenient.respond_normally();
    lenient.browser.script(script);
    sign_in(&lenient).await.unwrap();

    let strict = Harness::with(|o| o.require_issuer_parameter = true);
    strict.browser.script(script);
    assert_eq!(failure(&strict).await, Unknown);
    assert_eq!(strict.http.count(), 0);
}

#[tokio::test]
async fn nonce_mismatch_discards_tokens() {
    let h = Harness::new();
    let body = token_json(Some(&jwt(&claims("other-nonce", now()))), &read_only_grant(), true);
    h.http.respond(move |_| json(200, &body));
    assert_eq!(failure(&h).await, Unknown);
    assert_eq!(h.secrets.len(), 0);
    assert!(h.http.to("/revoke").is_empty());
}

#[tokio::test]
async fn missing_id_token_discards_tokens() {
    let h = Harness::new();
    h.http.respond(|_| json(200, &token_json(None, &read_only_grant(), true)));
    assert_eq!(failure(&h).await, Unknown);
    assert_eq!(h.secrets.len(), 0);
}

#[tokio::test]
async fn different_google_account_is_rejected_without_storing_or_revoking() {
    let h = Harness::new();
    h.respond_with_tokens(&read_only_grant(), "999999999999999999999", true);
    let request = ProviderSignInRequest { expected_provider_account_id: Some(SUBJECT.into()), ..sign_in_request(gmail_api()) };
    assert_eq!(run(&h, &request).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(h.secrets.len(), 0);
    assert!(h.http.to("/revoke").is_empty());
}

#[tokio::test]
async fn gmail_scope_unchecked_on_granular_consent_is_consent_required() {
    let h = Harness::new();
    h.respond_with_tokens(EMAIL_SCOPE, SUBJECT, true);
    assert_eq!(failure(&h).await, ConsentRequired);
    assert_eq!(h.secrets.len(), 0);
}

#[tokio::test]
async fn missing_refresh_token_is_interaction_required() {
    let h = Harness::new();
    h.respond_with_tokens(&read_only_grant(), SUBJECT, false);
    assert_eq!(failure(&h).await, InteractionRequired);
}

#[tokio::test]
async fn unavailable_secret_store_fails_closed_and_keeps_nothing() {
    let h = Harness::new();
    h.respond_normally();
    h.secrets.unavailable.store(true, SeqCst);
    let error = sign_in(&h).await.unwrap_err();
    assert_eq!(error.kind, Unknown);
    assert!(error.message.contains("never stored unprotected"));
    h.secrets.unavailable.store(false, SeqCst);
    assert_eq!(h.secrets.len(), 0);
    // No access token was cached either: a silent call needs the absent refresh token.
    assert_eq!(silent(&h, SUBJECT).await.unwrap_err().kind, InteractionRequired);
}

#[tokio::test]
async fn multiple_google_accounts_keep_separate_refresh_and_access_tokens() {
    let h = Harness::new();
    for subject in ["111", "222"] {
        h.respond_with_tokens(&read_only_grant(), subject, true);
        sign_in(&h).await.unwrap();
    }
    assert!(h.stored("111").is_some() && h.stored("222").is_some());
    assert_eq!(h.secrets.len(), 2);

    // Signing one account out leaves the other one intact.
    h.http.respond(|_| json(200, "{}"));
    h.client.sign_out(&h.registration, &bound("google", Some("111")), &CancellationToken::new()).await.unwrap();
    assert!(h.stored("111").is_none() && h.stored("222").is_some());
    assert_eq!(silent(&h, "222").await.unwrap().value, ACCESS_TOKEN);
}

#[tokio::test]
async fn logs_never_contain_codes_tokens_verifier_state_or_email() {
    let logs = Logs::capture();
    let h = Harness::new();
    h.respond_normally();
    sign_in(&h).await.unwrap();
    silent(&h, SUBJECT).await.unwrap();
    h.http.respond(|_| json(200, "{}"));
    let account = bound("google", Some(SUBJECT));
    let outcome = h.client.sign_out_with_outcome(&h.registration, &account, &CancellationToken::new()).await.unwrap();
    assert_eq!(outcome, GoogleSignOutOutcome::Revoked);

    let text = logs.text();
    assert!(text.contains("Google sign-in completed"));
    let (p, verifier) = (h.browser.parameters(), h.http.to("/token")[0].form["code_verifier"].clone());
    for secret in [
        CODE,
        ACCESS_TOKEN,
        REFRESH_TOKEN,
        EMAIL,
        SUBJECT,
        CLIENT_SECRET,
        &p["state"],
        &p["nonce"],
        &p["code_challenge"],
        &verifier,
    ] {
        assert!(!text.contains(secret));
    }
}

#[tokio::test]
async fn unconfigured_or_foreign_registration_is_refused() {
    let mut h = Harness::new();
    h.registration.client_id = None;
    assert_eq!(failure(&h).await, NotConfigured);
    h.registration = registration();
    h.registration.token_endpoint = Some(url("https://auth.example.net/token"));
    assert_eq!(failure(&h).await, NotConfigured);
    assert!(h.browser.url().is_none());
}
