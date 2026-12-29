//! Window of the sign-in registrations: shows all of them and edits the user's own. Client IDs are shown shortened and a
//! stored client secret never.

use crate::{
    account_form::Ask,
    app::App,
    oauth_store::{OAuthRegistrationStore, OAuthStoreError},
    sign_in::{self, ProviderFamily},
    strings::{tr, trf},
    ui::{self, OAuthRegistrationsWindow, RegistrationCommand, RegistrationFields, RegistrationItem},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::accounts::AccountService;
use mailmonitor_core::{
    accounts::MailProtocol,
    authentication::{OAuthAccountTypes, OAuthClientKind, OAuthProviderRegistration, OAuthResource, OAuthScopeSets},
};
use mailmonitor_infrastructure::oauth::{OAuthRegistrationOrigin, authorization_host, validate_custom};
use mailmonitor_security::text::clean_single_line;
use slint::{ComponentHandle, ModelRc, VecModel};
use std::{
    cell::{Cell, RefCell},
    rc::Rc,
    sync::Arc,
};
use url::Url;
use zeroize::Zeroizing;

ui::app_windows!(OAuthRegistrationsWindow);

const CLIENT_ID_PREFIX: usize = 8;
const PROVIDERS: [ProviderFamily; 3] = [ProviderFamily::Microsoft, ProviderFamily::Google, ProviderFamily::Other];

fn provider_text(family: ProviderFamily) -> &'static str {
    tr(match family {
        ProviderFamily::Microsoft => "OAuthSettings_Provider_Microsoft",
        ProviderFamily::Google => "OAuthSettings_Provider_Google",
        ProviderFamily::Other => "OAuthSettings_Provider_Other",
    })
}

/// Only the beginning of the client ID.
fn client_id_text(client_id: Option<&str>) -> String {
    let id = client_id.unwrap_or_default().trim();
    if id.is_empty() {
        return tr("OAuthSettings_ClientId_NotSet").into();
    }
    let mut prefix: String = id.chars().take(CLIENT_ID_PREFIX).collect();
    if prefix.len() < id.len() {
        prefix.push('…');
    }
    trf("OAuthSettings_ClientId_Set", &[&clean_single_line(&prefix, CLIENT_ID_PREFIX + 1)])
}

struct Entry {
    item: RegistrationItem,
    /// The user's own registration as stored.
    stored: Option<OAuthProviderRegistration>,
}

fn entry(
    registration: &OAuthProviderRegistration,
    origin: OAuthRegistrationOrigin,
    stored: Option<OAuthProviderRegistration>,
    rejected: bool,
) -> Entry {
    let family = sign_in::family_of(registration);
    let status = if rejected {
        tr("OAuthSettings_Status_Rejected")
    } else if family == ProviderFamily::Other {
        tr("OAuthSettings_Status_NoSignIn")
    } else if registration.is_configured() {
        ""
    } else {
        tr("OAuthSettings_Status_NoClientId")
    };
    let (name, origin) = (clean_single_line(&registration.display_name, 100), sign_in::origin_text(origin));
    let client_id = client_id_text(registration.client_id.as_deref());
    let host = authorization_host(registration);
    let accessible =
        [name.as_str(), origin, &client_id, status].into_iter().filter(|t| !t.is_empty()).collect::<Vec<_>>().join(", ");
    let item = RegistrationItem {
        id: registration.id.as_str().into(),
        accessible_name: accessible.into(),
        name: name.into(),
        provider: provider_text(family).into(),
        origin: origin.into(),
        client_id: client_id.into(),
        host: host.map_or_else(|| tr("OAuthSettings_Host_None").into(), |h| trf("OAuthSettings_Host", &[&h])).into(),
        status: status.into(),
        configured: registration.is_configured(),
        own: stored.is_some(),
    };
    Entry { item, stored }
}

fn words(text: &str) -> Vec<String> {
    text.split([' ', ',', ';', '\n', '\r', '\t']).filter(|w| !w.is_empty()).map(str::to_owned).collect()
}

