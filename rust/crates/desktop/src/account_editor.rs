//! The unsaved copy of one account in the accounts window: its fields, the typed password, folder choices and the last
//! connection test. Free of windows and services.

use crate::{
    account_form::{self as form, FolderChoice},
    connection_tester::{TestOutcome, TypedPassword},
    display,
    sign_in::OAuthChoice,
    strings::{tr, trf},
    ui::{self, AccountDetail, AccountFields, AccountItem, IconKey, TestResult},
};
use mailmonitor_application::{
    accounts::{AccountValidationError, connection_policy as policy},
    sync::monitored_folder_selection::effective_role,
};
use mailmonitor_core::{
    account_setup::{ProviderPresetCatalog, email},
    accounts::{
        AccessMode, AccountId, AccountSettings, AllFoldersMonitoringOptions, AuthenticationKind, FolderDisplayMode, MailProtocol,
        ReadStateFilter, ServerEndpoint, TransportSecurity, palette,
    },
    configuration::sounds,
    messages::{FolderRole, MailFolder},
    providers::ProviderCapabilities,
};
use mailmonitor_security::text::clean_single_line;
use std::{
    collections::HashSet,
    sync::atomic::{AtomicU64, Ordering},
    time::Duration,
};
use zeroize::Zeroizing;

pub const FOLDER_DISPLAYS: [FolderDisplayMode; 2] = [FolderDisplayMode::FolderTree, FolderDisplayMode::Flat];
pub const READ_FILTERS: [ReadStateFilter; 3] = [ReadStateFilter::All, ReadStateFilter::UnreadOnly, ReadStateFilter::ReadOnly];

#[derive(Default)]
enum Test {
    #[default]
    None,
    /// With the state of the connection that is being tested.
    Running(u64),
    Done(Box<(AccountSettings, TestOutcome)>),
}

pub struct Editor {
    pub stored: AccountSettings,
    /// Sign-in registration of an OAuth account.
    pub choice: Option<OAuthChoice>,
    pub signing_in: bool,
    /// Shown for an account without a colour; never saved.
    fallback_color: String,
    initial: AccountFields,
    fields: AccountFields,
    password: Zeroizing<String>,
    changing_password: bool,
    folders: Vec<FolderChoice>,
    /// The connection the folder list was loaded from.
    folders_source: Option<AccountSettings>,
    exclusions: Vec<FolderChoice>,
    test: Test,
    /// Changes with every edit of the connection; unique among all editors.
    revision: u64,
}

fn next_revision() -> u64 {
    static LAST: AtomicU64 = AtomicU64::new(0);
    LAST.fetch_add(1, Ordering::Relaxed) + 1
}

fn at<T: Copy>(options: &[T], index: i32, default: T) -> T {
    usize::try_from(index).ok().and_then(|i| options.get(i).copied()).unwrap_or(default)
}

fn initial_fields(account: &AccountSettings) -> AccountFields {
    let security = account.server.as_ref().map_or(TransportSecurity::ImplicitTls, |s| s.security);
    let sound = account.notifications.sound_name.as_deref().map(|s| sounds::resolve(Some(s)));
    let sounds: Vec<_> = form::sound_options().into_iter().map(|o| o.0).collect();
    AccountFields {
        name: account.display_name.as_str().into(),
        color: palette::normalize(account.color.as_deref()).unwrap_or_default().into(),
        sound: form::index_of(&sounds, &sound),
        poll: ((account.poll_interval.as_secs() + 30) / 60).try_into().unwrap_or(i32::MAX),
        access: form::index_of(&form::ACCESS, &account.access_mode),
        folder_display: form::index_of(&FOLDER_DISPLAYS, &account.view.folder_display),
        read_filter: form::index_of(&READ_FILTERS, &account.view.read_filter),
        flagged_only: account.view.flagged_only,
        group_by_folder: account.view.group_by_folder,
        host: account.server.as_ref().map(|s| s.host.as_str()).unwrap_or_default().into(),
        port: account.server.as_ref().map_or(form::port_for(account.protocol, security), |s| s.port),
        security: form::index_of(&form::SECURITY, &security),
        user: account.login_name().into(),
        email: account.email_address.as_deref().unwrap_or_default().into(),
        monitor_all: account.monitor_all_folders,
        trash: account.all_folders.include_trash,
        junk: account.all_folders.include_junk,
        drafts: account.all_folders.include_drafts,
        sent: account.all_folders.include_sent,
    }
}

