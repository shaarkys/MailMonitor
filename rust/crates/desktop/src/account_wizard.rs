//! Account wizard: finds the settings, tests the connection and adds the account. Nothing is stored before "Finish".

use crate::{
    account_form::{self as form, Environment, FolderChoice},
    app::App,
    connection_tester::{Cancelled, TestOutcome},
    display, oauth_registrations,
    sign_in::{self, OAuthChoice, ProviderFamily},
    strings::{find, tr, trf},
    ui::{
        self, AccountWizardWindow, CandidateItem, FolderCheck, TestResult, WizardCommand, WizardFields, WizardPage, WizardView,
    },
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::{
    ApplicationError,
    accounts::{AccountValidationError, validator},
};
use mailmonitor_core::{
    account_setup::{
        AccountDiscoveryOptions, AccountDiscoveryResult, AccountDiscoveryService, DiscoveredConfiguration, DiscoveryError,
        DiscoverySource, DiscoveryStep, email,
    },
    accounts::{
        AccessMode, AccountId, AccountSettings, AuthenticationKind, MailProtocol, OAuthAccountSettings, OAuthConfigurationMode,
        ServerEndpoint, TransportSecurity, palette,
    },
    authentication::{OAuthProviderRegistry, OAuthSignInResult},
    messages::FolderRole,
    providers::{ProviderCapabilities, ProviderErrorCategory},
    secrets::SecretStoreAvailability,
};
use mailmonitor_security::text::clean_single_line;
use mailmonitor_setup::discovery::{AccountDiscovery, dns::SystemDnsResolver, http::TlsHttpTransport};
use slint::{ComponentHandle, ModelRc, VecModel};
use std::{cell::RefCell, future::Future, pin::Pin, rc::Rc, sync::Arc, time::Duration};
use tokio_util::sync::CancellationToken;
use zeroize::Zeroizing;

ui::app_windows!(AccountWizardWindow);

const PROTOCOLS: [MailProtocol; 2] = [MailProtocol::Imap, MailProtocol::Pop3];
const AUTHENTICATIONS: [AuthenticationKind; 2] = [AuthenticationKind::Password, AuthenticationKind::AppPassword];
const DEFAULT_POLL_MINUTES: i32 = 5;

struct SignedIn {
    choice: OAuthChoice,
    result: OAuthSignInResult,
    access: AccessMode,
}

/// The sign-in offer on the results page.
#[derive(Default)]
struct Offer {
    family: Option<ProviderFamily>,
    provider: String,
    button: String,
    ready: bool,
    advanced: &'static str,
    explanation: String,
    host: String,
    settings: bool,
}

struct State {
    page: WizardPage,
    fields: WizardFields,
    password: Zeroizing<String>,
    error: String,
    busy: Option<&'static str>,
    discovery: Option<AccountDiscoveryResult>,
    provider: String,
    preset_id: Option<String>,
    help_url: Option<String>,
    minimum_poll: Option<i32>,
    offer: Offer,
    /// The account signs in with OAuth instead of a password.
    oauth: bool,
    protocols: Vec<MailProtocol>,
    choices: Vec<OAuthChoice>,
    signed_in: Option<SignedIn>,
    test: Option<(AccountSettings, Result<TestOutcome, Cancelled>)>,
    folders: Vec<FolderChoice>,
    folder_notice: &'static str,
}

fn pick<T>(options: &[T], index: i32) -> Option<&T> {
    usize::try_from(index).ok().and_then(|i| options.get(i))
}

fn is_password(kind: &AuthenticationKind) -> bool {
    AUTHENTICATIONS.contains(kind)
}

fn is_usable(candidate: &DiscoveredConfiguration) -> bool {
    candidate.server.is_some()
        && PROTOCOLS.contains(&candidate.protocol)
        && candidate.supported_authentication.iter().any(is_password)
}

fn password_kind(candidate: &DiscoveredConfiguration) -> AuthenticationKind {
    let supports = |kind| candidate.supported_authentication.contains(&kind);
    if candidate.requires_app_password || supports(AuthenticationKind::AppPassword) && !supports(AuthenticationKind::Password) {
        AuthenticationKind::AppPassword
    } else {
        AuthenticationKind::Password
    }
}

fn source_text(source: DiscoverySource) -> &'static str {
    find(&format!("DiscoverySource_{source:?}")).unwrap_or_else(|| tr("State_Unknown"))
}

/// Line of the log: which source was asked and with what result. The target is a domain or an address of a server.
fn step_text(step: &DiscoveryStep) -> String {
    let outcome = find(&format!("DiscoveryOutcome_{:?}", step.outcome)).unwrap_or_else(|| tr("State_Unknown"));
    trf("Wizard_LogLine", &[source_text(step.source), &clean_single_line(&step.target, 200), outcome])
}

fn candidate_item(candidate: &DiscoveredConfiguration) -> CandidateItem {
    let usable = is_usable(candidate);
    let protocol = display::protocol(candidate.protocol);
    let endpoint = candidate
        .server
        .as_ref()
        .map_or_else(|| tr("Wizard_Candidate_ApiEndpoint").into(), |s| format!("{}:{}", clean_single_line(&s.host, 255), s.port));
    let security = candidate.server.as_ref().map_or("", |s| display::transport_security(s.security));
    let source = source_text(candidate.source);
    let recommended = candidate.recommended && usable;
    let unverified = candidate.source == DiscoverySource::Guess || !candidate.is_verified;
    let problem = if usable {
        ""
    } else if candidate.supported_authentication.contains(&AuthenticationKind::OAuth2) {
        tr("Wizard_Candidate_OAuthOnly")
    } else {
        tr("Wizard_Candidate_NotSupported")
    };
    let join =
        |parts: &[&str], separator: &str| parts.iter().filter(|p| !p.is_empty()).copied().collect::<Vec<_>>().join(separator);
    let flags = [if recommended { tr("Wizard_Recommended") } else { "" }, if unverified { tr("Wizard_Unverified") } else { "" }];
    CandidateItem {
        accessible_name: join(&[protocol, &endpoint, security, source, flags[0], flags[1], problem], ", ").into(),
        caption: join(&[security, source], " · ").into(),
        protocol: protocol.into(),
        endpoint: endpoint.into(),
        problem: problem.into(),
        usable,
        recommended,
        unverified,
        outside: candidate.is_host_outside_email_domain,
    }
}

impl State {
    fn new() -> Self {
        Self {
            page: WizardPage::Address,
            fields: WizardFields {
                candidate: -1,
                port: form::port_for(MailProtocol::Imap, TransportSecurity::ImplicitTls),
                poll: DEFAULT_POLL_MINUTES,
                notifications: true,
                ..Default::default()
            },
            password: Zeroizing::default(),
            error: String::new(),
            busy: None,
            discovery: None,
            provider: String::new(),
            preset_id: None,
            help_url: None,
            minimum_poll: None,
            offer: Offer::default(),
            oauth: false,
            protocols: vec![],
            choices: vec![],
            signed_in: None,
            test: None,
            folders: vec![],
            folder_notice: "",
        }
    }

    fn protocol(&self) -> MailProtocol {
        pick(&PROTOCOLS, self.fields.protocol).copied().unwrap_or(MailProtocol::Imap)
    }
    fn security(&self) -> TransportSecurity {
        pick(&form::SECURITY, self.fields.security).copied().unwrap_or(TransportSecurity::ImplicitTls)
    }
    fn access(&self) -> AccessMode {
        pick(&form::ACCESS, self.fields.access).copied().unwrap_or_default()
    }
    fn candidates(&self) -> &[DiscoveredConfiguration] {
        self.discovery.as_ref().map_or(&[], |d| &d.candidates)
    }
    fn candidate(&self) -> Option<&DiscoveredConfiguration> {
        pick(self.candidates(), self.fields.candidate)
    }
    fn choice(&self) -> Option<&OAuthChoice> {
        pick(&self.choices, self.fields.registration)
    }
    fn help_link(&self) -> Option<&str> {
        self.candidate().and_then(|c| c.help_url.as_deref()).or(self.help_url.as_deref())
    }
    fn address(&self) -> Option<String> {
        email::normalize(&self.fields.email).map(|a| a.address())
    }