/// `Err` for anything but an https address; `Ok(None)` for an empty text.
fn https(text: &str) -> Result<Option<Url>, ()> {
    let text = text.trim();
    if text.is_empty() {
        return Ok(None);
    }
    let accepted = |u: &Url| u.scheme() == "https" && u.username().is_empty() && u.password().is_none() && u.fragment().is_none();
    Url::parse(text).ok().filter(accepted).map(Some).ok_or(())
}

fn parsed(url: &str) -> Url {
    Url::parse(url).expect("a constant address is valid")
}

fn tenant_of(authority: Option<&str>) -> Option<String> {
    let url = Url::parse(authority?).ok()?;
    Some(url.path().trim_matches('/').to_owned()).filter(|t| !t.is_empty())
}

fn fields_of(registration: &OAuthProviderRegistration) -> RegistrationFields {
    let url = |url: &Option<Url>| url.as_ref().map(Url::as_str).unwrap_or_default().into();
    let hosts = |protocol| registration.find_resource(protocol).map(|r| r.allowed_hosts.join(", ")).unwrap_or_default().into();
    let family = sign_in::family_of(registration);
    RegistrationFields {
        provider: PROVIDERS.iter().position(|p| *p == family).unwrap_or(2) as i32,
        id: registration.id.as_str().into(),
        name: registration.display_name.as_str().into(),
        client_id: registration.client_id.as_deref().unwrap_or_default().into(),
        tenant: registration
            .tenant
            .clone()
            .or_else(|| tenant_of(registration.authority.as_deref()))
            .unwrap_or_else(|| "common".into())
            .into(),
        remove_secret: false,
        authorization: url(&registration.authorization_endpoint),
        token: url(&registration.token_endpoint),
        revocation: url(&registration.revocation_endpoint),
        imap_hosts: hosts(MailProtocol::Imap),
        pop3_hosts: hosts(MailProtocol::Pop3),
        scopes: registration.resources.first().map(|r| r.scopes.read_only.join(" ")).unwrap_or_default().into(),
    }
}

/// The registration that the fields describe. `built_in` returns the resources of a registration of the application: an own
/// registration of Microsoft or Google can neither widen the permissions nor add receivers of the tokens.
fn build(
    fields: &RegistrationFields,
    built_in: impl Fn(&str) -> Vec<OAuthResource>,
) -> Result<OAuthProviderRegistration, &'static str> {
    let text = |value: &str, missing: &'static str| {
        let value = value.trim().to_owned();
        if value.is_empty() { Err(tr(missing)) } else { Ok(value) }
    };
    let mut registration = OAuthProviderRegistration {
        id: text(&fields.id, "OAuthSettings_Validation_IdRequired")?,
        display_name: text(&fields.name, "OAuthSettings_Validation_NameRequired")?,
        client_kind: OAuthClientKind::NativeAppPkce,
        client_id: Some(text(&fields.client_id, "OAuthSettings_Validation_ClientIdRequired")?),
        client_secret: None,
        authority: None,
        tenant: None,
        account_types: OAuthAccountTypes::default(),
        authorization_endpoint: None,
        token_endpoint: None,
        revocation_endpoint: None,
        redirect_uris: vec![parsed("http://127.0.0.1")],
        resources: vec![],
        email_domains: vec![],
        is_built_in: false,
    };
    match fields.provider {
        0 => {
            let tenant = text(&fields.tenant, "").unwrap_or_else(|_| "common".into());
            registration.client_kind = OAuthClientKind::Msal;
            registration.account_types = match tenant.to_lowercase().as_str() {
                "common" => OAuthAccountTypes::BOTH,
                "consumers" => OAuthAccountTypes::PERSONAL,
                _ => OAuthAccountTypes::WORK_OR_SCHOOL,
            };
            registration.authority = Some(format!("https://login.microsoftonline.com/{tenant}"));
            registration.tenant = Some(tenant);
            registration.redirect_uris =
                vec![parsed("http://localhost"), parsed("ms-appx-web://microsoft.aad.brokerplugin/{clientId}")];
            registration.resources = built_in("microsoft");
        }
        1 => {
            registration.authorization_endpoint = Some(parsed("https://accounts.google.com/o/oauth2/v2/auth"));
            registration.token_endpoint = Some(parsed("https://oauth2.googleapis.com/token"));
            registration.revocation_endpoint = Some(parsed("https://oauth2.googleapis.com/revoke"));
            registration.resources = built_in("google");
        }
        _ => {
            let invalid = |()| tr("OAuthSettings_Validation_Https");
            registration.authorization_endpoint = https(&fields.authorization).map_err(invalid)?;
            registration.token_endpoint = https(&fields.token).map_err(invalid)?;
            registration.revocation_endpoint = https(&fields.revocation).map_err(invalid)?;
            if registration.authorization_endpoint.is_none() || registration.token_endpoint.is_none() {
                return Err(invalid(()));
            }
            let scopes = words(&fields.scopes);
            if scopes.is_empty() {
                return Err(tr("OAuthSettings_Validation_ScopesRequired"));
            }
            for (id, protocol, hosts) in
                [("imap", MailProtocol::Imap, &fields.imap_hosts), ("pop3", MailProtocol::Pop3, &fields.pop3_hosts)]
            {
                let mut allowed_hosts: Vec<String> = vec![];
                for host in words(hosts).iter().map(|h| h.trim_end_matches('.').to_lowercase()) {
                    if !allowed_hosts.contains(&host) {
                        allowed_hosts.push(host);
                    }
                }
                if !allowed_hosts.is_empty() {
                    registration.resources.push(OAuthResource {
                        id: id.into(),
                        protocols: vec![protocol],
                        allowed_hosts,
                        scopes: OAuthScopeSets { read_only: scopes.clone(), manage: scopes.clone() },
                        requires_broad_scope: false,
                    });
                }
            }
            if registration.resources.is_empty() {
                return Err(tr("OAuthSettings_Validation_HostsRequired"));
            }
        }
    }
    Ok(registration)
}

