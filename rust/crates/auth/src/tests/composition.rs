use super::*;
use crate::{AuthDependencies, AuthOptions, check_scopes, compose, google::GoogleOAuthClient};
use mailmonitor_core::{CancellationToken, platform::ExternalLauncher};

struct NoLauncher;
impl ExternalLauncher for NoLauncher {
    fn open_url(&self, _: &Url) -> bool {
        false
    }
    fn open_file(&self, _: &std::path::Path) -> bool {
        false
    }
}

fn dependencies(options: AuthOptions) -> AuthDependencies {
    AuthDependencies {
        registry: FakeRegistry::new(vec![microsoft_registration(), google::registration()]),
        secrets: Arc::new(FakeSecrets::default()),
        launcher: Arc::new(NoLauncher),
        clock: FakeClock::new(),
        options,
    }
}

#[tokio::test]
async fn compose_wires_google_and_microsoft() {
    let services = compose(dependencies(AuthOptions::default())).unwrap();
    let cancel = CancellationToken::new();
    // Google reached its client: there is no stored sign-in.
    let account = account(MailProtocol::GmailApi, "google", Some(google::SUBJECT));
    let error = services.tokens.get_token_silent(&account, &cancel).await.unwrap_err();
    assert_eq!(error.kind, TokenFailureKind::InteractionRequired);

    // The browser variant is used so that the test does not touch the Windows account broker.
    let options = AuthOptions { use_windows_broker: false, ..Default::default() };
    let services = compose(dependencies(options)).unwrap();
    let account = super::account(MailProtocol::Imap, "microsoft", Some("oid-1.tid-1"));
    let error = services.tokens.get_token_silent(&account, &cancel).await.unwrap_err();
    assert_eq!(error.kind, TokenFailureKind::InteractionRequired);
    assert_eq!(GoogleOAuthClient::REFRESH_MARGIN, TimeDelta::minutes(5));
}

#[test]
fn compose_rejects_invalid_options() {
    let options = AuthOptions { application_name: " ".into(), ..Default::default() };
    assert!(compose(dependencies(options)).is_err());
}

#[test]
fn scope_policy_allows_mail_access_scopes_only() {
    for (scope, allowed) in [
        (IMAP_SCOPE, true),
        ("https://mail.google.com/", true),
        ("https://www.googleapis.com/auth/gmail.modify", true),
        ("https://graph.microsoft.com/Mail.Send", false),
        ("https://www.googleapis.com/auth/gmail.send", false),
        ("https://outlook.office365.com/.default", false),
        ("openid", false),
        ("two words", false),
    ] {
        assert_eq!(check_scopes(&strings(&[scope])).is_ok(), allowed, "{scope}");
    }
}