    /// Takes over the fields as edited and adjusts what depends on them.
    fn edit(&mut self, new: WizardFields, choices: impl Fn(ProviderFamily, MailProtocol) -> Vec<OAuthChoice>) {
        if self.busy.is_some() {
            // The work that runs belongs to the fields as they were.
            return;
        }
        let (protocol, security) = (self.protocol(), self.security());
        let old = std::mem::replace(&mut self.fields, new);
        if self.oauth && old.oauth_protocol != self.fields.oauth_protocol {
            // The protocol decides about the recipient of the tokens: it needs another sign-in.
            self.show_choices(choices);
        } else if self.oauth && old.registration != self.fields.registration {
            self.forget_sign_in();
        }
        if old.access != self.fields.access {
            // The permissions follow the access mode.
            self.signed_in = None;
        }
        let default_port = self.fields.port == form::port_for(protocol, security);
        if (protocol, security) != (self.protocol(), self.security()) && default_port {
            self.fields.port = form::port_for(self.protocol(), self.security());
        }
        if protocol != self.protocol() && !self.oauth {
            self.follow_protocol(protocol);
        }
    }

    /// The discovered server of the other protocol replaces a discovered server; a typed one stays.
    fn follow_protocol(&mut self, previous: MailProtocol) {
        let Some(host) = form::normalize_host(&self.fields.host) else { return };
        let protocol = self.protocol();
        let hosts = |c: &DiscoveredConfiguration| c.server.as_ref().is_some_and(|s| s.host.eq_ignore_ascii_case(&host));
        let discovered = self.candidates().iter().any(|c| c.protocol == previous && hosts(c));
        let server = self.candidates().iter().find(|c| c.protocol == protocol && is_usable(c)).and_then(|c| c.server.clone());
        if let Some(server) = server.filter(|_| discovered) {
            self.set_server(&server);
        }
    }

    fn set_server(&mut self, server: &ServerEndpoint) {
        self.fields.host = server.host.as_str().into();
        self.fields.port = server.port;
        self.fields.security = form::index_of(&form::SECURITY, &server.security);
    }

    fn forget_sign_in(&mut self) {
        self.signed_in = None;
        self.fields.acknowledged = false;
    }

    fn leave_oauth(&mut self) {
        self.oauth = false;
        self.signed_in = None;
    }

    // Discovery

    fn show_discovery(&mut self, result: AccountDiscoveryResult, provider: Option<String>) {
        let usable = |recommended: bool| result.candidates.iter().position(|c| is_usable(c) && (c.recommended || !recommended));
        self.fields.candidate = usable(true).or_else(|| usable(false)).map_or(-1, |i| i as i32);
        let recognized = result.recognized_provider_id.as_ref();
        let of_preset = result.candidates.iter().find(|c| recognized.is_some() && c.preset_id.as_ref() == recognized);
        self.help_url =
            of_preset.and_then(|c| c.help_url.clone()).or_else(|| result.candidates.iter().find_map(|c| c.help_url.clone()));
        self.provider = provider.map(|p| clean_single_line(&p, 100)).unwrap_or_default();
        self.discovery = Some(result);
    }

    fn method_text(&self) -> String {
        match self.candidate().filter(|c| is_usable(c)) {
            Some(candidate) => {
                let app_password = password_kind(candidate) == AuthenticationKind::AppPassword;
                let key = if app_password { "Wizard_RecommendedMethod_AppPassword" } else { "Wizard_RecommendedMethod_Password" };
                trf(key, &[display::protocol(candidate.protocol)])
            }
            None => tr("Wizard_NoPasswordMethod").into(),
        }
    }

    fn apply_candidate(&mut self) {
        let Some((candidate, server)) = self.candidate().and_then(|c| Some((c.clone(), c.server.clone()?))) else { return };
        self.fields.protocol = form::index_of(&PROTOCOLS, &candidate.protocol);
        self.set_server(&server);
        let typed = || self.address().unwrap_or_else(|| self.fields.email.trim().into());
        self.fields.user = candidate.user_name.clone().unwrap_or_else(typed).into();
        self.fields.authentication = form::index_of(&AUTHENTICATIONS, &password_kind(&candidate));
        self.preset_id = candidate.preset_id;
        self.help_url = candidate.help_url.or(self.help_url.take());
        self.minimum_poll = candidate.minimum_poll_interval.filter(|m| !m.is_zero()).map(|m| m.as_secs().div_ceil(60) as i32);
        if let Some(minutes) = self.minimum_poll {
            self.fields.poll = self.fields.poll.max(minutes.min(form::MAX_POLL_MINUTES));
        }
    }

    // Sign-in

    fn begin_oauth(&mut self, choices: impl Fn(ProviderFamily, MailProtocol) -> Vec<OAuthChoice>) {
        let Some(family) = self.offer.family else { return };
        self.oauth = true;
        self.error.clear();
        self.protocols = PROTOCOLS.into_iter().filter(|p| choices(family, *p).iter().any(|c| c.can_sign_in)).collect();
        self.fields.oauth_protocol = 0;
        self.show_choices(choices);
        self.page = WizardPage::SignIn;
    }

    fn show_choices(&mut self, choices: impl Fn(ProviderFamily, MailProtocol) -> Vec<OAuthChoice>) {
        self.forget_sign_in();
        let protocol = pick(&self.protocols, self.fields.oauth_protocol).copied();
        self.choices = match (self.offer.family, protocol) {
            (Some(family), Some(protocol)) => choices(family, protocol).into_iter().filter(|c| c.can_sign_in).collect(),
            _ => vec![],
        };
        self.fields.registration = 0;
        if let Some(protocol) = protocol {
            self.fields.protocol = form::index_of(&PROTOCOLS, &protocol);
        }
    }

    /// The server of the provider: only one that may receive the tokens.
    fn oauth_server(&self, choice: &OAuthChoice) -> ServerEndpoint {
        let allowed = &choice.resource.allowed_hosts;
        let discovered = self
            .candidates()
            .iter()
            .filter(|c| c.protocol == choice.protocol && c.supported_authentication.contains(&AuthenticationKind::OAuth2));
        let accepted = |server: &&ServerEndpoint| allowed.iter().any(|h| h.eq_ignore_ascii_case(&server.host));
        if let Some(server) = discovered.filter_map(|c| c.server.as_ref()).find(accepted) {
            return server.clone();
        }
        let prefix = if choice.protocol == MailProtocol::Pop3 { "pop" } else { "imap" };
        let host = allowed.iter().map(|h| h.to_lowercase()).find(|h| h.starts_with(prefix));
        ServerEndpoint {
            host: host.or_else(|| allowed.first().map(|h| h.to_lowercase())).unwrap_or_default(),
            port: form::port_for(choice.protocol, TransportSecurity::ImplicitTls),
            security: TransportSecurity::ImplicitTls,
        }
    }

    // The account

    fn account(&self) -> AccountSettings {
        let fields = &self.fields;
        let mut account = AccountSettings::new(AccountId::default(), "", self.protocol());
        let mut fallback = None;
        if let Some(signed_in) = self.signed_in.as_ref().filter(|_| self.oauth) {
            let choice = &signed_in.choice;
            let email = email::normalize(&signed_in.result.email_address).map(|a| a.address()).or_else(|| self.address());
            account.protocol = choice.protocol;
            account.preset_id =
                self.candidates().iter().filter(|c| c.protocol == choice.protocol).find_map(|c| c.preset_id.clone());
            account.user_name = email.clone();
            account.email_address = email;
            account.server = Some(self.oauth_server(choice));
            account.authentication.kind = AuthenticationKind::OAuth2;
            account.authentication.oauth = Some(OAuthAccountSettings {
                registration_id: choice.registration.id.clone(),
                mode: choice.mode,
                provider_account_id: Some(signed_in.result.provider_account_id.clone()),
            });
            account.access_mode = signed_in.access;
            fallback = Some(choice.display_name());
        } else {
            account.preset_id = self.preset_id.clone();
            account.email_address = self.address();
            account.user_name = Some(fields.user.trim().into());
            account.server = Some(ServerEndpoint {
                host: form::normalize_host(&fields.host).unwrap_or_else(|| fields.host.trim().into()),
                port: fields.port,
                security: self.security(),
            });
            account.authentication.kind =
                pick(&AUTHENTICATIONS, fields.authentication).copied().unwrap_or(AuthenticationKind::Password);
            account.access_mode = self.access();
        }
        let typed = [fields.name.trim(), fields.your_name.trim()].into_iter().find(|n| !n.is_empty()).map(str::to_owned);
        let name = typed.or_else(|| account.email_address.clone()).or(fallback).unwrap_or_else(|| fields.host.trim().into());
        account.display_name = name.chars().take(form::MAX_NAME_LENGTH).collect();
        account.poll_interval = Duration::from_secs(fields.poll.max(0) as u64 * 60);
        account.monitored_folders = form::selected_ids(&self.folders);
        account.notifications.enabled = fields.notifications;
        account.color = palette::normalize(Some(&fields.color));
        account
    }