/// The text for a reason of the validator (English, for the log); the first match counts.
fn localize(reason: &str) -> String {
    const TEXTS: [(&[&str], &str); 9] = [
        (&["identifier must be"], "OAuthSettings_Validation_IdFormat"),
        (&["identifier is already used"], "OAuthSettings_Validation_IdInUse"),
        (&["display name"], "OAuthSettings_Validation_NameRequired"),
        (&["client ID contains"], "OAuthSettings_Validation_ClientIdFormat"),
        (&["tenant", "MSAL authority"], "OAuthSettings_Validation_Tenant"),
        (&["genuine authorization server"], "OAuthSettings_Validation_BuiltInHosts"),
        (&["https", "endpoints"], "OAuthSettings_Validation_Https"),
        (&["allowed host", "DNS names"], "OAuthSettings_Validation_Hosts"),
        (&["scope"], "OAuthSettings_Validation_ScopesRequired"),
    ];
    let known = TEXTS.iter().find(|(parts, _)| parts.iter().any(|p| reason.contains(p)));
    known.map_or_else(|| trf("OAuthSettings_Validation_Other", &[reason]), |(_, key)| tr(key).into())
}

struct Edit {
    /// Id of the edited registration; none for a new one.
    id: Option<String>,
    fields: RegistrationFields,
    secret_stored: bool,
}

#[derive(Default)]
struct State {
    entries: Vec<Entry>,
    selected: Option<String>,
    edit: Option<Edit>,
    error: String,
}

impl State {
    fn index(&self) -> Option<usize> {
        let selected = self.selected.as_ref()?;
        self.entries.iter().position(|e| e.item.id.eq_ignore_ascii_case(selected))
    }
    fn own(&self) -> Option<OAuthProviderRegistration> {
        self.index().and_then(|i| self.entries[i].stored.clone())
    }
}

/// State and actions of the window; without the window, so that tests can run it.
struct RegistrationsModel {
    store: Arc<OAuthRegistrationStore>,
    accounts: Arc<AccountService>,
    dialogs: Rc<dyn Ask>,
    state: RefCell<State>,
    busy: Cell<bool>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

impl RegistrationsModel {
    fn new(store: Arc<OAuthRegistrationStore>, accounts: Arc<AccountService>, dialogs: Rc<dyn Ask>) -> Rc<Self> {
        Rc::new(Self { store, accounts, dialogs, state: RefCell::default(), busy: Cell::new(false), changed: RefCell::default() })
    }