impl Editor {
    pub fn new(stored: AccountSettings, choice: Option<OAuthChoice>, fallback_color: String) -> Self {
        let initial = initial_fields(&stored);
        let mut editor = Self {
            fields: initial.clone(),
            initial,
            choice,
            signing_in: false,
            fallback_color,
            password: Zeroizing::default(),
            changing_password: false,
            folders: vec![],
            folders_source: None,
            exclusions: vec![],
            test: Test::None,
            revision: next_revision(),
            stored,
        };
        editor.rebuild_exclusions(&editor.stored.excluded_folders.clone());
        editor
    }

    pub fn id(&self) -> AccountId {
        self.stored.id
    }
    pub fn name(&self) -> String {
        clean_single_line(&self.stored.display_name, 100)
    }
    pub fn fields(&self) -> &AccountFields {
        &self.fields
    }
    pub fn is_imap(&self) -> bool {
        self.stored.protocol == MailProtocol::Imap
    }
    pub fn is_pop3(&self) -> bool {
        self.stored.protocol == MailProtocol::Pop3
    }
    pub fn is_password_account(&self) -> bool {
        policy::uses_password(&self.stored)
    }
    fn is_oauth(&self) -> bool {
        self.stored.authentication.kind == AuthenticationKind::OAuth2
    }
    pub fn identity(&self) -> Option<&str> {
        let oauth = self.stored.authentication.oauth.as_ref().filter(|_| self.is_oauth())?;
        oauth.provider_account_id.as_deref().filter(|id| !id.is_empty())
    }
    pub fn can_sign_in(&self) -> bool {
        self.is_oauth() && self.choice.as_ref().is_some_and(|c| c.can_sign_in)
    }
    pub fn can_test(&self) -> bool {
        matches!(self.stored.protocol, MailProtocol::Imap | MailProtocol::Pop3 | MailProtocol::Mock)
    }
    fn can_edit_sign_in(&self) -> bool {
        self.is_imap() || self.is_pop3()
    }
    /// The server of an OAuth account is bound to the provider that issues its tokens.
    fn can_edit_server(&self) -> bool {
        self.can_edit_sign_in() && !self.is_oauth()
    }

    // Edits

    /// Takes over the fields as edited; one edit may adjust another field.
    pub fn edit(&mut self, mut new: AccountFields) {
        let port_of =
            |security| form::port_for(self.stored.protocol, at(&form::SECURITY, security, TransportSecurity::ImplicitTls));
        if new.security != self.fields.security && new.port == port_of(self.fields.security) {
            new.port = port_of(new.security);
        }
        let connection = |f: &AccountFields| (f.host.clone(), f.port, f.security, f.user.clone(), f.email.clone());
        let connection_changed = connection(&new) != connection(&self.fields);
        self.fields = new;
        if connection_changed {
            self.connection_edited();
        }
    }

    pub fn set_password(&mut self, password: Zeroizing<String>) {
        if *self.password != *password {
            self.password = password;
            self.connection_edited();
        }
    }
    pub fn begin_password_change(&mut self) {
        self.password = Zeroizing::default();
        self.changing_password = true;
        self.connection_edited();
    }
    pub fn end_password_change(&mut self) {
        self.password = Zeroizing::default();
        self.changing_password = false;
        self.connection_edited();
    }
    /// The password was stored together with the settings.
    pub fn password_stored(&mut self) {
        self.password = Zeroizing::default();
    }
    pub fn password(&self) -> &str {
        &self.password
    }
    pub fn password_bytes(&self) -> TypedPassword {
        Zeroizing::new(self.password.as_bytes().to_vec())
    }

    fn connection_edited(&mut self) {
        if !self.password.is_empty() && !self.shows_password_editor() {
            // Typed for another host that was changed back: it is not a password change of the stored account.
            self.password = Zeroizing::default();
        }
        self.revision = next_revision();
        if matches!(self.test, Test::Done(_)) {
            self.test = Test::None;
        }
        if self.folders_source.as_ref().is_some_and(|source| policy::is_different_mailbox(source, &self.connection())) {
            // The list belongs to another mailbox: saving it would replace the monitored folders of this one.
            self.replace_folders(vec![], None);
        }
    }

    pub fn toggle_folder(&mut self, index: usize, selected: bool) {
        if let Some(folder) = self.folders.get_mut(index) {
            folder.selected = selected;
        }
    }
    pub fn toggle_exclusion(&mut self, index: usize, selected: bool) {
        if let Some(folder) = self.exclusions.get_mut(index) {
            folder.selected = selected;
        }
    }
    pub fn keep_read_only(&mut self) {
        self.fields.access = form::index_of(&form::ACCESS, &AccessMode::ReadOnly);
    }