    fn validate(&self, env: &Environment) -> Option<String> {
        let fields = &self.fields;
        let problem = if self.oauth {
            self.signed_in.is_none().then(|| tr("Wizard_SignIn_Required"))
        } else {
            form::check_server(&fields.host, fields.port, true, &*env.presets)
                .or_else(|| form::check_user_name(&fields.user))
                .or_else(|| form::check_password(&self.password))
        };
        let refused = || {
            validator::validate(&self.account()).first().map(|e: &AccountValidationError| form::validation_error(*e).to_owned())
        };
        problem.map(str::to_owned).or_else(|| form::check_poll_interval(fields.poll)).or_else(refused)
    }

    /// The successful test was made with this connection.
    fn is_tested(&self, account: &AccountSettings) -> bool {
        let key = |a: &AccountSettings| {
            let oauth = a.authentication.oauth.as_ref().map(|o| (o.registration_id.clone(), o.provider_account_id.clone()));
            (a.protocol, a.server.clone(), a.user_name.clone(), a.authentication.kind, oauth)
        };
        matches!(&self.test, Some((tested, Ok(outcome))) if outcome.success() && key(tested) == key(account))
    }

    fn test_succeeded(&self) -> bool {
        matches!(&self.test, Some((_, Ok(outcome))) if outcome.success())
    }

    /// Shows the folders of the server, or the last page for accounts without folders.
    fn leave_test(&mut self) {
        let Some((_, Ok(outcome))) = &self.test else { return };
        if self.protocol() != MailProtocol::Imap || !outcome.capabilities.has(ProviderCapabilities::FOLDERS) {
            self.folders.clear();
            return self.show_finish();
        }
        let selected = form::selected_ids(&self.folders);
        let mut folders = outcome.folders.clone();
        form::sort_folders(&mut folders);
        let failed = outcome.folder_list_failed;
        let is_selected = |f: &mailmonitor_core::messages::MailFolder| {
            if selected.is_empty() { f.role == FolderRole::Inbox } else { selected.contains(&f.id) }
        };
        self.folders = folders.into_iter().map(|folder| FolderChoice { selected: is_selected(&folder), folder }).collect();
        self.folder_notice = match (failed, self.folders.is_empty()) {
            (true, _) => tr("Wizard_Folders_ListFailed"),
            (_, true) => tr("Wizard_Folders_None"),
            _ => "",
        };
        self.page = WizardPage::Folders;
    }

    fn show_finish(&mut self) {
        if self.fields.name.trim().is_empty() {
            self.fields.name = self.account().display_name.into();
        }
        self.page = WizardPage::Finish;
    }

    fn back(&mut self) {
        self.error.clear();
        self.page = match self.page {
            WizardPage::Settings if self.discovery.is_some() => WizardPage::Results,
            WizardPage::SignIn => WizardPage::Results,
            WizardPage::Test if self.oauth => WizardPage::SignIn,
            WizardPage::Test => WizardPage::Settings,
            WizardPage::Folders => WizardPage::Test,
            WizardPage::Finish if self.folders.is_empty() => WizardPage::Test,
            WizardPage::Finish => WizardPage::Folders,
            _ => WizardPage::Address,
        };
    }

    // Presentation

    fn can_next(&self) -> bool {
        self.busy.is_none()
            && match self.page {
                WizardPage::Address => !self.fields.email.trim().is_empty(),
                WizardPage::Results => self.candidate().is_some_and(is_usable),
                WizardPage::Test => self.test_succeeded(),
                WizardPage::SignIn => {
                    self.choice().is_some_and(|c| c.can_sign_in && (!c.requires_broad_scope || self.fields.acknowledged))
                }
                _ => true,
            }
    }

    /// Warns when the name of the server belongs to the other protocol.
    fn host_hint(&self) -> &'static str {
        let host = form::normalize_host(&self.fields.host).unwrap_or_default();
        match (host.split('.').next().unwrap_or_default(), self.protocol()) {
            ("imap" | "imap4" | "imaps", MailProtocol::Pop3) => tr("Wizard_Hint_HostLooksImap"),
            ("pop" | "pop3" | "pops", MailProtocol::Imap) => tr("Wizard_Hint_HostLooksPop3"),
            _ => "",
        }
    }

    fn summary(&self) -> String {
        let account = self.account();
        let Some(server) = &account.server else { return String::new() };
        let folders = if account.monitored_folders.is_empty() {
            tr("Wizard_Summary_Inbox").to_owned()
        } else {
            let names = self.folders.iter().filter(|f| f.selected).map(|f| crate::navigation::folder_label(&f.folder));
            names.collect::<Vec<_>>().join(", ")
        };
        let user = clean_single_line(account.user_name.as_deref().unwrap_or_default(), 320);
        let minutes = (account.poll_interval.as_secs() / 60).to_string();
        let mut lines = vec![
            trf(
                "Wizard_Summary_Server",
                &[
                    display::protocol(account.protocol),
                    &clean_single_line(&server.host, 255),
                    &server.port.to_string(),
                    display::transport_security(server.security),
                ],
            ),
            trf("Wizard_Summary_User", &[&user, display::authentication_kind(account.authentication.kind)]),
            trf("Wizard_Summary_Access", &[display::access_mode(account.access_mode), &minutes]),
            if account.protocol == MailProtocol::Imap {
                trf("Wizard_Summary_Folders", &[&folders])
            } else {
                tr("Wizard_Summary_Pop3Inbox").into()
            },
        ];
        if let Some(signed_in) = self.signed_in.as_ref().filter(|_| self.oauth) {
            let host = signed_in.choice.authorization_host.as_deref().unwrap_or_else(|| tr("Accounts_NotSet"));
            lines.push(trf("Wizard_Summary_OAuth", &[&signed_in.choice.label(), host]));
        }
        lines.join("\n")
    }

    /// Advice about the app password helps after a refused password.
    fn offers_help_after_test(&self) -> bool {
        let refused = matches!(&self.test, Some((_, Ok(TestOutcome { failure: Some((category, _)), .. })))
            if matches!(category, ProviderErrorCategory::AuthenticationFailed | ProviderErrorCategory::PolicyBlocked));
        refused && !self.oauth && self.help_link().is_some()
    }

    fn test_result(&self) -> TestResult {
        match &self.test {
            None => TestResult::default(),
            Some((_, Err(Cancelled))) => TestResult {
                shown: true,
                title: tr("Wizard_Test_CancelledTitle").into(),
                message: tr("Wizard_Test_Cancelled").into(),
                ..Default::default()
            },
            Some((account, Ok(outcome))) => {
                let category = outcome.failure.as_ref().map(|(category, _)| *category);
                let refused =
                    matches!(category, Some(ProviderErrorCategory::AuthenticationFailed | ProviderErrorCategory::PolicyBlocked));
                let hint = match category {
                    _ if refused && self.oauth => tr("Wizard_Hint_OAuth"),
                    Some(category) => form::test_hint(category, self.help_link().is_some()),
                    None => "",
                };
                form::test_result(account, outcome, "", Some(hint))
            }
        }
    }

    fn view(&self) -> WizardView {
        let page = match self.page {
            WizardPage::Address => "Address",
            WizardPage::Results => "Results",
            WizardPage::Settings => "Settings",
            WizardPage::SignIn => "SignIn",
            WizardPage::Test => "Test",
            WizardPage::Folders => "Folders",
            WizardPage::Finish => "Finish",
        };
        let pop3 = self.protocol() == MailProtocol::Pop3;
        let total = if pop3 { 5 } else { 6 };
        let step = match self.page {
            WizardPage::Address => 1,
            WizardPage::Results => 2,
            WizardPage::Settings | WizardPage::SignIn => 3,
            WizardPage::Test => 4,
            WizardPage::Folders => 5,
            WizardPage::Finish => total,
        };
        let next = match self.page {
            WizardPage::Address => "Wizard_FindSettings",
            WizardPage::SignIn if self.signed_in.is_none() => "Wizard_SignIn_Button",
            WizardPage::Settings | WizardPage::SignIn => "Wizard_TestConnection",
            WizardPage::Finish => "Wizard_Finish",
            _ => "Wizard_Next",
        };
        let app_password = pick(&AUTHENTICATIONS, self.fields.authentication) == Some(&AuthenticationKind::AppPassword);
        let choice = self.choice();
        let advanced = choice.is_some_and(|c| c.mode == OAuthConfigurationMode::Advanced);
        let signed_in = self.signed_in.as_ref().map(|s| {
            let email = clean_single_line(&s.result.email_address, 320);
            trf("Wizard_SignIn_SignedInAs", &[if email.is_empty() { tr("Accounts_NotSet") } else { &email }])
        });
        WizardView {
            page: self.page,
            title: tr(&format!("Wizard_{page}_Title")).into(),
            subtitle: tr(&format!("Wizard_{page}_Subtitle")).into(),
            step: trf("Wizard_Step", &[&step.to_string(), &total.to_string()]).into(),
            next: tr(next).into(),
            can_next: self.can_next(),
            can_back: self.busy.is_none(),
            busy: self.busy.is_some(),
            busy_text: self.busy.unwrap_or_default().into(),
            error: self.error.as_str().into(),
            pop3_warning: pop3,
            help_link: self.help_link().is_some(),
            provider: self.provider.as_str().into(),
            method: self.method_text().into(),
            no_usable: !self.candidates().iter().any(is_usable),
            oauth_button: self.offer.button.as_str().into(),
            oauth_ready: self.offer.ready,
            oauth_advanced: self.offer.advanced.into(),
            oauth_explanation: self.offer.explanation.as_str().into(),
            oauth_host: self.offer.host.as_str().into(),
            oauth_settings: self.offer.settings,
            password_label: tr(if app_password { "Wizard_AppPassword" } else { "Wizard_Password" }).into(),
            host_hint: self.host_hint().into(),
            minimum_poll: self.minimum_poll.map(|m| trf("Wizard_MinimumPoll", &[&m.to_string()])).unwrap_or_default().into(),
            sign_in_provider: self.offer.provider.as_str().into(),
            sign_in_registration: choice.map(OAuthChoice::label).unwrap_or_default().into(),
            sign_in_mode: tr(if advanced { "Wizard_SignIn_ModeAdvanced" } else { "Wizard_SignIn_ModeStandard" }).into(),
            sign_in_host: choice.and_then(|c| c.authorization_host.as_deref()).unwrap_or_else(|| tr("Accounts_NotSet")).into(),
            token_hosts: choice.map(OAuthChoice::token_hosts).unwrap_or_default().into(),
            broad_scope: choice.is_some_and(|c| c.requires_broad_scope),
            signed_in: signed_in.unwrap_or_default().into(),
            test_help: self.offers_help_after_test(),
            folder_notice: self.folder_notice.into(),
            summary: if self.page == WizardPage::Finish { self.summary().into() } else { Default::default() },
        }
    }

    fn notes(&self) -> Vec<&'static str> {
        let mut notes = vec![];
        for note in self.candidate().into_iter().flat_map(|c| &c.notes) {
            if let Some(text) = find(note.key()).filter(|t| !notes.contains(t)) {
                notes.push(text);
            }
        }
        notes
    }
}