    fn change(&self, action: impl FnOnce(&mut State)) {
        action(&mut self.state.borrow_mut());
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    fn fail(&self, text: impl Into<String>) {
        self.change(|s| s.error = text.into());
    }

    async fn reload(&self) {
        let stored = match self.store.user_registrations().await {
            Ok(stored) => stored,
            Err(error) => {
                tracing::warn!(%error, "The own sign-in registrations could not be read");
                return self.fail(tr("Notify_WindowFailed"));
            }
        };
        let snapshot = self.store.registry.snapshot();
        let mut entries: Vec<Entry> = snapshot
            .registrations
            .iter()
            .map(|registration| {
                let origin = snapshot.origin(&registration.id).unwrap_or(OAuthRegistrationOrigin::BuiltIn);
                let own = stored
                    .iter()
                    .find(|r| origin == OAuthRegistrationOrigin::User && r.id.eq_ignore_ascii_case(&registration.id));
                entry(registration, origin, own.cloned(), false)
            })
            .collect();
        // Refused registrations stay visible, so that they can be corrected or removed.
        for own in stored.iter().filter(|r| !r.id.trim().is_empty() && snapshot.find(&r.id).is_none()) {
            entries.push(entry(own, OAuthRegistrationOrigin::User, Some(own.clone()), true));
        }
        self.change(|s| {
            s.entries = entries;
            if s.index().is_none() {
                s.selected = None;
            }
        });
    }

    fn select(&self, index: i32) {
        self.change(|s| {
            if s.edit.is_none() {
                s.selected = usize::try_from(index).ok().and_then(|i| s.entries.get(i)).map(|e| e.item.id.to_string());
            }
        });
    }

    /// `fields` and `secret` are what the editor shows.
    async fn run(self: Rc<Self>, command: RegistrationCommand, fields: RegistrationFields, secret: Zeroizing<String>) {
        if self.busy.replace(true) {
            return;
        }
        let editing = self.state.borrow().edit.is_some();
        match command {
            RegistrationCommand::Add if !editing => self.add(),
            RegistrationCommand::Edit if !editing => self.edit().await,
            RegistrationCommand::Remove if !editing => self.remove().await,
            RegistrationCommand::Save if editing => self.save(fields, secret).await,
            RegistrationCommand::Cancel => self.change(|s| {
                s.edit = None;
                s.error.clear();
            }),
            _ => {}
        }
        self.busy.set(false);
        self.change(|_| ());
    }

    fn add(&self) {
        self.change(|s| {
            let used = |id: &String| s.entries.iter().any(|e| e.item.id.eq_ignore_ascii_case(id));
            let id = (1..1000).map(|i| format!("custom-{i}")).find(|id| !used(id)).unwrap_or_else(|| "custom".into());
            let fields = RegistrationFields { id: id.into(), tenant: "common".into(), ..Default::default() };
            s.edit = Some(Edit { id: None, fields, secret_stored: false });
            s.error.clear();
        });
    }

    async fn edit(&self) {
        let Some(registration) = self.state.borrow().own() else { return };
        let secret_stored = self.store.has_client_secret(&registration.id).await;
        self.change(|s| {
            s.edit = Some(Edit { fields: fields_of(&registration), id: Some(registration.id), secret_stored });
            s.error.clear();
        });
    }

    async fn save(&self, fields: RegistrationFields, secret: Zeroizing<String>) {
        let snapshot = self.store.registry.snapshot();
        let id = match &mut self.state.borrow_mut().edit {
            Some(edit) => {
                edit.fields = fields.clone();
                edit.id.clone()
            }
            None => return,
        };
        let resources =
            |id: &str| snapshot.registrations.iter().find(|r| r.is_built_in && r.id == id).map(|r| r.resources.clone());
        let registration = match build(&fields, |id| resources(id).unwrap_or_default()) {
            Ok(registration) => registration,
            Err(problem) => return self.fail(problem),
        };
        let edited = |r: &OAuthProviderRegistration| id.as_ref().is_some_and(|id| r.id.eq_ignore_ascii_case(id));
        let others: Vec<_> = snapshot.registrations.iter().filter(|r| !edited(r)).cloned().collect();
        if let Some(reason) = validate_custom(&registration, &others) {
            return self.fail(localize(&reason));
        }
        // Only Google has a client secret for desktop programs; for the others a stored one is deleted.
        let google = fields.provider == 1;
        let secret = match secret.trim() {
            typed if google && !typed.is_empty() => Some(typed),
            // Also for a new registration (an old one with the same name may have left a secret), and even when the store could not
            // tell whether there is one: a secret must never reach another provider.
            _ if fields.remove_secret || !google || id.is_none() => Some(""),
            _ => None,
        };
        match self.store.save(registration, secret).await {
            Ok(saved) => {
                self.change(|s| {
                    s.edit = None;
                    s.error.clear();
                    s.selected = Some(saved.id);
                });
                self.reload().await;
            }
            Err(error) => {
                tracing::warn!(%error, "The sign-in registration could not be saved");
                self.fail(tr(match error {
                    OAuthStoreError::Secret(_) => "OAuth_Error_SecretStore",
                    OAuthStoreError::Configuration(_) => "OAuthSettings_Error_SaveFailed",
                }));
            }
        }
    }

    async fn remove(&self) {
        let Some(registration) = self.state.borrow().own() else { return };
        let accounts = match self.accounts.get_accounts().await {
            Ok(accounts) => accounts,
            Err(error) => {
                tracing::warn!(%error, "The accounts could not be read");
                return self.fail(tr("OAuthSettings_Error_SaveFailed"));
            }
        };
        let uses = |id: &str| id.eq_ignore_ascii_case(&registration.id);
        let count = accounts.iter().filter(|a| a.authentication.oauth.as_ref().is_some_and(|o| uses(&o.registration_id))).count();
        let name = clean_single_line(&registration.display_name, 100);
        let message = if count > 0 {
            trf("OAuthSettings_Remove_InUse", &[&name, &count.to_string()])
        } else {
            trf("OAuthSettings_Remove_Message", &[&name])
        };
        if !self.dialogs.confirm(tr("OAuthSettings_Remove_Title"), &message, tr("OAuthSettings_Remove"), true).await {
            return;
        }
        if let Err(error) = self.store.remove(&registration.id).await {
            tracing::warn!(%error, "The sign-in registration could not be removed");
            return self.fail(tr("OAuthSettings_Error_SaveFailed"));
        }
        self.change(|s| s.error.clear());
        self.reload().await;
    }
}

fn create_window() -> Result<(OAuthRegistrationsWindow, Rc<VecModel<RegistrationItem>>), slint::PlatformError> {
    let window = OAuthRegistrationsWindow::new()?;
    let list = Rc::new(VecModel::default());
    window.set_registrations(ModelRc::from(list.clone()));
    window.set_providers(ui::texts(PROVIDERS.map(provider_text)));
    Ok((window, list))
}

fn render(state: &State, busy: bool, window: &OAuthRegistrationsWindow, list: &VecModel<RegistrationItem>) {
    crate::account_form::update_model(list, state.entries.iter().map(|e| e.item.clone()).collect());
    window.set_selected(state.index().map_or(-1, |i| i as i32));
    window.set_error(state.error.as_str().into());
    window.set_busy(busy);
    match &state.edit {
        Some(edit) => {
            window.set_adding(edit.id.is_none());
            window.set_secret_stored(edit.secret_stored);
            if !window.get_editing() {
                // From here on the window holds the texts until they are saved.
                window.set_fields(edit.fields.clone());
                window.set_secret(Default::default());
                window.set_editing(true);
            }
        }
        None => {
            window.set_secret(Default::default());
            window.set_editing(false);
        }
    }
}

fn connect(model: &Rc<RegistrationsModel>, window: &OAuthRegistrationsWindow, list: Rc<VecModel<RegistrationItem>>) {
    let (weak_model, weak) = (Rc::downgrade(model), window.as_weak());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model.state.borrow(), model.busy.get(), &window, &list);
        }
    }));
    let selecting = model.clone();
    window.on_select(move |index| selecting.select(index));
    let (commands, weak) = (model.clone(), window.as_weak());
    window.on_command(move |command| {
        if let Some(window) = weak.upgrade() {
            let secret = Zeroizing::new(window.get_secret().to_string());
            ui::spawn(commands.clone().run(command, window.get_fields(), secret));
        }
    });
}