    /// "Don't save".
    pub fn revert(&mut self) {
        self.fields = self.initial.clone();
        self.password = Zeroizing::default();
        self.changing_password = false;
        let stored = &self.stored;
        self.folders.iter_mut().for_each(|f| f.selected = stored_selection(stored, &f.folder));
        self.rebuild_exclusions(&self.stored.excluded_folders.clone());
        self.connection_edited();
    }

    /// Takes over the edits of the editor that this one replaces after its account was changed.
    pub fn copy_edits_from(&mut self, previous: &mut Editor) {
        let (before, edited) = (&previous.initial, &previous.fields);
        macro_rules! copy { ($($field:ident),*) => { $(if edited.$field != before.$field { self.fields.$field = edited.$field.clone(); })* } }
        copy!(name, color, sound, poll, access, folder_display, read_filter, flagged_only, group_by_folder);
        copy!(host, port, security, user, email, monitor_all, trash, junk, drafts, sent);
        if let Some(source) = previous.folders_source.take().filter(|s| !policy::is_different_mailbox(s, &self.connection())) {
            self.replace_folders(std::mem::take(&mut previous.folders), Some(source));
        }
        self.rebuild_exclusions(&form::selected_ids(&previous.exclusions));
        self.changing_password = previous.changing_password;
        self.password = std::mem::take(&mut previous.password);
    }

    // State

    fn has_server_edits(&self) -> bool {
        let key = |f: &AccountFields| (f.host.clone(), f.port, f.security);
        self.can_edit_server() && key(&self.fields) != key(&self.initial)
    }
    fn has_sign_in_edits(&self) -> bool {
        self.can_edit_sign_in() && (self.fields.user != self.initial.user || self.fields.email != self.initial.email)
    }
    fn has_connection_edits(&self) -> bool {
        self.has_server_edits() || self.has_sign_in_edits()
    }
    /// Another connection, not only another spelling of it.
    pub fn has_connection_changes(&self) -> bool {
        self.has_connection_edits() && policy::is_different_connection(&self.stored, &self.connection())
    }
    /// The stored password would be sent to another host.
    pub fn requires_password(&self) -> bool {
        self.has_server_edits() && policy::requires_new_password(&self.stored, &self.connection())
    }
    /// Saving forgets the local state of the messages.
    pub fn resets_mailbox(&self) -> bool {
        self.has_connection_edits() && policy::is_different_mailbox(&self.stored, &self.connection())
    }
    fn shows_password_editor(&self) -> bool {
        self.is_password_account() && (self.changing_password || self.requires_password())
    }
    pub fn has_password(&self) -> bool {
        self.shows_password_editor() && !self.password.is_empty()
    }
    /// A setting other than the password differs.
    pub fn has_settings_changes(&self) -> bool {
        let ids = |ids: Vec<String>| ids.into_iter().collect::<HashSet<_>>();
        self.fields != self.initial
            || ids(form::selected_ids(&self.exclusions)) != ids(self.stored.excluded_folders.clone())
            || self.folders.iter().any(|f| f.selected != stored_selection(&self.stored, &f.folder))
    }
    pub fn is_dirty(&self) -> bool {
        self.has_settings_changes() || self.has_password()
    }
    pub fn access(&self) -> AccessMode {
        at(&form::ACCESS, self.fields.access, self.stored.access_mode)
    }

    pub fn validate(&self, presets: &dyn ProviderPresetCatalog) -> Option<String> {
        let fields = &self.fields;
        if let Some(error) = form::check_name(&fields.name) {
            return Some(error.into());
        }
        form::check_poll_interval(fields.poll).or_else(|| self.validate_connection(presets).map(str::to_owned))
    }