type ShowRegistrations = Box<dyn Fn() -> Pin<Box<dyn Future<Output = ()>>>>;

/// State and actions of the wizard; without the window, so that tests can run it.
struct WizardModel {
    env: Environment,
    discovery: Arc<dyn AccountDiscoveryService>,
    show_registrations: ShowRegistrations,
    state: RefCell<State>,
    /// Cancels the work that runs.
    work: RefCell<CancellationToken>,
    /// Held while a command runs.
    running: tokio::sync::Mutex<()>,
    saved: RefCell<Option<AccountSettings>>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
    close: RefCell<Option<Rc<dyn Fn()>>>,
}

impl WizardModel {
    fn new(env: Environment, discovery: Arc<dyn AccountDiscoveryService>, show_registrations: ShowRegistrations) -> Rc<Self> {
        Rc::new(Self {
            env,
            discovery,
            show_registrations,
            state: RefCell::new(State::new()),
            work: RefCell::default(),
            running: tokio::sync::Mutex::new(()),
            saved: RefCell::default(),
            changed: RefCell::default(),
            close: RefCell::default(),
        })
    }

    fn call(action: &RefCell<Option<Rc<dyn Fn()>>>) {
        let action = action.borrow().clone();
        if let Some(action) = action {
            action();
        }
    }

    fn change<T>(&self, action: impl FnOnce(&mut State) -> T) -> T {
        let result = action(&mut self.state.borrow_mut());
        Self::call(&self.changed);
        result
    }

    fn edit(&self, fields: WizardFields) {
        self.change(|s| s.edit(fields, |family, protocol| self.env.sign_in.choices(family, protocol)));
    }

    fn fail(&self, text: impl Into<String>) {
        self.change(|s| s.error = text.into());
    }

    fn begin(&self, text: &'static str) -> CancellationToken {
        let cancel = CancellationToken::new();
        *self.work.borrow_mut() = cancel.clone();
        self.change(|s| s.busy = Some(tr(text)));
        cancel
    }

    /// Stops the work and forgets the password; the window closes.
    fn abandon(&self) {
        self.work.borrow().cancel();
        self.state.borrow_mut().password = Zeroizing::default();
    }

    async fn run(self: Rc<Self>, command: WizardCommand) {
        match command {
            WizardCommand::Stop => return self.work.borrow().cancel(),
            WizardCommand::Cancel => return Self::call(&self.close),
            _ => {}
        }
        let Ok(_running) = self.running.try_lock() else { return };
        match command {
            WizardCommand::Next if self.state.borrow().can_next() => self.next().await,
            WizardCommand::Back => self.change(State::back),
            WizardCommand::Manual => self.change(|s| {
                s.error.clear();
                s.leave_oauth();
                if s.fields.host.is_empty()
                    && let Some(address) = s.address()
                {
                    s.fields.user = address.into();
                }
                s.page = WizardPage::Settings;
            }),
            WizardCommand::Oauth => self.change(|s| s.begin_oauth(|family, protocol| self.env.sign_in.choices(family, protocol))),
            WizardCommand::Registrations => {
                (self.show_registrations)().await;
                self.refresh_offer();
            }
            WizardCommand::Retry => self.test().await,
            WizardCommand::Help => self.open_help().await,
            _ => {}
        }
    }

    async fn next(&self) {
        self.change(|s| s.error.clear());
        let (page, signed_in) = (self.state.borrow().page, self.state.borrow().signed_in.is_some());
        match page {
            WizardPage::Address => self.discover().await,
            WizardPage::Results => self.change(|s| {
                s.leave_oauth();
                s.apply_candidate();
                s.page = WizardPage::Settings;
            }),
            WizardPage::Settings => self.test().await,
            WizardPage::SignIn => {
                if signed_in || self.sign_in().await {
                    self.test().await;
                }
            }
            WizardPage::Test => {
                self.choose_color().await;
                self.change(State::leave_test);
            }
            WizardPage::Folders => self.change(State::show_finish),
            WizardPage::Finish => self.finish().await,
        }
    }

    async fn discover(&self) {
        let (address, allow_ispdb_lookup) = (self.state.borrow().address(), self.state.borrow().fields.allow_ispdb);
        let Some(address) = address else { return self.fail(tr("Wizard_Error_InvalidAddress")) };
        // Asking the public database is only done with the consent of the user.
        let options = AccountDiscoveryOptions { allow_ispdb_lookup, ..Default::default() };
        let cancel = self.begin("Wizard_Discovering");
        let result = self.discovery.discover(&address, &options, &cancel).await;
        self.state.borrow_mut().busy = None;
        match result {
            Ok(result) => {
                tracing::info!(count = result.candidates.len(), provider = ?result.recognized_provider_id, "Account discovery finished");
                let name = |id: &String| self.env.presets.find(id).map_or_else(|| id.clone(), |p| p.display_name.clone());
                let provider = result.recognized_provider_id.as_ref().map(name);
                self.state.borrow_mut().show_discovery(result, provider);
                self.refresh_offer();
                self.change(|s| s.page = WizardPage::Results);
            }
            Err(DiscoveryError::Cancelled) => self.fail(tr("Wizard_DiscoveryCancelled")),
            Err(DiscoveryError::InvalidAddress) => self.fail(tr("Wizard_Error_InvalidAddress")),
            Err(error) => {
                tracing::warn!(%error, "The account discovery failed");
                self.fail(tr("Wizard_DiscoveryFailed"));
            }
        }
    }

