use super::{google::*, *};
use crate::{GoogleOAuthClient, GoogleSignOutOutcome, OAuthProviderClient, http::HttpFailure};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;

async fn with_grant() -> Harness {
    let h = Harness::new();
    h.store_refresh_token().await;
    h
}
fn refreshed(extra: &str) -> String {
    format!(r#"{{"access_token":"{ACCESS_TOKEN}","expires_in":3599,"token_type":"Bearer","scope":"{READ_ONLY} openid"{extra}}}"#)
}
async fn silent(h: &Harness) -> Result<AccessToken, TokenError> {
    silent_as(h, Some(SUBJECT), AccessMode::ReadOnly).await
}
async fn silent_as(h: &Harness, subject: Option<&str>, mode: AccessMode) -> Result<AccessToken, TokenError> {
    let request = token_request(gmail_api(), mode);
    h.client.get_token_silent(&h.registration, &bound("google", subject), &request, &CancellationToken::new()).await
}
async fn sign_out(h: &Harness, subject: Option<&str>) -> Result<GoogleSignOutOutcome, TokenError> {
    h.client.sign_out_with_outcome(&h.registration, &bound("google", subject), &CancellationToken::new()).await
}

#[tokio::test]
async fn refreshes_with_the_stored_token_and_caches_until_shortly_before_expiry() {
    let h = with_grant().await;
    h.http.respond(|_| json(200, &refreshed("")));
    let first = silent(&h).await.unwrap();
    silent(&h).await.unwrap();
    assert_eq!(first.resource_id, "gmail-api");
    assert_eq!(first.expires_on_utc, now() + TimeDelta::seconds(3599));
    let requests = h.http.to("/token");
    assert_eq!((requests.len(), h.http.count()), (1, 1));
    assert_eq!(requests[0].url.as_str(), "https://oauth2.googleapis.com/token");
    let form = &requests[0].form;
    assert_eq!(form["grant_type"], "refresh_token");
    assert_eq!(form["refresh_token"], REFRESH_TOKEN);
    assert_eq!((form["client_id"].as_str(), form["client_secret"].as_str()), (CLIENT_ID, CLIENT_SECRET));
    assert!(!form.contains_key("scope"));

    h.clock.advance(TimeDelta::seconds(3599) - GoogleOAuthClient::REFRESH_MARGIN);
    silent(&h).await.unwrap();
    assert_eq!(h.http.count(), 2);
}

#[tokio::test]
async fn rotated_refresh_token_is_stored() {
    let h = with_grant().await;
    h.http.respond(|_| json(200, &refreshed(r#","refresh_token":"CANARY-rotated-refresh""#)));
    silent(&h).await.unwrap();
    assert_eq!(h.stored(SUBJECT).as_deref(), Some("CANARY-rotated-refresh"));
}

#[tokio::test]
async fn invalid_grant_is_revoked_deletes_the_dead_token_and_does_not_retry() {
    let h = with_grant().await;
    h.http.respond(|_| json(400, r#"{"error":"invalid_grant","error_description":"Token has been expired or revoked."}"#));
    assert_eq!(silent(&h).await.unwrap_err().kind, Revoked);
    assert_eq!(h.http.count(), 1);
    assert!(h.stored(SUBJECT).is_none());
    assert_eq!(silent(&h).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(h.http.count(), 1);
}

#[tokio::test]
async fn endpoint_errors_are_mapped_and_keep_the_refresh_token() {
    for (status, body, expected) in [
        (400, r#"{"error":"admin_policy_enforced"}"#, PolicyBlocked),
        (401, r#"{"error":"invalid_client"}"#, NotConfigured),
        (503, "", Network),
    ] {
        let h = with_grant().await;
        h.http.respond(move |_| json(status, body));
        assert_eq!(silent(&h).await.unwrap_err().kind, expected, "{status}");
        assert_eq!(h.stored(SUBJECT).as_deref(), Some(REFRESH_TOKEN));
    }
}

#[tokio::test]
async fn network_failure_is_network() {
    let h = with_grant().await;
    h.http.respond(|_| Err(HttpFailure::Connect));
    assert_eq!(silent(&h).await.unwrap_err().kind, Network);
}

#[tokio::test]
async fn manage_mode_with_only_a_read_only_grant_is_consent_required() {
    let h = with_grant().await;
    h.http.respond(|_| json(200, &refreshed("")));
    let error = silent_as(&h, Some(SUBJECT), AccessMode::Manage).await.unwrap_err();
    assert_eq!(error.kind, ConsentRequired);
}

#[tokio::test]
async fn without_provider_account_id_or_stored_token_interaction_is_required_without_network() {
    let h = Harness::new();
    assert_eq!(silent_as(&h, None, AccessMode::ReadOnly).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(silent(&h).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn unavailable_secret_store_fails_closed_without_network() {
    let h = with_grant().await;
    h.secrets.unavailable.store(true, SeqCst);
    let error = silent(&h).await.unwrap_err();
    assert_eq!(error.kind, Unknown);
    assert!(error.message.contains("never stored unprotected"));
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn caller_cancellation_propagates() {
    let h = with_grant().await;
    let cancel = CancellationToken::new();
    let trigger = cancel.clone();
    h.http.respond(move |_| {
        trigger.cancel();
        Err(HttpFailure::Exchange)
    });
    let request = token_request(gmail_api(), AccessMode::ReadOnly);
    let account = bound("google", Some(SUBJECT));
    let error = h.client.get_token_silent(&h.registration, &account, &request, &cancel).await.unwrap_err();
    assert_eq!(error.kind, Cancelled);
}

#[tokio::test]
async fn sign_out_revokes_at_google_and_deletes_the_secret_and_cached_tokens() {
    let h = with_grant().await;
    h.http.respond(|r| if r.url.path() == "/revoke" { json(200, "") } else { json(200, &refreshed("")) });
    silent(&h).await.unwrap();
    assert_eq!(sign_out(&h, Some(SUBJECT)).await.unwrap(), GoogleSignOutOutcome::Revoked);
    let revoke = h.http.to("/revoke");
    assert_eq!(revoke.len(), 1);
    assert_eq!(revoke[0].url.as_str(), "https://oauth2.googleapis.com/revoke");
    assert_eq!(revoke[0].form["token"], REFRESH_TOKEN);
    assert!(h.stored(SUBJECT).is_none());
    assert_eq!(silent(&h).await.unwrap_err().kind, InteractionRequired);
}

#[tokio::test]
async fn sign_out_with_an_already_invalid_token_counts_as_revoked() {
    let h = with_grant().await;
    h.http.respond(|_| json(400, r#"{"error":"invalid_token"}"#));
    assert_eq!(sign_out(&h, Some(SUBJECT)).await.unwrap(), GoogleSignOutOutcome::Revoked);
    assert!(h.stored(SUBJECT).is_none());
}

#[tokio::test]
async fn sign_out_with_failed_revocation_still_deletes_locally_and_reports_the_outcome() {
    for network_error in [true, false] {
        let h = with_grant().await;
        h.http.respond(move |_| if network_error { Err(HttpFailure::Connect) } else { json(500, "") });
        assert_eq!(sign_out(&h, Some(SUBJECT)).await.unwrap(), GoogleSignOutOutcome::RevocationFailed);
        assert!(h.stored(SUBJECT).is_none());
        // The trait method does not fail either.
        h.store_refresh_token().await;
        h.client.sign_out(&h.registration, &bound("google", Some(SUBJECT)), &CancellationToken::new()).await.unwrap();
        assert!(h.stored(SUBJECT).is_none());
    }
}

#[tokio::test]
async fn sign_out_without_a_stored_grant_makes_no_request() {
    let h = Harness::new();
    assert_eq!(sign_out(&h, Some(SUBJECT)).await.unwrap(), GoogleSignOutOutcome::NoStoredGrant);
    assert_eq!(sign_out(&h, None).await.unwrap(), GoogleSignOutOutcome::NoStoredGrant);
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn sign_out_with_an_unavailable_secret_store_fails_and_does_not_revoke() {
    let h = with_grant().await;
    h.secrets.unavailable.store(true, SeqCst);
    assert!(sign_out(&h, Some(SUBJECT)).await.is_err());
    assert_eq!(h.http.count(), 0);
}