    pub fn validate_connection(&self, presets: &dyn ProviderPresetCatalog) -> Option<&'static str> {
        let fields = &self.fields;
        let email = fields.email.trim();
        let server = || form::check_server(&fields.host, fields.port, self.requires_password(), presets);
        self.has_server_edits()
            .then(server)
            .flatten()
            .or_else(|| self.has_connection_edits().then(|| form::check_user_name(&fields.user)).flatten())
            .or_else(|| {
                let invalid = self.has_sign_in_edits() && !email.is_empty() && email::normalize(email).is_none();
                invalid.then(|| tr("Wizard_Error_InvalidAddress"))
            })
    }

    /// The problem of the password that a test or saving the connection needs.
    pub fn password_problem(&self) -> Option<&'static str> {
        if self.has_password() {
            form::check_password(&self.password)
        } else {
            self.requires_password().then(|| form::validation_error(AccountValidationError::PasswordRequiredForHostChange))
        }
    }

    /// The stored account with the connection details as edited.
    pub fn connection(&self) -> AccountSettings {
        let fields = &self.fields;
        let mut result = self.stored.clone();
        if self.has_server_edits() {
            result.server = Some(ServerEndpoint {
                host: form::normalize_host(&fields.host).unwrap_or_else(|| fields.host.trim().into()),
                port: fields.port,
                security: at(&form::SECURITY, fields.security, TransportSecurity::ImplicitTls),
            });
        }
        if self.has_sign_in_edits() {
            // An account without a user name signs in with its address: once edited, the shown name is stored.
            result.user_name = Some(fields.user.trim().into());
            let email = fields.email.trim();
            result.email_address =
                email::normalize(email).map(|a| a.address()).or_else(|| (!email.is_empty()).then(|| email.into()));
        }
        result
    }

    pub fn settings(&self) -> AccountSettings {
        let fields = &self.fields;
        let mut result = self.connection();
        result.display_name = fields.name.trim().into();
        result.access_mode = self.access();
        if fields.poll != self.initial.poll {
            result.poll_interval = Duration::from_secs(fields.poll.max(0) as u64 * 60);
        }
        result.color = Some(fields.color.to_string()).filter(|c| !c.is_empty());
        if fields.sound != self.initial.sound {
            let sounds: Vec<_> = form::sound_options().into_iter().map(|o| o.0).collect();
            result.notifications.sound_name = at(&sounds, fields.sound, None).map(str::to_owned);
        }
        if !self.folders.is_empty() {
            // Otherwise they were not loaded, and the stored selection stays.
            result.monitored_folders = form::selected_ids(&self.folders);
        }
        result.monitor_all_folders = self.is_imap() && fields.monitor_all;
        result.all_folders = AllFoldersMonitoringOptions {
            include_trash: fields.trash,
            include_junk: fields.junk,
            include_drafts: fields.drafts,
            include_sent: fields.sent,
        };
        result.excluded_folders = form::selected_ids(&self.exclusions);
        result.view.folder_display = at(&FOLDER_DISPLAYS, fields.folder_display, FolderDisplayMode::FolderTree);
        result.view.read_filter = at(&READ_FILTERS, fields.read_filter, ReadStateFilter::All);
        result.view.flagged_only = fields.flagged_only;
        result.view.group_by_folder = fields.group_by_folder;
        result
    }

    /// The message after saving: says whether an edited connection was tested.
    pub fn saved_text(&self) -> &'static str {
        tr(match &self.test {
            _ if !self.has_connection_changes() => "Accounts_Saved",
            Test::Done(test) if test.1.success() => "Accounts_Saved",
            Test::Done(_) => "Accounts_SavedTestFailed",
            _ => "Accounts_SavedNotTested",
        })
    }

    // Connection test

    /// Starts a test and returns its ticket.
    pub fn begin_test(&mut self) -> u64 {
        self.test = Test::Running(self.revision);
        self.revision
    }

    /// False when the connection was edited (or tested again) meanwhile: the result is not about what is shown now.
    pub fn apply_test(&mut self, ticket: u64, tested: AccountSettings, outcome: TestOutcome) -> bool {
        if !matches!(self.test, Test::Running(running) if running == ticket) {
            return false;
        }
        self.test = Test::None;
        if ticket != self.revision {
            return false;
        }
        if outcome.success() && self.is_imap() && outcome.capabilities.has(ProviderCapabilities::FOLDERS) {
            let mut folders = if outcome.folder_list_failed { vec![] } else { outcome.folders.clone() };
            form::sort_folders(&mut folders);
            // Folders checked before this test stay checked.
            let choices = folders.into_iter().map(|folder| {
                let chosen = self.folders.iter().find(|f| f.folder.id == folder.id).map(|f| f.selected);
                FolderChoice { selected: chosen.unwrap_or_else(|| stored_selection(&self.stored, &folder)), folder }
            });
            let choices = choices.collect();
            self.replace_folders(choices, Some(tested.clone()));
        }
        self.test = Test::Done(Box::new((tested, outcome)));
        true
    }

    fn replace_folders(&mut self, folders: Vec<FolderChoice>, source: Option<AccountSettings>) {
        self.folders_source = source.filter(|_| !folders.is_empty());
        self.folders = folders;
        self.rebuild_exclusions(&form::selected_ids(&self.exclusions));
    }

    /// Every folder that "all folders" would include and, so that no exclusion gets lost, every excluded one.
    fn rebuild_exclusions(&mut self, excluded: &[String]) {
        let is_excluded = |folder: &MailFolder| excluded.contains(&folder.id);
        let listed = self.folders.iter().map(|f| f.folder.clone()).filter(|f| {
            !matches!(f.role, FolderRole::Inbox | FolderRole::All)
                && (matches!(effective_role(f), FolderRole::None | FolderRole::Archive) || is_excluded(f))
        });
        let mut folders: Vec<_> = listed.map(|folder| FolderChoice { selected: is_excluded(&folder), folder }).collect();
        for id in excluded {
            if !folders.iter().any(|f| f.folder.id == *id) {
                let folder = MailFolder { id: id.clone(), display_name: id.clone(), ..Default::default() };
                folders.push(FolderChoice { folder, selected: true });
            }
        }
        self.exclusions = folders;
    }

    // Presentation

    pub fn folder_checks(&self) -> (Vec<ui::FolderCheck>, Vec<ui::FolderCheck>) {
        (form::folder_checks(&self.folders), form::folder_checks(&self.exclusions))
    }

    pub fn test_result(&self) -> TestResult {
        match &self.test {
            Test::Done(test) => form::test_result(&test.0, &test.1, &self.name(), None),
            _ => TestResult::default(),
        }
    }

    fn marker(&self) -> slint::Color {
        ui::color(&self.fields.color)
            .or_else(|| ui::color(&self.fallback_color))
            .unwrap_or(slint::Color::from_rgb_u8(128, 128, 128))
    }

    fn is_password_missing(&self) -> bool {
        self.is_password_account() && self.stored.authentication.password_reference.is_none()
    }

    fn caption(&self) -> String {
        let access =
            if self.stored.access_mode == AccessMode::ReadOnly { "AccessMode_ReadOnly" } else { "Accounts_AccessManageShort" };
        format!("{} · {}", display::protocol(self.stored.protocol), tr(access))
    }

    pub fn item(&self) -> AccountItem {
        let account = &self.stored;
        let (protocol, disabled) = (display::protocol(account.protocol), tr("Accounts_StateDisabled"));
        let state = if account.is_enabled { tr("Accounts_StateEnabled") } else { disabled };
        let read_only = account.access_mode == AccessMode::ReadOnly;
        let (icon, tip) = match (account.is_enabled, read_only) {
            (false, _) => (IconKey::Pause, "Accounts_StateDisabledLong"),
            (true, true) => (IconKey::Lock, "AccessMode_ReadOnly"),
            (true, false) => (IconKey::None, "Accounts_StateEnabledLong"),
        };
        let attention = if self.is_oauth() && self.identity().is_none() {
            Some(("Accounts_Badge_SignIn", "Accounts_Badge_SignInTip"))
        } else {
            self.is_password_missing().then_some(("Accounts_Badge_Password", "Accounts_Badge_PasswordTip"))
        };
        let mut accessible = format!("{}, {}, {state}", self.name(), self.caption());
        if let Some((badge, _)) = attention {
            accessible = format!("{accessible}, {}", tr(badge));
        }
        if self.is_dirty() {
            accessible = format!("{accessible}, {}", tr("Accounts_UnsavedChanges"));
        }
        AccountItem {
            name: self.name().into(),
            caption: if account.is_enabled { protocol.into() } else { format!("{protocol} · {disabled}").into() },
            marker: self.marker(),
            icon,
            tip: attention.map_or_else(|| tr(tip).to_owned(), |(_, badge)| format!("{} – {}", tr(tip), tr(badge))).into(),
            attention: attention.map(|(badge, _)| tr(badge)).unwrap_or_default().into(),
            dirty: self.is_dirty(),
            accessible_name: accessible.into(),
        }
    }

    pub fn detail(&self) -> AccountDetail {
        let account = &self.stored;
        let (signed_in, not_applicable) = (self.identity().is_some(), tr("Accounts_NotApplicable"));
        let registration =
            account.authentication.oauth.as_ref().map(|o| clean_single_line(&o.registration_id, 64)).unwrap_or_default();
        let monitored = if account.monitored_folders.is_empty() {
            tr("Wizard_Summary_Inbox").to_owned()
        } else {
            account.monitored_folders.iter().map(|f| clean_single_line(f, 100)).collect::<Vec<_>>().join(", ")
        };
        let user = clean_single_line(account.user_name.as_deref().or(account.email_address.as_deref()).unwrap_or_default(), 320);
        let sign_in_state = match (&self.choice, signed_in) {
            _ if !self.is_oauth() => String::new(),
            (_, true) => tr("Accounts_SignedIn").into(),
            (None, _) => trf("Accounts_RegistrationMissing", &[&registration]),
            (Some(choice), _) => {
                tr(if choice.can_sign_in { "Accounts_NotSignedIn" } else { "Accounts_SignInUnavailable" }).into()
            }
        };
        let (tested, failed) = match &self.test {
            Test::Done(test) => (true, !test.1.success()),
            Test::Running(_) => (true, false),
            Test::None => (false, false),
        };
        let (changes, required) = (self.has_connection_changes(), self.requires_password());
        AccountDetail {
            name: self.name().into(),
            caption: self.caption().into(),
            marker: self.marker(),
            protocol: display::protocol(account.protocol).into(),
            imap: self.is_imap(),
            pop3: self.is_pop3(),
            enabled: account.is_enabled,
            can_test: self.can_test(),
            edit_sign_in: self.can_edit_sign_in(),
            edit_server: self.can_edit_server(),
            server: account
                .server
                .as_ref()
                .map_or_else(|| not_applicable.into(), |s| format!("{}:{}", clean_single_line(&s.host, 255), s.port))
                .into(),
            security: account.server.as_ref().map_or(not_applicable, |s| display::transport_security(s.security)).into(),
            user: if user.is_empty() { tr("Accounts_NotSet").into() } else { user.into() },
            authentication: display::authentication_kind(account.authentication.kind).into(),
            password_account: self.is_password_account(),
            password_state: tr(if self.is_password_missing() { "Accounts_PasswordMissing" } else { "Accounts_PasswordStored" })
                .into(),
            password_missing: self.is_password_missing(),
            password_required: required,
            password_editor: self.shows_password_editor(),
            save_password: self.changing_password && !changes,
            cancel_password: self.changing_password && !required,
            oauth: self.is_oauth(),
            signed_in,
            can_sign_in: self.can_sign_in(),
            sign_in_state: sign_in_state.into(),
            registration: self.choice.as_ref().map_or(registration, |c| c.label()).into(),
            sign_in_host: self
                .choice
                .as_ref()
                .and_then(|c| c.authorization_host.clone())
                .unwrap_or_else(|| not_applicable.into())
                .into(),
            signing_in: self.signing_in,
            resets_mailbox: self.resets_mailbox(),
            not_tested: changes && !tested && (!required || !self.password.is_empty()),
            test_failed: changes && failed,
            testing: matches!(self.test, Test::Running(_)),
            folders_loaded: !self.folders.is_empty(),
            monitored: trf("Accounts_FoldersCurrent", &[&monitored]).into(),
            dirty: self.is_dirty(),
        }
    }
}