    /// Decides which sign-in the results page offers.
    fn refresh_offer(&self) {
        let id = self.state.borrow().discovery.as_ref().and_then(|d| d.oauth_registration_id.clone());
        let Some(id) = id else { return self.change(|s| s.offer = Offer::default()) };
        let registration = OAuthProviderRegistry::find(&*self.env.sign_in.registry, &id);
        let family = registration.as_ref().map_or(ProviderFamily::Other, |r| sign_in::family_of(r));
        let provider = clean_single_line(registration.as_ref().map_or(id.as_str(), |r| &r.display_name), 60);
        let usable = PROTOCOLS.into_iter().flat_map(|p| self.env.sign_in.choices(family, p)).find(|c| c.can_sign_in);
        let host = usable
            .as_ref()
            .map(|c| trf("Wizard_OAuth_Host", &[c.authorization_host.as_deref().unwrap_or_else(|| tr("Accounts_NotSet"))]));
        let (ready, explanation) = match family {
            // The standard sign-in to Gmail needs the Gmail API, which this version does not have.
            ProviderFamily::Google => (false, tr("Wizard_OAuth_GoogleStandardUnavailable").to_owned()),
            ProviderFamily::Microsoft if usable.is_some() => (true, tr("Wizard_OAuth_MicrosoftReady").to_owned()),
            ProviderFamily::Microsoft => (false, trf("Wizard_OAuth_NoRegistration", &[&provider])),
            ProviderFamily::Other => (false, trf("Wizard_OAuth_NoImplementation", &[&provider])),
        };
        let offer = Offer {
            family: Some(family),
            button: trf("Wizard_OAuth_SignIn", &[&provider]),
            provider,
            ready,
            advanced: if family == ProviderFamily::Google && usable.is_some() { tr("Wizard_OAuth_GoogleAdvanced") } else { "" },
            explanation,
            host: host.unwrap_or_default(),
            settings: usable.is_none() && family != ProviderFamily::Other,
        };
        self.change(|s| s.offer = offer);
    }

    async fn sign_in(&self) -> bool {
        let (choice, access, hint) = {
            let state = self.state.borrow();
            (state.choice().cloned(), state.access(), state.address())
        };
        let Some(choice) = choice else { return false };
        let cancel = self.begin("Wizard_SignIn_Busy");
        let result = self.env.sign_in.sign_in(&choice, access, hint, None, &cancel).await;
        let bound = match &result {
            Ok(result) => self.is_bound(&choice.registration.id, &result.provider_account_id).await,
            Err(_) => Some(false),
        };
        self.state.borrow_mut().busy = None;
        match (result, bound) {
            (Err(failure), _) => self.fail(sign_in::failure_text(&failure, &choice.display_name())),
            (Ok(_), None) => self.fail(tr("OAuth_Error_Unknown")),
            // A second account would share the sign-in, and removing one would revoke it for both.
            (Ok(_), Some(true)) => self.fail(tr("Wizard_SignIn_AlreadyAdded")),
            (Ok(result), Some(false)) => {
                self.change(|s| s.signed_in = Some(SignedIn { choice, result, access }));
                return true;
            }
        }
        false
    }

    /// `None` when the accounts cannot be read.
    async fn is_bound(&self, registration: &str, identity: &str) -> Option<bool> {
        match self.env.accounts.get_accounts().await {
            Ok(accounts) => Some(sign_in::is_bound_to_other_account(&accounts, registration, identity, None)),
            Err(error) => {
                tracing::warn!(%error, "The accounts could not be read");
                None
            }
        }
    }

    async fn test(&self) {
        let problem = self.state.borrow().validate(&self.env);
        if let Some(problem) = problem {
            return self.change(|s| {
                s.error = problem;
                s.page = if s.oauth { WizardPage::SignIn } else { WizardPage::Settings };
            });
        }
        let (account, password) = {
            let mut state = self.state.borrow_mut();
            state.test = None;
            state.error.clear();
            state.page = WizardPage::Test;
            // A sign-in gives its token to the provider without a password.
            let password = (!state.oauth).then(|| Zeroizing::new(state.password.as_bytes().to_vec()));
            (AccountSettings { id: AccountId::new_random(), ..state.account() }, password)
        };
        let cancel = self.begin("Wizard_Testing");
        let folders = account.protocol == MailProtocol::Imap;
        let outcome = self.env.tester.test(account.clone(), password, folders, cancel).await;
        self.change(|s| {
            s.busy = None;
            s.test = Some((account, outcome));
        });
    }

    /// Proposes the first colour that no other account uses.
    async fn choose_color(&self) {
        if !self.state.borrow().fields.color.is_empty() {
            return;
        }
        let accounts = self.env.accounts.get_accounts().await.unwrap_or_else(|error| {
            tracing::warn!(%error, "The accounts could not be read for a default colour");
            vec![]
        });
        self.state.borrow_mut().fields.color = palette::next_color(accounts.iter().map(|a| a.color.as_deref())).into();
    }

    async fn finish(&self) {
        let (problem, account, password) = {
            let state = self.state.borrow();
            let account = state.account();
            let problem = form::check_name(&state.fields.name).map(str::to_owned).or_else(|| state.validate(&self.env));
            // Changed after the test.
            let problem = problem.or_else(|| (!state.is_tested(&account)).then(|| tr("Wizard_Error_TestAgain").to_owned()));
            (problem, account, (!state.oauth).then(|| Zeroizing::new(state.password.as_bytes().to_vec())))
        };
        if let Some(problem) = problem {
            return self.fail(problem);
        }
        let cancel = self.begin("Wizard_Saving");
        let result = match &password {
            Some(password) => self.add_with_password(account, password, &cancel).await,
            None => self.add_signed_in(account, &cancel).await,
        };
        self.state.borrow_mut().busy = None;
        match result {
            Ok(added) => {
                tracing::info!(account = %added.id, protocol = ?added.protocol, "Account added in the wizard");
                *self.saved.borrow_mut() = Some(added);
                self.change(|s| s.password = Zeroizing::default());
                Self::call(&self.close);
            }
            Err(problem) => self.fail(problem),
        }
    }

    async fn add_with_password(
        &self,
        account: AccountSettings,
        password: &[u8],
        cancel: &CancellationToken,
    ) -> Result<AccountSettings, String> {
        // Without a working secret store nothing is saved, neither an account without its password nor the password elsewhere.
        match self.env.secrets.status().await.availability {
            SecretStoreAvailability::Available => {}
            SecretStoreAvailability::Locked => return Err(tr("Wizard_SecretStoreLocked").into()),
            _ => return Err(tr("Wizard_SecretStoreUnavailable").into()),
        }
        let accounts = &self.env.accounts;
        // Disabled until it has its password, so that monitoring does not start too early.
        let added = accounts.add(AccountSettings { is_enabled: false, ..account }, cancel).await.map_err(save_failure)?;
        let result = match accounts.set_password(added.id, password, cancel).await {
            Ok(stored) => accounts.set_enabled(added.id, true, cancel).await.map(|()| stored),
            Err(error) => Err(error),
        };
        match result {
            Ok(stored) => Ok(AccountSettings { is_enabled: true, ..stored }),
            Err(error) => {
                let mut text = save_failure(error);
                if let Err(error) = accounts.remove(added.id, &CancellationToken::new()).await {
                    tracing::error!(account = %added.id, %error, "The account could not be removed after a failed save");
                    text = format!("{text} {}", tr("Wizard_RollbackFailed"));
                }
                Err(text)
            }
        }
    }

