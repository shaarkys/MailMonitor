//! ADR 0007: `https://mail.google.com/` only in advanced mode with an explicit acknowledgement.
use super::{google::*, *};
use crate::{GoogleBroadScopeConsent, GoogleBroadScopeRequirement, OAuthProviderClient, google_consent::FULL_MAIL_SCOPE};
use OAuthConfigurationMode::{Advanced, Standard};
use mailmonitor_core::CancellationToken;

async fn sign_in(h: &Harness, resource: OAuthResource) -> Result<OAuthSignInResult, TokenError> {
    h.client.sign_in_interactive(&h.registration, &sign_in_request(resource), &CancellationToken::new()).await
}

#[test]
fn requirement_is_reported_per_protocol() {
    let required = GoogleBroadScopeRequirement::AdvancedModeAndAcknowledgementRequired;
    for (protocol, expected) in [
        (MailProtocol::GmailApi, GoogleBroadScopeRequirement::NotRequired),
        (MailProtocol::Imap, required),
        (MailProtocol::Pop3, required),
    ] {
        assert_eq!(GoogleBroadScopeConsent::requirement(&registration(), protocol), expected);
    }
}

#[test]
fn resource_listing_the_full_mail_scope_is_broad_even_without_the_flag() {
    let unflagged = OAuthResource { requires_broad_scope: false, ..gmail_imap_pop() };
    assert!(GoogleBroadScopeConsent::is_broad(&unflagged));
    assert!(!GoogleBroadScopeConsent::is_broad(&gmail_api()));
}

#[tokio::test]
async fn without_acknowledgement_sign_in_is_refused_before_the_browser_opens() {
    let h = Harness::new();
    assert_eq!(sign_in(&h, gmail_imap_pop()).await.unwrap_err().kind, TokenFailureKind::ConsentRequired);
    assert!(h.browser.url().is_none());
    assert_eq!(h.http.count(), 0);
}

#[tokio::test]
async fn acknowledgement_in_standard_mode_is_refused() {
    let h = Harness::new();
    let _ack = h.consent.acknowledge("google", "gmail-imap-pop", Standard);
    assert_eq!(sign_in(&h, gmail_imap_pop()).await.unwrap_err().kind, TokenFailureKind::ConsentRequired);
    assert!(h.browser.url().is_none());
}

#[tokio::test]
async fn acknowledgement_for_another_resource_or_registration_is_refused() {
    let h = Harness::new();
    for (registration, resource) in [("my-google", "gmail-imap-pop"), ("google", "gmail-api")] {
        let _ack = h.consent.acknowledge(registration, resource, Advanced);
        assert!(sign_in(&h, gmail_imap_pop()).await.is_err());
    }
    assert!(h.browser.url().is_none());
}

#[tokio::test]
async fn advanced_acknowledgement_allows_one_sign_in_with_the_full_mail_scope() {
    let h = Harness::new();
    h.respond_with_tokens(&format!("{EMAIL_SCOPE} {FULL_MAIL_SCOPE}"), SUBJECT, true);
    {
        let _ack = h.consent.acknowledge("google", "gmail-imap-pop", Advanced);
        let result = sign_in(&h, gmail_imap_pop()).await.unwrap();
        assert!(result.granted_scopes.iter().any(|s| s == FULL_MAIL_SCOPE));
    }
    assert_eq!(h.browser.scopes(), ["openid", "email", FULL_MAIL_SCOPE]);
    // Single use: a second sign-in needs a new confirmation.
    assert_eq!(sign_in(&h, gmail_imap_pop()).await.unwrap_err().kind, TokenFailureKind::ConsentRequired);
}

#[tokio::test]
async fn withdrawn_or_expired_acknowledgement_is_refused() {
    let h = Harness::new();
    drop(h.consent.acknowledge("google", "gmail-imap-pop", Advanced));
    assert!(sign_in(&h, gmail_imap_pop()).await.is_err());
    let _stale = h.consent.acknowledge("google", "gmail-imap-pop", Advanced);
    h.clock.advance(GoogleBroadScopeConsent::ACKNOWLEDGEMENT_LIFETIME);
    assert!(sign_in(&h, gmail_imap_pop()).await.is_err());
    assert!(h.browser.url().is_none());
}

#[tokio::test]
async fn gmail_api_needs_no_acknowledgement() {
    let h = Harness::new();
    h.respond_normally();
    sign_in(&h, gmail_api()).await.unwrap();
    assert!(!h.browser.parameters()["scope"].contains("mail.google.com"));
}

#[tokio::test]
async fn silent_full_mail_scope_is_refused_for_standard_accounts_and_allowed_for_advanced() {
    let h = Harness::new();
    h.store_refresh_token().await;
    h.http.respond(|_| json(200, &token_json(None, FULL_MAIL_SCOPE, false)));
    let request = token_request(gmail_imap_pop(), AccessMode::ReadOnly);
    let mut account = bound("google", Some(SUBJECT));
    let cancel = CancellationToken::new();
    let error = h.client.get_token_silent(&h.registration, &account, &request, &cancel).await.unwrap_err();
    assert_eq!(error.kind, TokenFailureKind::NotConfigured);
    assert_eq!(h.http.count(), 0);

    account.mode = Advanced;
    let token = h.client.get_token_silent(&h.registration, &account, &request, &cancel).await.unwrap();
    assert_eq!(token.resource_id, "gmail-imap-pop");
}