/// Without a stored selection only the inbox is monitored.
fn stored_selection(account: &AccountSettings, folder: &MailFolder) -> bool {
    if account.monitored_folders.is_empty() {
        folder.role == FolderRole::Inbox
    } else {
        account.monitored_folders.contains(&folder.id)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::account_form::testing::{folder, imap_account, success, tls_detail};
    use mailmonitor_core::{accounts::OAuthAccountSettings, providers::ProviderErrorCategory, secrets::SecretReference};
    use mailmonitor_setup::discovery::EmbeddedPresetCatalog;

    fn stored() -> AccountSettings {
        let mut account = imap_account();
        account.id = AccountId::new_random();
        account.authentication.password_reference = Some(SecretReference::new_random());
        account
    }
    fn editor(account: AccountSettings) -> Editor {
        Editor::new(account, None, palette::COLORS[1].into())
    }
    fn change(editor: &mut Editor, edit: impl FnOnce(&mut AccountFields)) {
        let mut fields = editor.fields().clone();
        edit(&mut fields);
        editor.edit(fields);
    }
    fn password(text: &str) -> Zeroizing<String> {
        Zeroizing::new(text.into())
    }
    fn tested(editor: &mut Editor, outcome: TestOutcome) {
        let (connection, ticket) = (editor.connection(), editor.begin_test());
        assert!(editor.apply_test(ticket, connection, outcome));
    }
    fn folders() -> TestOutcome {
        success(
            ProviderCapabilities::FOLDERS,
            vec![folder("Work", FolderRole::None), folder("Trash", FolderRole::Trash), folder("INBOX", FolderRole::Inbox)],
        )
    }

    #[test]
    fn every_field_is_an_unsaved_change_that_can_be_reverted() {
        let account = stored();
        let edits: [fn(&mut AccountFields); 18] = [
            |f| f.name = "Other".into(),
            |f| f.color = palette::COLORS[3].into(),
            |f| f.sound = 2,
            |f| f.poll = 7,
            |f| f.access = 1,
            |f| f.folder_display = 1,
            |f| f.read_filter = 1,
            |f| f.flagged_only = true,
            |f| f.group_by_folder = true,
            |f| f.host = "mail.example.org".into(),
            |f| f.port = 1993,
            |f| f.security = 1,
            |f| f.user = "other".into(),
            |f| f.email = "other@example.com".into(),
            |f| f.monitor_all = true,
            |f| f.trash = true,
            |f| f.junk = true,
            |f| f.sent = true,
        ];
        for (index, edit) in edits.into_iter().enumerate() {
            let mut editor = editor(account.clone());
            assert!(!editor.is_dirty());
            assert_eq!(editor.settings(), account);
            change(&mut editor, edit);
            assert!(editor.is_dirty(), "edit {index}");
            assert_ne!(editor.settings(), account, "edit {index}");
            editor.revert();
            assert!(!editor.is_dirty(), "edit {index}");
            assert_eq!(editor.settings(), account, "edit {index}");
        }
    }

    #[test]
    fn a_security_change_adjusts_only_a_default_port() {
        for (protocol, port, expected) in [
            (MailProtocol::Imap, 993, 143),
            (MailProtocol::Pop3, 995, 110),
            (MailProtocol::Imap, 1993, 1993),
            (MailProtocol::Pop3, 993, 993),
        ] {
            let mut account = stored();
            account.protocol = protocol;
            account.server.as_mut().unwrap().port = port;
            let mut editor = editor(account);
            change(&mut editor, |f| f.security = 1);
            assert_eq!(editor.fields().port, expected);
        }
    }

    #[test]
    fn another_host_needs_a_password_and_another_user_only_resets_the_mailbox() {
        let mut editor = editor(stored());
        change(&mut editor, |f| f.host = "IMAP.example.com ".into());
        assert!(!editor.has_connection_changes() && !editor.requires_password(), "only another spelling");
        change(&mut editor, |f| f.host = "mail.example.org".into());
        assert!(editor.requires_password() && editor.resets_mailbox());
        assert!(editor.password_problem().is_some() && editor.detail().password_editor);
        editor.set_password(password("typed"));
        assert_eq!(editor.password_problem(), None);
        change(&mut editor, |f| {
            f.host = "imap.example.com".into();
            f.user = "other".into();
        });
        assert_eq!(editor.password(), "", "typed for the other host");
        assert!(!editor.requires_password() && editor.resets_mailbox());
        change(&mut editor, |f| {
            f.user = "user".into();
            f.port = 1993;
        });
        assert!(editor.has_connection_changes() && !editor.resets_mailbox());
    }

    #[test]
    fn an_edit_voids_a_test_result_even_while_the_test_runs() {
        let mut editor = editor(stored());
        tested(&mut editor, folders());
        assert!(editor.test_result().shown);
        change(&mut editor, |f| f.port = 1993);
        assert!(!editor.test_result().shown && editor.detail().not_tested);
        let (connection, ticket) = (editor.connection(), editor.begin_test());
        change(&mut editor, |f| f.port = 2993);
        assert!(!editor.apply_test(ticket, connection, folders()));
        assert!(!editor.detail().testing && !editor.test_result().shown);
    }

    #[test]
    fn the_saved_text_tells_whether_the_connection_was_tested() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        let mut editor = editor(stored());
        assert_eq!(editor.saved_text(), tr("Accounts_Saved"));
        change(&mut editor, |f| f.port = 1993);
        assert_eq!(editor.saved_text(), tr("Accounts_SavedNotTested"));
        tested(&mut editor, TestOutcome::failed(ProviderErrorCategory::TlsFailure, Some(tls_detail())));
        assert_eq!(editor.saved_text(), tr("Accounts_SavedTestFailed"));
        let shown = editor.test_result();
        assert!(!shown.success && shown.has_certificate && shown.detail.is_empty());
        assert!(editor.detail().test_failed);
        tested(&mut editor, folders());
        assert_eq!(editor.saved_text(), tr("Accounts_Saved"));
    }

    #[test]
    fn folders_belong_to_the_mailbox_they_were_loaded_from() {
        let mut account = stored();
        account.monitored_folders = vec!["Kept".into()];
        let mut editor = editor(account.clone());
        assert_eq!(editor.settings().monitored_folders, ["Kept"], "not loaded");
        change(&mut editor, |f| f.host = "mail.example.org".into());
        editor.set_password(password("typed"));
        tested(&mut editor, folders());
        let ids: Vec<_> = editor.folders.iter().map(|f| f.folder.id.as_str()).collect();
        assert_eq!(ids, ["INBOX", "Trash", "Work"]);
        editor.toggle_folder(2, true);
        assert_eq!(editor.settings().monitored_folders, ["Work"]);
        change(&mut editor, |f| f.port = 1993);
        assert!(editor.detail().folders_loaded, "another port is the same mailbox");
        change(&mut editor, |f| f.host = "third.example.org".into());
        assert!(!editor.detail().folders_loaded);
        assert_eq!(editor.settings().monitored_folders, ["Kept"]);
    }

    #[test]
    fn excluded_folders_are_offered_kept_and_reverted() {
        let mut account = stored();
        account.excluded_folders = vec!["Gone".into()];
        let mut editor = editor(account);
        assert_eq!(editor.exclusions.len(), 1);
        tested(&mut editor, folders());
        // The trash has its own option, the inbox is always monitored.
        let ids: Vec<_> = editor.exclusions.iter().map(|f| f.folder.id.as_str()).collect();
        assert_eq!(ids, ["Work", "Gone"]);
        editor.toggle_exclusion(0, true);
        assert!(editor.is_dirty());
        assert_eq!(editor.settings().excluded_folders, ["Work", "Gone"]);
        editor.revert();
        assert!(!editor.is_dirty());
    }

    #[test]
    fn edits_survive_a_reload() {
        let account = stored();
        let mut previous = editor(account.clone());
        change(&mut previous, |f| {
            f.name = "Renamed".into();
            f.host = "mail.example.org".into();
        });
        previous.set_password(password("typed"));
        tested(&mut previous, folders());
        previous.toggle_folder(2, true);
        let mut reloaded = editor(AccountSettings { is_enabled: false, ..account });
        reloaded.copy_edits_from(&mut previous);
        let settings = reloaded.settings();
        assert!(!settings.is_enabled);
        assert_eq!((settings.display_name.as_str(), reloaded.password()), ("Renamed", "typed"));
        assert_eq!(settings.server.unwrap().host, "mail.example.org");
        assert_eq!(settings.monitored_folders, ["INBOX", "Work"]);
    }

    #[test]
    fn invalid_details_are_refused() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        let presets = EmbeddedPresetCatalog::new().unwrap();
        type Case = (fn(&mut AccountFields), &'static str);
        let cases: [Case; 9] = [
            (|f| f.name = "  ".into(), tr("Accounts_Error_NameRequired")),
            (|f| f.name = "x".repeat(101).into(), tr("Accounts_Error_NameTooLong")),
            (|f| f.host = " ".into(), tr("AccountValidation_HostRequired")),
            (|f| f.host = "imaps://mail.example.org".into(), tr("Wizard_Error_InvalidHost")),
            (|f| f.host = "outlook.office365.com".into(), tr("Wizard_Error_OAuthOnlyHost")),
            (|f| f.port = 0, tr("AccountValidation_PortOutOfRange")),
            (|f| f.port = 65536, tr("AccountValidation_PortOutOfRange")),
            (|f| f.user = " ".into(), tr("Wizard_Error_UserNameRequired")),
            (|f| f.email = "not an address".into(), tr("Wizard_Error_InvalidAddress")),
        ];
        for (edit, expected) in cases {
            let mut editor = editor(stored());
            change(&mut editor, edit);
            assert_eq!(editor.validate(&presets).as_deref(), Some(expected));
        }
        let mut editor = editor(stored());
        change(&mut editor, |f| f.poll = 0);
        assert!(editor.validate(&presets).is_some());
    }

    #[test]
    fn an_account_without_a_user_name_keeps_its_login_when_only_the_address_changes() {
        let mut account = stored();
        account.user_name = None;
        let mut editor = editor(account);
        assert_eq!(editor.fields().user, "user@example.com");
        change(&mut editor, |f| f.email = "alias@example.com".into());
        let settings = editor.settings();
        assert_eq!(
            (settings.user_name.as_deref(), settings.email_address.as_deref()),
            (Some("user@example.com"), Some("alias@example.com"))
        );
        assert!(!editor.resets_mailbox());
    }

    #[test]
    fn the_server_of_an_oauth_account_cannot_be_edited() {
        let mut account = stored();
        account.authentication.kind = AuthenticationKind::OAuth2;
        account.authentication.password_reference = None;
        account.authentication.oauth =
            Some(OAuthAccountSettings { registration_id: "missing".into(), mode: Default::default(), provider_account_id: None });
        let mut editor = editor(account.clone());
        let detail = editor.detail();
        assert!(!detail.edit_server && detail.edit_sign_in && detail.oauth && !detail.can_sign_in && !detail.password_editor);
        assert!(detail.sign_in_state.contains("missing"));
        assert!(!editor.item().attention.is_empty());
        change(&mut editor, |f| f.host = "evil.example.org".into());
        assert_eq!(editor.settings().server, account.server);
    }

    #[test]
    fn a_missing_colour_is_shown_but_not_stored() {
        let mut editor = editor(stored());
        assert_eq!(editor.item().marker, ui::color(palette::COLORS[1]).unwrap());
        assert_eq!(editor.settings().color, None);
        change(&mut editor, |f| f.color = palette::COLORS[2].into());
        assert_eq!(editor.settings().color.as_deref(), Some(palette::COLORS[2]));
    }
}