    async fn add_signed_in(&self, account: AccountSettings, cancel: &CancellationToken) -> Result<AccountSettings, String> {
        let identity =
            account.authentication.oauth.as_ref().and_then(|o| Some((o.registration_id.clone(), o.provider_account_id.clone()?)));
        let Some((registration, identity)) = identity else { return Err(tr("Wizard_SignIn_Required").into()) };
        match self.is_bound(&registration, &identity).await {
            Some(false) => self.env.accounts.add(account, cancel).await.map_err(save_failure),
            Some(true) => Err(tr("Wizard_SignIn_AlreadyAdded").into()),
            None => Err(tr("Wizard_SaveFailed").into()),
        }
    }

    /// Opens the help page of the provider after a question that shows its address.
    async fn open_help(&self) {
        let url = self.state.borrow().help_link().and_then(|u| url::Url::parse(u).ok()).filter(|u| u.scheme() == "https");
        let Some(url) = url else { return };
        let message = trf("Wizard_OpenHelpMessage", &[url.host_str().unwrap_or_default(), url.as_str()]);
        if self.env.dialogs.confirm(tr("Wizard_OpenHelpTitle"), &message, tr("Link_OpenButton"), false).await
            && !self.env.launcher.open_url(&url)
        {
            self.fail(tr("Wizard_OpenHelpFailed"));
        }
    }
}

fn save_failure(error: ApplicationError) -> String {
    tracing::warn!(kind = ?std::mem::discriminant(&error), "Saving the account failed");
    match error {
        ApplicationError::Secret(_) => tr("Wizard_SecretStoreUnavailable").into(),
        ApplicationError::Validation(failure) => form::validation_errors(&failure.codes),
        ApplicationError::Cancelled => tr("Wizard_SaveCancelled").into(),
        _ => tr("Wizard_SaveFailed").into(),
    }
}

/// Lists that are updated in place, so that the focused control survives.
#[derive(Default)]
struct Lists {
    candidates: Rc<VecModel<CandidateItem>>,
    folders: Rc<VecModel<FolderCheck>>,
    colors: Rc<VecModel<ui::ColorChoice>>,
}

fn create_window() -> Result<(AccountWizardWindow, Lists), slint::PlatformError> {
    let window = AccountWizardWindow::new()?;
    let lists = Lists::default();
    window.set_candidates(ModelRc::from(lists.candidates.clone()));
    window.set_folders(ModelRc::from(lists.folders.clone()));
    window.set_colors(ModelRc::from(lists.colors.clone()));
    form::update_model(&lists.colors, form::color_choices(None));
    window.set_protocols(ui::texts(PROTOCOLS.map(display::protocol)));
    window.set_authentications(ui::texts(AUTHENTICATIONS.map(display::authentication_kind)));
    window.set_securities(ui::texts(form::security_texts()));
    window.set_access_modes(ui::texts(form::access_texts()));
    Ok((window, lists))
}

fn render(state: &State, window: &AccountWizardWindow, lists: &Lists) {
    form::update_model(&lists.candidates, state.candidates().iter().map(candidate_item).collect());
    form::update_model(&lists.folders, form::folder_checks(&state.folders));
    window.set_notes(ui::texts(state.notes()));
    window.set_log(ui::texts(state.discovery.iter().flat_map(|d| d.steps.iter().map(step_text))));
    window.set_oauth_protocols(ui::texts(state.protocols.iter().map(|p| sign_in::protocol_label(*p))));
    window.set_registrations(ui::texts(state.choices.iter().map(OAuthChoice::label)));
    window.set_test(state.test_result());
    if window.get_fields() != state.fields {
        window.set_fields(state.fields.clone());
    }
    if window.get_password() != state.password.as_str() {
        window.set_password(state.password.as_str().into());
    }
    window.set_view(state.view());
}

fn connect(model: &Rc<WizardModel>, window: &AccountWizardWindow, lists: Lists) {
    let (weak_model, weak) = (Rc::downgrade(model), window.as_weak());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model.state.borrow(), &window, &lists);
        }
    }));
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_edited(move || {
        if let Some(window) = weak.upgrade() {
            editing.edit(window.get_fields());
        }
    });
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_password_edited(move || {
        if let Some(window) = weak.upgrade() {
            let password = Zeroizing::new(window.get_password().to_string());
            editing.change(|s| s.password = password);
        }
    });
    let editing = model.clone();
    window.on_folder_toggled(move |index, on| {
        editing.change(|s| {
            if let Some(folder) = s.folders.get_mut(index as usize) {
                folder.selected = on;
            }
        });
    });
    let commands = model.clone();
    window.on_command(move |command| ui::spawn(commands.clone().run(command)));
}