/// Shows the registrations and waits until the window is closed.
pub async fn show(app: &Rc<App>) {
    if app.windows.activate(WindowKind::OAuthRegistrations) {
        return;
    }
    let (window, list) = match create_window() {
        Ok(created) => created,
        Err(error) => {
            tracing::error!(%error, "The window of the sign-in registrations could not be created");
            return app.notify(tr("OAuthSettings_Title"), tr("Notify_WindowFailed"), true);
        }
    };
    let model = RegistrationsModel::new(app.services.oauth.clone(), app.services.accounts.clone(), Rc::new(app.dialogs.clone()));
    connect(&model, &window, list);
    model.reload().await;
    let id =
        app.windows.show(&window, ShowOptions { kind: Some(WindowKind::OAuthRegistrations), modal: true, ..Default::default() });
    let windows = Rc::downgrade(&app.windows);
    window.on_done(move || {
        if let Some(windows) = windows.upgrade() {
            windows.request_close(id);
        }
    });
    let weak = window.as_weak();
    drop(window);
    app.windows.closed(id).await;
    if let Some(window) = weak.upgrade() {
        window.set_secret(Default::default());
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        config_updater::ConfigurationUpdater,
        oauth_store::client_secret_reference,
        strings::{Language, test_language},
    };
    use mailmonitor_core::{
        accounts::{AuthenticationKind, OAuthAccountSettings},
        secrets::SecretStore,
    };
    use std::sync::atomic::Ordering;

    fn model(fixture: &Fixture) -> Rc<RegistrationsModel> {
        let updater = Arc::new(ConfigurationUpdater::new(fixture.infrastructure.configuration.clone(), fixture.gate.clone()));
        let store = OAuthRegistrationStore::new(updater, fixture.secrets.clone(), fixture.infrastructure.oauth.clone());
        RegistrationsModel::new(Arc::new(store), fixture.accounts.clone(), fixture.answers.clone())
    }

    async fn run(
        model: &Rc<RegistrationsModel>,
        command: RegistrationCommand,
        change: impl FnOnce(&mut RegistrationFields),
        secret: &str,
    ) {
        let mut fields = model.state.borrow().edit.as_ref().map(|e| e.fields.clone()).unwrap_or_default();
        change(&mut fields);
        model.clone().run(command, fields, Zeroizing::new(secret.into())).await;
    }

    fn microsoft(fields: &mut RegistrationFields) {
        fields.name = "Mine".into();
        fields.client_id = "00000000-1111-2222-3333-444444444444".into();
    }
    fn google(fields: &mut RegistrationFields) {
        fields.provider = 1;
        fields.name = "My Google".into();
        fields.client_id = "1234567890-test.apps.googleusercontent.com".into();
    }
    fn generic(fields: &mut RegistrationFields) {
        fields.provider = 2;
        fields.name = "Example".into();
        fields.client_id = "client".into();
        fields.authorization = "https://login.example.com/authorize".into();
        fields.token = "https://login.example.com/token".into();
        fields.imap_hosts = "IMAP.example.com, imap.example.com.".into();
        fields.scopes = "mail.read offline".into();
    }

    #[tokio::test]
    async fn the_registrations_of_the_application_are_shown_but_not_edited() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = model(&fixture);
        model.reload().await;
        assert!(model.state.borrow().entries.len() >= 2);
        model.select(0);
        assert!(model.state.borrow().index().is_some());
        run(&model, RegistrationCommand::Edit, |_| (), "").await;
        run(&model, RegistrationCommand::Remove, |_| (), "").await;
        assert!(model.state.borrow().edit.is_none() && fixture.questions().is_empty());
    }

    #[tokio::test]
    async fn an_own_microsoft_registration_keeps_the_permissions_of_the_built_in_one() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = model(&fixture);
        model.reload().await;
        run(&model, RegistrationCommand::Add, |_| (), "").await;
        assert_eq!(model.state.borrow().edit.as_ref().unwrap().fields.id, "custom-1");
        run(&model, RegistrationCommand::Save, |_| (), "").await;
        assert_eq!(model.state.borrow().error, tr("OAuthSettings_Validation_NameRequired"));
        run(&model, RegistrationCommand::Save, microsoft, "").await;
        assert_eq!(model.state.borrow().error, "");
        let snapshot = fixture.infrastructure.oauth.snapshot();
        let own = snapshot.find("custom-1").unwrap();
        assert_eq!(own.resources, snapshot.find("microsoft").unwrap().resources);
        assert_eq!(own.authority.as_deref(), Some("https://login.microsoftonline.com/common"));
        assert!(own.redirect_uris.iter().any(|u| u.as_str().ends_with("/00000000-1111-2222-3333-444444444444")));
        {
            let state = model.state.borrow();
            let shown = &state.entries[state.index().unwrap()].item;
            assert!(shown.own && shown.client_id.contains("00000000…") && !shown.client_id.contains("1111"));
        }

        // The next one gets another id, and a used id is refused.
        run(&model, RegistrationCommand::Add, |_| (), "").await;
        let taken = |f: &mut RegistrationFields| {
            microsoft(f);
            f.id = "custom-1".into();
        };
        run(&model, RegistrationCommand::Save, taken, "").await;
        assert_eq!(model.state.borrow().error, tr("OAuthSettings_Validation_IdInUse"));
        run(&model, RegistrationCommand::Cancel, |_| (), "").await;
        assert!(model.state.borrow().edit.is_none());
    }

    #[tokio::test]
    async fn the_client_secret_of_google_is_kept_replaced_and_deleted_in_the_secret_store() {
        let fixture = Fixture::new();
        let model = model(&fixture);
        model.reload().await;
        let secret = async || fixture.secrets.read(&client_secret_reference("custom-1")).await.unwrap();
        run(&model, RegistrationCommand::Add, |_| (), "").await;
        fixture.secrets.fail_create.store(true, Ordering::Relaxed);
        run(&model, RegistrationCommand::Save, google, " typed-secret ").await;
        assert!(!model.state.borrow().error.is_empty() && fixture.configuration().await.custom_oauth_registrations.is_empty());
        fixture.secrets.fail_create.store(false, Ordering::Relaxed);
        run(&model, RegistrationCommand::Save, google, " typed-secret ").await;
        assert_eq!(secret().await.as_deref(), Some(b"typed-secret".as_slice()));
        assert!(!fixture.files_contain("typed-secret"));

        run(&model, RegistrationCommand::Edit, |_| (), "").await;
        assert!(model.state.borrow().edit.as_ref().unwrap().secret_stored);
        run(&model, RegistrationCommand::Save, |f| f.name = "Renamed".into(), "").await;
        assert!(secret().await.is_some(), "an empty field keeps it");
        run(&model, RegistrationCommand::Edit, |_| (), "").await;
        run(&model, RegistrationCommand::Save, |f| f.remove_secret = true, "").await;
        assert_eq!(secret().await, None);
    }

    #[tokio::test]
    async fn another_provider_needs_https_scopes_and_hosts() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = model(&fixture);
        model.reload().await;
        run(&model, RegistrationCommand::Add, |_| (), "").await;
        type Case = (fn(&mut RegistrationFields), &'static str);
        let cases: [Case; 7] = [
            (|f| f.token = "http://login.example.com/token".into(), "OAuthSettings_Validation_Https"),
            (|f| f.authorization = "".into(), "OAuthSettings_Validation_Https"),
            (|f| f.token = "https://user:pw@login.example.com/token".into(), "OAuthSettings_Validation_Https"),
            (|f| f.scopes = " ".into(), "OAuthSettings_Validation_ScopesRequired"),
            (|f| f.imap_hosts = "".into(), "OAuthSettings_Validation_HostsRequired"),
            (|f| f.imap_hosts = "192.0.2.1".into(), "OAuthSettings_Validation_Hosts"),
            (|f| f.imap_hosts = "outlook.office365.com".into(), "OAuthSettings_Validation_BuiltInHosts"),
        ];
        for (index, (change, expected)) in cases.into_iter().enumerate() {
            let fields = |f: &mut RegistrationFields| {
                generic(f);
                change(f);
            };
            run(&model, RegistrationCommand::Save, fields, "").await;
            assert_eq!(model.state.borrow().error, tr(expected), "case {index}");
        }
        run(&model, RegistrationCommand::Save, generic, "").await;
        let snapshot = fixture.infrastructure.oauth.snapshot();
        assert_eq!(snapshot.find("custom-1").unwrap().resources[0].allowed_hosts, ["imap.example.com"]);
        let state = model.state.borrow();
        assert_eq!(state.entries[state.index().unwrap()].item.status, tr("OAuthSettings_Status_NoSignIn"));
    }

    #[tokio::test]
    async fn removing_warns_about_accounts_that_use_it() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = model(&fixture);
        model.reload().await;
        run(&model, RegistrationCommand::Add, |_| (), "").await;
        run(&model, RegistrationCommand::Save, microsoft, "").await;
        let mut account = imap_account();
        account.server.as_mut().unwrap().host = "outlook.office365.com".into();
        account.authentication.kind = AuthenticationKind::OAuth2;
        account.authentication.oauth = Some(OAuthAccountSettings {
            registration_id: "CUSTOM-1".into(),
            mode: Default::default(),
            provider_account_id: None,
        });
        fixture.add(account).await;
        fixture.answers.confirm.set(false);
        run(&model, RegistrationCommand::Remove, |_| (), "").await;
        assert_eq!(fixture.answers.asked.borrow()[0].1, trf("OAuthSettings_Remove_InUse", &["Mine", "1"]));
        assert_eq!(fixture.configuration().await.custom_oauth_registrations.len(), 1);
        fixture.answers.confirm.set(true);
        run(&model, RegistrationCommand::Remove, |_| (), "").await;
        assert!(fixture.configuration().await.custom_oauth_registrations.is_empty());
        assert!(fixture.infrastructure.oauth.snapshot().find("custom-1").is_none());
        assert_eq!(model.state.borrow().selected, None);
    }

    #[test]
    fn every_reason_of_the_validator_has_a_text() {
        let _language = test_language(Language::English);
        assert_eq!(localize("the tenant contains unsupported characters"), tr("OAuthSettings_Validation_Tenant"));
        assert_eq!(localize("something new"), trf("OAuthSettings_Validation_Other", &["something new"]));
        assert_eq!(client_id_text(Some("short")), trf("OAuthSettings_ClientId_Set", &["short"]));
        assert_eq!(client_id_text(Some(" ")), tr("OAuthSettings_ClientId_NotSet"));
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let fixture = Fixture::new();
            let model = model(&fixture);
            let (window, list) = create_window().unwrap();
            connect(&model, &window, list);
            model.reload().await;
            let take = |name: &str| crate::shots::take(&window, &format!("oauth-{name}-{suffix}"), 940, 660);
            take("prompt");
            model.select(0);
            take("details");
            run(&model, RegistrationCommand::Add, |_| (), "").await;
            take("microsoft");
            for (name, change) in [("google", google as fn(&mut RegistrationFields)), ("generic", generic)] {
                let mut fields = window.get_fields();
                change(&mut fields);
                fields.scopes = "".into();
                window.set_fields(fields.clone());
                model
                    .clone()
                    .run(RegistrationCommand::Save, RegistrationFields { name: "".into(), ..fields }, Default::default())
                    .await;
                take(name);
            }
            crate::shots::take(&window, &format!("oauth-small-{suffix}"), 760, 500);
            window.hide().unwrap();
        }
    }
}