/// Shows the wizard and waits for it; the added account, or nothing when it was cancelled.
pub async fn add_account(app: &Rc<App>) -> Option<AccountSettings> {
    if app.windows.activate(WindowKind::AccountWizard) {
        return None;
    }
    let env = Environment::new(app)?;
    let failed = |error: &dyn std::fmt::Display| {
        tracing::error!(%error, "The account wizard could not be created");
        app.notify(tr("Wizard_WindowTitle"), tr("Notify_WindowFailed"), true);
    };
    let http = TlsHttpTransport::new().map_err(|e| failed(&e)).ok()?;
    let registry = app.services.oauth.registry.clone();
    let discovery = AccountDiscovery::new(Arc::new(http), Arc::new(SystemDnsResolver), env.presets.clone(), registry);
    let owner = Rc::downgrade(app);
    let show_registrations: ShowRegistrations = Box::new(move || {
        let app = owner.upgrade();
        Box::pin(async move {
            if let Some(app) = app {
                oauth_registrations::show(&app).await;
            }
        })
    });
    let (window, lists) = create_window().map_err(|e| failed(&e)).ok()?;
    let model = WizardModel::new(env, Arc::new(discovery), show_registrations);
    connect(&model, &window, lists);
    WizardModel::call(&model.changed);

    let abandoning = model.clone();
    let guard = move || {
        abandoning.abandon();
        true
    };
    let options =
        ShowOptions { kind: Some(WindowKind::AccountWizard), modal: true, guard: Some(Rc::new(guard)), ..Default::default() };
    let id = app.windows.show(&window, options);
    let windows = Rc::downgrade(&app.windows);
    *model.close.borrow_mut() = Some(Rc::new(move || {
        if let Some(windows) = windows.upgrade() {
            windows.request_close(id);
        }
    }));
    drop(window);
    app.windows.closed(id).await;
    model.abandon();
    // A save that was cancelled too late still counts.
    let _idle = model.running.lock().await;
    model.saved.take()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, folder, imap_account, success, tls_detail},
        strings::{Language, test_language},
    };
    use async_trait::async_trait;
    use mailmonitor_core::account_setup::{DiscoveryNote, DiscoveryStepOutcome};
    use std::sync::{Mutex, atomic::Ordering};

    #[derive(Default)]
    struct FakeDiscovery {
        result: Mutex<Option<AccountDiscoveryResult>>,
        asked: Mutex<Vec<(String, AccountDiscoveryOptions)>>,
    }

    #[async_trait]
    impl AccountDiscoveryService for FakeDiscovery {
        async fn discover(
            &self,
            address: &str,
            options: &AccountDiscoveryOptions,
            cancel: &CancellationToken,
        ) -> Result<AccountDiscoveryResult, DiscoveryError> {
            self.asked.lock().unwrap().push((address.into(), options.clone()));
            let result = self.result.lock().unwrap().clone();
            match result {
                Some(result) => Ok(result),
                None => {
                    cancel.cancelled().await;
                    Err(DiscoveryError::Cancelled)
                }
            }
        }
    }

    fn candidate(protocol: MailProtocol, host: &str, port: i32) -> DiscoveredConfiguration {
        DiscoveredConfiguration {
            source: DiscoverySource::BuiltInPreset,
            protocol,
            server: Some(ServerEndpoint { host: host.into(), port, security: TransportSecurity::ImplicitTls }),
            supported_authentication: vec![AuthenticationKind::Password],
            oauth_registration_id: None,
            user_name_template: None,
            user_name: Some("user@example.com".into()),
            preset_id: Some("example".into()),
            requires_app_password: false,
            help_url: Some("https://help.example.com/mail".into()),
            notes: vec![],
            minimum_poll_interval: None,
            is_verified: true,
            is_host_outside_email_domain: false,
            recommended: protocol == MailProtocol::Imap,
        }
    }

    fn discovered(candidates: Vec<DiscoveredConfiguration>, registration: Option<&str>) -> AccountDiscoveryResult {
        AccountDiscoveryResult {
            email_address: "user@example.com".into(),
            domain: "example.com".into(),
            candidates,
            recognized_provider_id: Some("example".into()),
            oauth_registration_id: registration.map(str::to_owned),
            steps: vec![DiscoveryStep {
                source: DiscoverySource::BuiltInPreset,
                target: "example.com".into(),
                outcome: DiscoveryStepOutcome::Found,
                detail: None,
                candidate_count: 2,
            }],
        }
    }

    fn both() -> AccountDiscoveryResult {
        discovered(
            vec![candidate(MailProtocol::Imap, "imap.example.com", 993), candidate(MailProtocol::Pop3, "pop.example.com", 995)],
            None,
        )
    }

    struct Wizard {
        model: Rc<WizardModel>,
        discovery: Arc<FakeDiscovery>,
        closed: Rc<std::cell::Cell<bool>>,
    }

    impl Wizard {
        fn new(fixture: &Fixture, result: Option<AccountDiscoveryResult>) -> Self {
            let discovery = Arc::new(FakeDiscovery { result: Mutex::new(result), ..Default::default() });
            let model = WizardModel::new(fixture.environment(), discovery.clone(), Box::new(|| Box::pin(async {})));
            let closed = Rc::new(std::cell::Cell::new(false));
            let flag = closed.clone();
            *model.close.borrow_mut() = Some(Rc::new(move || flag.set(true)));
            let wizard = Self { model, discovery, closed };
            wizard.edit(|f| f.email = "User@Example.com".into());
            wizard
        }
        fn edit(&self, change: impl FnOnce(&mut WizardFields)) {
            let mut fields = self.state().fields.clone();
            change(&mut fields);
            self.model.edit(fields);
        }
        fn state(&self) -> std::cell::Ref<'_, State> {
            self.model.state.borrow()
        }
        fn password(&self, text: &str) {
            self.model.change(|s| s.password = Zeroizing::new(text.into()));
        }
        async fn run(&self, command: WizardCommand) {
            self.model.clone().run(command).await;
        }
        async fn next(&self) -> WizardPage {
            self.run(WizardCommand::Next).await;
            self.state().page
        }
        fn error(&self) -> String {
            self.state().error.clone()
        }
    }

    fn folders() -> TestOutcome {
        success(ProviderCapabilities::FOLDERS, vec![folder("Work", FolderRole::None), folder("INBOX", FolderRole::Inbox)])
    }

    #[tokio::test]
    async fn a_password_account_is_found_tested_and_added() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.add(AccountSettings { color: Some(palette::COLORS[0].into()), ..imap_account() }).await;
        fixture.set_outcome(folders());
        let wizard = Wizard::new(&fixture, Some(both()));
        assert_eq!(wizard.next().await, WizardPage::Results);
        {
            let asked = wizard.discovery.asked.lock().unwrap();
            assert_eq!(asked[0].0, "User@example.com");
            assert!(!asked[0].1.allow_ispdb_lookup, "only with the consent of the user");
        }
        assert_eq!(wizard.state().fields.candidate, 0);
        assert_eq!(wizard.next().await, WizardPage::Settings);
        assert_eq!(wizard.next().await, WizardPage::Settings);
        assert_eq!(wizard.error(), tr("Wizard_Error_PasswordRequired"));
        wizard.password("typed password");
        assert_eq!(wizard.next().await, WizardPage::Test);
        assert_eq!(wizard.next().await, WizardPage::Folders);
        assert_eq!(form::selected_ids(&wizard.state().folders), ["INBOX"]);
        assert_eq!(fixture.stored().await.len(), 1, "nothing is stored before the end");
        assert_eq!(wizard.next().await, WizardPage::Finish);
        assert_eq!(wizard.state().fields.color, palette::COLORS[1]);
        assert!(wizard.state().summary().contains("imap.example.com:993"));
        wizard.edit(|f| f.name = "Mine".into());
        wizard.next().await;
        assert!(wizard.closed.get() && wizard.state().password.is_empty());

        let added = wizard.model.saved.take().unwrap();
        let stored = fixture.stored().await.into_iter().find(|a| a.id == added.id).unwrap();
        assert_eq!(stored, added);
        assert!(stored.is_enabled);
        assert_eq!((stored.display_name.as_str(), stored.access_mode), ("Mine", AccessMode::ReadOnly));
        assert_eq!(stored.monitored_folders, ["INBOX"]);
        assert_eq!(fixture.password(&stored).await.as_deref(), Some("typed password"));
        assert!(!fixture.files_contain("typed password"));
    }

    #[tokio::test]
    async fn an_invalid_address_and_a_stopped_search_stay_on_the_first_page() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let wizard = Wizard::new(&fixture, None);
        wizard.edit(|f| f.email = "not an address".into());
        assert_eq!(wizard.next().await, WizardPage::Address);
        assert_eq!(wizard.error(), tr("Wizard_Error_InvalidAddress"));
        wizard.edit(|f| {
            f.email = "user@example.com".into();
            f.allow_ispdb = true;
        });
        let stop = async {
            tokio::task::yield_now().await;
            assert!(wizard.state().busy.is_some());
            wizard.run(WizardCommand::Next).await; // ignored while it runs
            wizard.run(WizardCommand::Stop).await;
        };
        tokio::join!(wizard.next(), stop);
        assert_eq!(wizard.error(), tr("Wizard_DiscoveryCancelled"));
        let asked = wizard.discovery.asked.lock().unwrap();
        assert!(asked.len() == 1 && asked[0].1.allow_ispdb_lookup);
    }

    #[tokio::test]
    async fn the_protocol_brings_its_own_server_and_port() {
        let fixture = Fixture::new();
        let wizard = Wizard::new(&fixture, Some(both()));
        wizard.next().await;
        wizard.next().await;
        wizard.edit(|f| f.protocol = 1);
        assert_eq!((wizard.state().fields.host.as_str(), wizard.state().fields.port), ("pop.example.com", 995));
        assert!(wizard.state().view().pop3_warning);
        wizard.edit(|f| f.security = 1);
        assert_eq!(wizard.state().fields.port, 110);
        wizard.edit(|f| f.host = "imap.other.example".into());
        wizard.edit(|f| f.protocol = 0);
        assert_eq!(
            (wizard.state().fields.host.as_str(), wizard.state().fields.port),
            ("imap.other.example", 143),
            "a typed host stays"
        );
        assert!(wizard.state().host_hint().is_empty());
        wizard.edit(|f| f.protocol = 1);
        assert!(!wizard.state().host_hint().is_empty());
    }

    #[tokio::test]
    async fn a_password_never_goes_to_a_server_that_accepts_only_oauth() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let wizard = Wizard::new(&fixture, None);
        wizard.run(WizardCommand::Manual).await;
        assert_eq!(wizard.state().fields.user, "User@example.com");
        wizard.edit(|f| f.host = "outlook.office365.com".into());
        wizard.password("typed");
        assert_eq!(wizard.next().await, WizardPage::Settings);
        assert_eq!(wizard.error(), tr("Wizard_Error_OAuthOnlyHost"));
        assert!(fixture.tester.tested.lock().unwrap().is_empty());
        wizard.run(WizardCommand::Back).await;
        assert_eq!(wizard.state().page, WizardPage::Address, "without a search there are no results");
    }

    #[tokio::test]
    async fn a_provider_minimum_raises_the_interval_and_an_app_password_is_named() {
        let fixture = Fixture::new();
        let mut only = candidate(MailProtocol::Pop3, "pop.example.com", 995);
        only.minimum_poll_interval = Some(Duration::from_secs(901));
        only.requires_app_password = true;
        only.notes = vec![DiscoveryNote::GmailEnablePop, DiscoveryNote::GmailEnablePop];
        let wizard = Wizard::new(&fixture, Some(discovered(vec![only], None)));
        wizard.next().await;
        assert_eq!(wizard.state().notes().len(), 1);
        wizard.next().await;
        assert_eq!(wizard.state().fields.poll, 16);
        assert_eq!(wizard.state().account().authentication.kind, AuthenticationKind::AppPassword);
        assert!(!wizard.state().view().minimum_poll.is_empty());
    }

    #[tokio::test]
    async fn a_changed_connection_must_be_tested_again() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.set_outcome(success(ProviderCapabilities::NONE, vec![]));
        let wizard = Wizard::new(&fixture, Some(both()));
        wizard.next().await;
        wizard.next().await;
        wizard.password("typed");
        wizard.next().await;
        assert_eq!(wizard.next().await, WizardPage::Finish, "a server without folders");
        wizard.edit(|f| f.port = 1993);
        wizard.next().await;
        assert_eq!(wizard.error(), tr("Wizard_Error_TestAgain"));
        assert!(fixture.stored().await.is_empty() && !wizard.closed.get());
    }

    #[tokio::test]
    async fn a_failed_test_explains_itself_and_does_not_continue() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let wizard = Wizard::new(&fixture, Some(both()));
        wizard.next().await;
        wizard.next().await;
        wizard.password("typed");
        fixture.set_outcome(TestOutcome::failed(ProviderErrorCategory::TlsFailure, Some(tls_detail())));
        wizard.next().await;
        let shown = wizard.state().test_result();
        assert!(shown.has_certificate && !shown.success && !wizard.state().can_next());
        fixture.set_outcome(TestOutcome::failed(ProviderErrorCategory::AuthenticationFailed, None));
        wizard.run(WizardCommand::Retry).await;
        assert!(wizard.state().offers_help_after_test());
        assert_eq!(wizard.state().test_result().hint, tr("Wizard_Hint_AuthWithHelp"));
        wizard.run(WizardCommand::Help).await;
        assert!(fixture.launcher.0.load(Ordering::Relaxed));
        assert!(fixture.answers.asked.borrow()[0].1.contains("https://help.example.com/mail"));
    }

    #[tokio::test]
    async fn without_a_place_for_the_password_nothing_is_saved() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.set_outcome(success(ProviderCapabilities::NONE, vec![]));
        let wizard = Wizard::new(&fixture, Some(both()));
        wizard.next().await;
        wizard.next().await;
        wizard.password("typed");
        wizard.next().await;
        wizard.next().await;
        *fixture.secrets.availability.lock().unwrap() = SecretStoreAvailability::Locked;
        wizard.next().await;
        assert_eq!(wizard.error(), tr("Wizard_SecretStoreLocked"));
        *fixture.secrets.availability.lock().unwrap() = SecretStoreAvailability::Available;
        fixture.secrets.fail_create.store(true, Ordering::Relaxed);
        wizard.next().await;
        assert_eq!(wizard.error(), tr("Wizard_SecretStoreUnavailable"));
        assert!(fixture.stored().await.is_empty(), "the account was removed again");
        fixture.secrets.fail_create.store(false, Ordering::Relaxed);
        wizard.next().await;
        assert!(wizard.closed.get());
    }

    fn microsoft() -> AccountDiscoveryResult {
        let mut api = candidate(MailProtocol::Imap, "outlook.office365.com", 993);
        api.supported_authentication = vec![AuthenticationKind::OAuth2];
        discovered(vec![api], Some("test-microsoft"))
    }

    #[tokio::test]
    async fn a_microsoft_account_signs_in_without_a_password() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        fixture.set_outcome(folders());
        let wizard = Wizard::new(&fixture, Some(microsoft()));
        wizard.next().await;
        assert!(wizard.state().offer.ready && !wizard.state().can_next());
        wizard.run(WizardCommand::Oauth).await;
        assert_eq!(wizard.state().page, WizardPage::SignIn);
        assert!(fixture.tokens.requests.lock().unwrap().is_empty(), "only after a click");
        assert_eq!(wizard.next().await, WizardPage::Test);
        assert_eq!(fixture.tester.tested.lock().unwrap()[0].1, None);
        assert_eq!(wizard.next().await, WizardPage::Folders);
        wizard.next().await;
        wizard.next().await;
        let added = &fixture.stored().await[0];
        assert!(added.is_enabled && added.authentication.password_reference.is_none());
        assert_eq!(added.server.as_ref().unwrap().host, "outlook.office365.com");
        assert_eq!(added.authentication.oauth.as_ref().unwrap().provider_account_id.as_deref(), Some("subject-1"));

        // The same identity cannot be added twice.
        let again = Wizard::new(&fixture, Some(microsoft()));
        again.next().await;
        again.run(WizardCommand::Oauth).await;
        assert_eq!(again.next().await, WizardPage::SignIn);
        assert_eq!(again.error(), tr("Wizard_SignIn_AlreadyAdded"));
        assert!(again.state().signed_in.is_none());
    }

    #[tokio::test]
    async fn another_protocol_or_access_mode_needs_another_sign_in() {
        let fixture = Fixture::with_registrations();
        fixture.set_outcome(folders());
        let wizard = Wizard::new(&fixture, Some(microsoft()));
        wizard.next().await;
        wizard.run(WizardCommand::Oauth).await;
        for change in [(|f| f.access = 1) as fn(&mut WizardFields), |f| f.oauth_protocol = 1] {
            wizard.next().await;
            wizard.run(WizardCommand::Back).await;
            assert!(wizard.state().signed_in.is_some());
            wizard.edit(change);
            assert!(wizard.state().signed_in.is_none());
        }
        assert_eq!(wizard.state().protocol(), MailProtocol::Pop3);
        assert_eq!(fixture.tokens.requests.lock().unwrap()[1].access_mode, AccessMode::Manage);
    }

    #[tokio::test]
    async fn full_access_to_gmail_must_be_confirmed() {
        let fixture = Fixture::with_registrations();
        let wizard = Wizard::new(&fixture, Some(discovered(vec![], Some("test-google"))));
        wizard.next().await;
        assert!(!wizard.state().offer.ready && !wizard.state().offer.advanced.is_empty());
        wizard.run(WizardCommand::Oauth).await;
        assert!(wizard.state().view().broad_scope && !wizard.state().can_next());
        wizard.next().await;
        assert!(fixture.tokens.requests.lock().unwrap().is_empty());
        wizard.edit(|f| f.acknowledged = true);
        assert!(wizard.state().can_next());
        wizard.edit(|f| f.oauth_protocol = 1);
        assert!(!wizard.state().can_next(), "asked again for the other protocol");
    }

    #[tokio::test]
    async fn without_a_registration_the_settings_are_offered() {
        let fixture = Fixture::new();
        let id = {
            let snapshot = fixture.infrastructure.oauth.snapshot();
            snapshot.registrations.iter().find(|r| sign_in::family_of(r) == ProviderFamily::Google).unwrap().id.clone()
        };
        let wizard = Wizard::new(&fixture, Some(discovered(vec![], Some(&id))));
        wizard.next().await;
        let state = wizard.state();
        assert!(!state.offer.ready && state.offer.advanced.is_empty() && state.offer.settings);
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let fixture = Fixture::with_registrations();
            fixture.set_outcome(folders());
            let wizard = Wizard::new(&fixture, Some(both()));
            let (window, lists) = create_window().unwrap();
            connect(&wizard.model, &window, lists);
            WizardModel::call(&wizard.model.changed);
            let take = |name: &str| crate::shots::take(&window, &format!("wizard-{name}-{suffix}"), 760, 640);
            take("1address");
            wizard.next().await;
            take("2results");
            wizard.next().await;
            wizard.next().await;
            take("3settings");
            wizard.password("synthetic");
            fixture.set_outcome(TestOutcome::failed(ProviderErrorCategory::TlsFailure, Some(tls_detail())));
            wizard.next().await;
            take("4failed");
            fixture.set_outcome(folders());
            wizard.run(WizardCommand::Retry).await;
            take("4tested");
            wizard.next().await;
            take("5folders");
            wizard.next().await;
            take("6finish");
            crate::shots::take(&window, &format!("wizard-small-{suffix}"), 640, 520);
            window.hide().unwrap();

            let wizard = Wizard::new(&fixture, Some(microsoft()));
            let (window, lists) = create_window().unwrap();
            connect(&wizard.model, &window, lists);
            wizard.next().await;
            crate::shots::take(&window, &format!("wizard-7offer-{suffix}"), 760, 640);
            wizard.run(WizardCommand::Oauth).await;
            crate::shots::take(&window, &format!("wizard-8signin-{suffix}"), 760, 640);
            window.hide().unwrap();
        }
    }
}
