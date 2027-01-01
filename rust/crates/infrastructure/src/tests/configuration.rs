use super::{Log, TestClock, files};
use crate::{
    configuration::{ConfigurationMigration, JsonConfigurationStore},
    settings_transfer,
};
use chrono::{DateTime, NaiveTime};
use mailmonitor_core::{
    accounts::*, agents::*, authentication::*, configuration::*, rules::*, secrets::SecretReference, serde_util::timespan,
};
use serde_json::{Map, Value, json};
use std::{
    fs,
    path::PathBuf,
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    },
    time::Duration,
};
use tempfile::TempDir;
use url::Url;
use uuid::Uuid;

/// The settings the .NET generator wrote to tests/fixtures/settings.json.
pub(super) fn dotnet_configuration() -> AppConfiguration {
    let a1 = AccountId::parse("3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b").unwrap();
    let a2 = AccountId::parse("9b8a7c6d5e4f40312a1b0c9d8e7f6a5b").unwrap();
    let rule = Uuid::parse_str("6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f").unwrap();
    let url = |text| Some(Url::parse(text).unwrap());
    let condition = |field, operator, value: &str| RuleCondition {
        field,
        operator,
        value: value.into(),
        header_name: None,
        case_sensitive: false,
        negate: false,
    };
    let spam = condition(RuleField::Header, RuleOperator::Contains, "yes");
    let large = condition(RuleField::SizeBytes, RuleOperator::GreaterThan, "1000000");
    let action = |kind, argument: Option<&str>| RuleAction { kind, argument: argument.map(str::to_owned) };
    AppConfiguration {
        general: GeneralSettings {
            language: Some("cs".into()),
            theme: ThemePreference::Dark,
            compact_mode: false,
            start_minimized: true,
            notification_popup: NotificationPopupMode::InWindow,
            default_sound_name: Some("chime".into()),
            do_not_disturb_from: NaiveTime::from_hms_opt(22, 30, 0),
            do_not_disturb_until: NaiveTime::from_hms_milli_opt(6, 15, 5, 250),
            max_concurrent_syncs: 2,
            delete_mode: DeleteMode::MarkForDeletion,
            navigation_layout: NavigationLayout::Tabs,
            tray_count_mode: TrayCountMode::NewAndUnread,
            ..Default::default()
        },
        ui: UiPreferences {
            window_width: Some(1024.5),
            window_height: Some(768.0),
            window_x: Some(-10.0),
            window_y: Some(0.1),
            columns: vec![
                ColumnLayout { id: "Subject".into(), display_index: 1, width: 300.0, is_visible: true },
                ColumnLayout { id: "Size".into(), display_index: 2, width: 80.25, is_visible: false },
            ],
            sort_column: Some("Received".into()),
            message_window: Some(WindowPlacement { x: Some(1.0), maximized: true, ..Default::default() }),
            selected_navigation: Some(NavigationSelection { account_id: Some(a1), folder_id: Some("INBOX".into()) }),
            ..Default::default()
        },
        updates: UpdateSettings {
            check_automatically: true,
            last_automatic_check_utc: Some("2026-12-09T10:00:00.120Z".parse().unwrap()),
            ..Default::default()
        },
        accounts: vec![
            AccountSettings {
                preset_id: Some("custom".into()),
                email_address: Some("user@example.org".into()),
                user_name: Some("user".into()),
                server: Some(ServerEndpoint {
                    host: "imap.example.org".into(),
                    port: 993,
                    security: TransportSecurity::ImplicitTls,
                }),
                authentication: AuthenticationSettings {
                    kind: AuthenticationKind::Password,
                    password_reference: SecretReference::parse("secret:0123456789abcdef0123456789abcdef"),
                    oauth: None,
                },
                access_mode: AccessMode::Manage,
                is_enabled: false,
                monitored_folders: vec!["INBOX".into(), "Lists\\Dev\t`".into()],
                excluded_folders: vec!["Lists/Old".into()],
                view: AccountViewSettings { group_by_folder: true, ..Default::default() },
                poll_interval: timespan::parse("1.02:03:04.5").unwrap(),
                notifications: AccountNotificationSettings { enabled: false, sound_name: Some(String::new()) },
                color: Some("#FF8800".into()),
                sort_order: 3,
                rule_ids: vec![rule],
                ..AccountSettings::new(a1, "Práce <IMAP> & \"více\" + 'x' 😀", MailProtocol::Imap)
            },
            AccountSettings {
                email_address: Some("someone@example.com".into()),
                authentication: AuthenticationSettings {
                    kind: AuthenticationKind::OAuth2,
                    password_reference: None,
                    oauth: Some(OAuthAccountSettings {
                        registration_id: "google".into(),
                        mode: OAuthConfigurationMode::Advanced,
                        provider_account_id: Some("1234567890".into()),
                    }),
                },
                ..AccountSettings::new(a2, "Gmail", MailProtocol::GmailApi)
            },
        ],
        rules: vec![MailRule {
            mode: RuleExecutionMode::Active,
            destructive_actions_authorized: true,
            order: 5,
            stop_processing: true,
            account_scope: vec![a1],
            conditions: RuleConditionGroup {
                mode: RuleGroupMode::Any,
                negate: true,
                conditions: vec![RuleCondition { header_name: Some("X-Spam".into()), negate: true, ..spam }],
                groups: vec![RuleConditionGroup { conditions: vec![large], ..Default::default() }],
            },
            actions: vec![action(RuleActionKind::Highlight, Some("#FF0000")), action(RuleActionKind::MoveToTrash, None)],
            ..MailRule::new(rule, "Spam filter")
        }],
        custom_oauth_registrations: vec![OAuthProviderRegistration {
            id: "my-idp".into(),
            display_name: "My IdP".into(),
            client_kind: OAuthClientKind::NativeAppPkce,
            client_id: Some("client-123".into()),
            client_secret: None,
            authority: None,
            tenant: None,
            account_types: OAuthAccountTypes::PERSONAL,
            authorization_endpoint: url("https://idp.example.org/authorize"),
            token_endpoint: url("https://idp.example.org/token"),
            revocation_endpoint: None,
            redirect_uris: vec![Url::parse("http://127.0.0.1/").unwrap()],
            resources: vec![OAuthResource {
                id: "imap".into(),
                protocols: vec![MailProtocol::Imap],
                allowed_hosts: vec!["imap.example.org".into()],
                scopes: OAuthScopeSets {
                    read_only: vec!["mail.read".into()],
                    manage: vec!["mail.read".into(), "mail.write".into()],
                },
                requires_broad_scope: true,
            }],
            email_domains: vec!["example.org".into()],
            is_built_in: false,
        }],
        ..Default::default()
    }
}

struct Setup {
    temp: TempDir,
    clock: Arc<TestClock>,
    log: Log,
}
impl Setup {
    fn new() -> Self {
        Self { temp: tempfile::tempdir().unwrap(), clock: TestClock::at("2026-12-09T10:00:00Z"), log: Log::start() }
    }
    fn file(&self) -> PathBuf {
        self.temp.path().join("config").join("settings.json")
    }
    fn store(&self) -> JsonConfigurationStore {
        JsonConfigurationStore::new(self.file(), self.clock.clone())
    }
    fn write(&self, content: impl AsRef<[u8]>) {
        fs::create_dir_all(self.file().parent().unwrap()).unwrap();
        fs::write(self.file(), content).unwrap();
    }
    fn read(&self) -> String {
        fs::read_to_string(self.file()).unwrap()
    }
    fn names(&self, prefix: &str) -> Vec<String> {
        files(self.file().parent().unwrap(), prefix)
    }
    async fn load(&self, content: impl AsRef<[u8]>) -> AppConfiguration {
        self.write(content);
        self.store().load().await.unwrap()
    }
    /// Loads the full configuration after `change` was applied to its file.
    async fn load_changed(&self, change: impl FnOnce(&mut Value)) -> AppConfiguration {
        self.store().save(&dotnet_configuration()).await.unwrap();
        let mut document: Value = serde_json::from_str(&self.read()).unwrap();
        change(&mut document);
        self.load(document.to_string()).await
    }
}

fn with_language(language: &str) -> AppConfiguration {
    AppConfiguration { general: GeneralSettings { language: Some(language.into()), ..Default::default() }, ..Default::default() }
}
fn remove(document: &mut Value, section: &str, names: &[&str]) {
    for name in names {
        assert!(document[section].as_object_mut().unwrap().remove(*name).is_some(), "{name}");
    }
}

#[tokio::test]
async fn load_without_file_returns_defaults_and_creates_nothing() {
    let s = Setup::new();
    assert_eq!(s.store().load().await.unwrap(), AppConfiguration::default());
    assert!(!s.file().parent().unwrap().exists());
}

#[tokio::test]
async fn full_configuration_round_trips() {
    let s = Setup::new();
    let original = dotnet_configuration();
    s.store().save(&original).await.unwrap();
    assert_eq!(s.store().load().await.unwrap(), original);
    let text = s.read();
    for expected in ["\"schemaVersion\": 1", "\"ImplicitTls\"", "\"Dark\"", &original.accounts[0].id.to_string()] {
        assert!(text.contains(expected), "{expected}");
    }
    assert!(!text.contains("isConfigured"));
}

#[tokio::test]
async fn save_keeps_previous_file_as_backup_and_leaves_no_temp_file() {
    let s = Setup::new();
    let store = s.store();
    store.save(&with_language("en")).await.unwrap();
    let first = s.read();
    assert!(!store.backup_file().exists());
    store.save(&with_language("cs")).await.unwrap();
    assert_eq!(fs::read_to_string(store.backup_file()).unwrap(), first);
    assert!(s.read().contains("\"language\": \"cs\""));
    assert_eq!(s.names(""), ["settings.json", "settings.json.bak"]);
}

#[tokio::test(flavor = "multi_thread")]
async fn concurrent_saves_are_serialized_and_leave_a_valid_file() {
    let s = Setup::new();
    let store = s.store();
    let mut saves = tokio::task::JoinSet::new();
    for i in 1..=20 {
        let store = store.clone();
        saves.spawn(async move {
            let general = GeneralSettings { max_concurrent_syncs: i, ..Default::default() };
            store.save(&AppConfiguration { general, ..Default::default() }).await.unwrap();
        });
    }
    saves.join_all().await;
    assert!((1..=20).contains(&store.load().await.unwrap().general.max_concurrent_syncs));
    assert_eq!(s.names(""), ["settings.json", "settings.json.bak"]);
}

#[tokio::test]
async fn newer_schema_is_refused_and_never_overwritten() {
    for (version, load_first) in [(99, true), (2, false)] {
        let s = Setup::new();
        let newer = format!(r#"{{ "schemaVersion": {version}, "futureSection": {{ "x": 1 }} }}"#);
        s.write(&newer);
        let store = s.store();
        let refused = |error| matches!(error, ConfigurationError::UnsupportedVersion { found, .. } if found == version);
        if load_first {
            assert!(refused(store.load().await.unwrap_err()));
        }
        assert!(refused(store.save(&AppConfiguration::default()).await.unwrap_err()));
        assert_eq!(s.read(), newer);
        assert_eq!(s.names(""), ["settings.json"]);
    }
}

#[tokio::test]
async fn file_without_schema_version_is_migrated_and_backed_up_on_save() {
    let s = Setup::new();
    let id = AccountId::new_random();
    let legacy = json!({
        "general": "not-an-object",
        "accounts": [{ "id": id, "displayName": "Legacy", "protocol": "Pop3",
            "server": { "host": "pop.example.org", "port": 995, "security": "ImplicitTls" } }],
    })
    .to_string();
    let loaded = s.load(&legacy).await;
    let store = s.store();
    store.save(&loaded).await.unwrap();
    assert_eq!((loaded.schema_version, loaded.accounts.len(), loaded.accounts[0].id), (1, 1, id));
    assert_eq!(loaded.general, GeneralSettings::default());
    assert_eq!(fs::read_to_string(store.backup_file()).unwrap(), legacy);
    assert_eq!(serde_json::from_str::<Value>(&s.read()).unwrap()["schemaVersion"], 1);
}

struct Recording(i32, Arc<AtomicUsize>);
impl ConfigurationMigration for Recording {
    fn source_version(&self) -> i32 {
        self.0
    }
    fn migrate(&self, document: Map<String, Value>) -> Map<String, Value> {
        self.1.fetch_add(1, Ordering::Relaxed);
        document
    }
}

#[tokio::test]
async fn own_migrations_run_and_gaps_are_rejected() {
    let s = Setup::new();
    s.write(r#"{ "schemaVersion": 0 }"#);
    let calls = Arc::new(AtomicUsize::new(0));
    let create = |versions: &[i32]| {
        let steps = versions.iter().map(|v| Box::new(Recording(*v, calls.clone())) as _).collect();
        JsonConfigurationStore::with_migrations(s.file(), s.clock.clone(), steps)
    };
    assert!(create(&[0, 2]).is_err());
    create(&[0]).unwrap().load().await.unwrap();
    assert_eq!(calls.load(Ordering::Relaxed), 1);
}

#[tokio::test]
async fn corrupt_file_is_quarantined_and_backup_is_used() {
    let s = Setup::new();
    s.store().save(&with_language("en")).await.unwrap();
    s.store().save(&with_language("cs")).await.unwrap();
    let loaded = s.load(r#"{ "general": { "language": "hunter2-secret" "#).await;
    assert_eq!(loaded.general.language.as_deref(), Some("en"));
    // The backup is reinstated as the configuration file.
    assert_eq!(s.names(""), ["settings.json", "settings.json.bak", "settings.json.corrupt-20261209T100000000Z"]);
    assert!(s.log.has_warning());
    assert!(!s.log.text().contains("hunter2"));
}

#[tokio::test]
async fn restored_backup_survives_later_loads_and_saves() {
    let s = Setup::new();
    let account = AccountSettings::new(AccountId::new_random(), "Kept", MailProtocol::Mock);
    let with_account = |c: AppConfiguration| AppConfiguration { accounts: vec![account.clone()], ..c };
    s.store().save(&with_account(Default::default())).await.unwrap();
    s.store().save(&with_account(with_language("cs"))).await.unwrap();
    s.write("{ broken");
    let store = s.store();
    let first = store.load().await.unwrap();
    let mut second = store.load().await.unwrap();
    // For example saving the window size on exit.
    second.ui.window_width = Some(900.0);
    store.save(&second).await.unwrap();
    let third = store.load().await.unwrap();
    for loaded in [&first, &second, &third] {
        assert_eq!(loaded.accounts, std::slice::from_ref(&account));
    }
    assert_eq!(third.ui.window_width, Some(900.0));
    // The backup is never replaced by a configuration without accounts.
    assert!(fs::read_to_string(store.backup_file()).unwrap().contains(&account.id.to_string()));
}

#[tokio::test]
async fn invalid_content_is_treated_as_corrupt() {
    let account = |fields: &str| {
        format!(r#"{{ "schemaVersion": 1, "accounts": [ {{ {fields} "displayName": "x", "protocol": "Imap" }} ] }}"#)
    };
    let cases = [
        vec![0xFF, 0x00, 0x13, 0x37],
        br#"{ "schemaVersion": 1, "general": { "theme": 2 } }"#.to_vec(),
        account(r#""id": "not-a-guid","#).into_bytes(),
        account(r#""id": "00000000000000000000000000000000","#).into_bytes(),
        account("").into_bytes(),
        account(r#""id": "0123456789abcdef0123456789abcdef", "server": { "host": "h", "port": 143, "security": "None" },"#)
            .into_bytes(),
        br#"{ "schemaVersion": "one" }"#.to_vec(),
        b"[ 1, 2 ]".to_vec(),
        br#"{ "schemaVersion": 1, /* comment */ "general": {} }"#.to_vec(),
    ];
    for content in cases {
        let s = Setup::new();
        assert_eq!(s.load(&content).await, AppConfiguration::default(), "{}", String::from_utf8_lossy(&content));
        assert_eq!(s.names("settings.json.corrupt-").len(), 1);
    }
}

#[tokio::test]
async fn plaintext_password_in_reference_field_is_discarded_and_never_written_back() {
    let s = Setup::new();
    let content = json!({ "schemaVersion": 1, "accounts": [{ "id": AccountId::new_random(), "displayName": "x", "protocol": "Imap",
        "authentication": { "kind": "Password", "passwordReference": "hunter2" } }] });
    let loaded = s.load(content.to_string()).await;
    fs::remove_file(s.file()).unwrap(); // so the backup does not keep the plain text either
    s.store().save(&loaded).await.unwrap();
    assert_eq!(loaded.accounts[0].authentication.password_reference, None);
    assert_eq!(loaded.accounts[0].authentication.kind, AuthenticationKind::Password);
    assert!(!s.read().contains("hunter2") && !s.log.text().contains("hunter2"));
    assert!(s.log.has_warning());
}

#[tokio::test]
async fn missing_and_null_properties_get_model_defaults() {
    let s = Setup::new();
    let content = json!({
        "schemaVersion": 1,
        "general": { "language": "cs" },
        "ui": null,
        "accounts": [{ "id": AccountId::new_random(), "displayName": "x", "protocol": "Imap", "authentication": null,
            "monitoredFolders": null }],
        "rules": [{ "id": Uuid::new_v4(), "name": "r", "conditions": {
            "conditions": [{ "field": "Subject", "operator": "Contains" }],
            "groups": [{ "conditions": [{ "field": "Subject", "operator": "Equals", "value": null }] }] } }],
        "customOAuthRegistrations": [{ "id": "c", "displayName": "c", "clientKind": "NativeAppPkce", "resources": [
            { "id": "r", "protocols": ["Imap"], "allowedHosts": ["imap.example.org"],
              "scopes": { "readOnly": ["s"], "manage": ["s"] } }] }],
    });
    let loaded = s.load(content.to_string()).await;
    assert_eq!(loaded.general, with_language("cs").general);
    assert_eq!(loaded.ui, UiPreferences::default());
    let account = &loaded.accounts[0];
    assert_eq!(*account, AccountSettings::new(account.id, "x", MailProtocol::Imap));
    assert!(account.is_enabled && account.notifications.enabled);
    assert_eq!(account.poll_interval, Duration::from_secs(300));
    let rule = &loaded.rules[0];
    assert!(rule.is_enabled && rule.actions.is_empty());
    assert_eq!((rule.conditions.conditions[0].value.as_str(), rule.conditions.groups[0].conditions[0].value.as_str()), ("", ""));
    let registration = &loaded.custom_oauth_registrations[0];
    assert_eq!(registration.account_types, OAuthAccountTypes::BOTH);
    assert!(registration.redirect_uris.is_empty() && registration.email_domains.is_empty());
}

#[tokio::test]
async fn unknown_properties_are_ignored() {
    let s = Setup::new();
    let loaded = s.load(r#"{ "schemaVersion": 1, "somethingNew": [1], "general": { "language": "cs", "extra": true } }"#).await;
    assert_eq!(loaded, with_language("cs"));
}

/// Only references to the secret store and addresses of token endpoints may stand where a secret could.
fn assert_no_secrets(value: &Value) {
    match value {
        Value::Object(object) => {
            for (name, value) in object {
                let lower = name.to_lowercase();
                if ["password", "token", "secret"].iter().any(|word| lower.contains(word))
                    && let Value::String(text) = value
                {
                    let endpoint = lower.ends_with("endpoint") && text.starts_with("https://");
                    assert!(endpoint || SecretReference::parse(text).is_some(), "{name}");
                }
                assert_no_secrets(value);
            }
        }
        Value::Array(items) => items.iter().for_each(assert_no_secrets),
        _ => {}
    }
}

#[tokio::test]
async fn saved_and_exported_files_contain_no_secrets() {
    let s = Setup::new();
    let mut configuration = dotnet_configuration();
    configuration.custom_oauth_registrations[0].client_secret = Some("GOCSPX-not-really-secret".into());

    let exported = String::from_utf8(settings_transfer::export(&configuration, DateTime::UNIX_EPOCH).unwrap()).unwrap();
    for absent in ["secret:", "1234567890", "GOCSPX"] {
        assert!(!exported.contains(absent), "{absent}");
    }
    assert!(exported.contains("IMAP") && exported.contains("\"registrationId\": \"google\""));
    assert_no_secrets(&serde_json::from_str(&exported).unwrap());

    s.store().save(&configuration).await.unwrap();
    assert!(!s.read().contains("GOCSPX") && !s.log.text().contains("GOCSPX"));
    assert_no_secrets(&serde_json::from_str(&s.read()).unwrap());
}

/// Settings added later are optional: older files load with their defaults.
#[tokio::test]
async fn files_without_later_keys_load_with_the_defaults() {
    let s = Setup::new();
    let later = [
        "accountColorStyle",
        "deleteMode",
        "confirmMoveToTrash",
        "confirmPermanentDelete",
        "navigationLayout",
        "markReadOnView",
        "markReadOnServerOnView",
        "trayCountMode",
    ];
    let loaded = s
        .load_changed(|document| {
            remove(document, "general", &later);
            remove(document, "ui", &["unreadOnly", "selectedNavigation"]);
            document.as_object_mut().unwrap().remove("updates").unwrap();
            document["accounts"][0]["color"] = Value::Null;
        })
        .await;
    let general = &loaded.general;
    assert_eq!(general.account_color_style, MessageListAccountColorStyle::Stripe);
    assert_eq!(general.delete_mode, DeleteMode::Immediate);
    assert!(general.confirm_move_to_trash && general.confirm_permanent_delete);
    assert_eq!(general.navigation_layout, NavigationLayout::SidePanel);
    assert_eq!(general.mark_read_on_view, MarkReadOnViewMode::PreviewAndWindow);
    assert!(!general.mark_read_on_server_on_view);
    assert_eq!(general.tray_count_mode, TrayCountMode::New);
    assert!(!loaded.ui.unread_only && loaded.ui.selected_navigation.is_none());
    assert_eq!(loaded.updates, UpdateSettings::default());
    assert!(!loaded.updates.check_automatically && loaded.updates.source == GITHUB_RELEASES_SOURCE);
    assert!(!general.compact_mode);
    assert!(loaded.accounts.len() == 2 && loaded.accounts.iter().all(|a| a.color.is_none()));
    assert!(s.names("settings.json.corrupt-").is_empty());
}

#[tokio::test]
async fn later_values_round_trip_by_name() {
    use {MarkReadOnViewMode as View, MessageListAccountColorStyle as Style, TrayCountMode as Tray};
    for (style, style_name, view, view_name, tray, tray_name) in [
        (Style::RowTint, "RowTint", View::Never, "Never", Tray::None, "None"),
        (Style::LeftBorder, "LeftBorder", View::MessageWindow, "MessageWindow", Tray::Unread, "Unread"),
        (Style::None, "None", View::PreviewAndWindow, "PreviewAndWindow", Tray::NewAndUnread, "NewAndUnread"),
    ] {
        let s = Setup::new();
        let configuration = AppConfiguration {
            general: GeneralSettings {
                account_color_style: style,
                mark_read_on_view: view,
                mark_read_on_server_on_view: true,
                tray_count_mode: tray,
                delete_mode: DeleteMode::MarkForDeletion,
                confirm_move_to_trash: false,
                confirm_permanent_delete: false,
                navigation_layout: NavigationLayout::Tabs,
                ..Default::default()
            },
            ui: UiPreferences {
                unread_only: true,
                sort_column: Some("Subject".into()),
                sort_descending: false,
                ..Default::default()
            },
            updates: UpdateSettings { check_automatically: true, include_prereleases: true, ..Default::default() },
            ..Default::default()
        };
        s.store().save(&configuration).await.unwrap();
        let text = s.read();
        for expected in [
            format!("\"accountColorStyle\": \"{style_name}\""),
            format!("\"markReadOnView\": \"{view_name}\""),
            format!("\"trayCountMode\": \"{tray_name}\""),
            "\"markReadOnServerOnView\": true".into(),
            "\"deleteMode\": \"MarkForDeletion\"".into(),
            "\"confirmMoveToTrash\": false".into(),
            "\"navigationLayout\": \"Tabs\"".into(),
            "\"unreadOnly\": true".into(),
            "\"checkAutomatically\": true".into(),
            "\"includePrereleases\": true".into(),
            "\"source\": \"GitHubReleases\"".into(),
        ] {
            assert!(text.contains(&expected), "{expected}");
        }
        assert!(!text.contains("//"));
        assert_eq!(s.store().load().await.unwrap(), configuration);
    }
}

/// The key is written only when a program was chosen, so that other files stay as they were.
#[tokio::test]
async fn the_mail_program_is_optional() {
    let s = Setup::new();
    s.store().save(&AppConfiguration::default()).await.unwrap();
    assert!(!s.read().contains("mailClientPath"));
    let loaded = s.load_changed(|document| document["general"]["mailClientPath"] = Value::Null).await;
    assert_eq!(loaded.general.mail_client_path, None);

    let mut configuration = AppConfiguration::default();
    configuration.general.mail_client_path = Some(r"C:\Mail\mail.exe".into());
    s.store().save(&configuration).await.unwrap();
    assert_eq!(s.store().load().await.unwrap(), configuration);
}

/// An invalid file is never half applied: it is moved aside and the defaults are used.
#[tokio::test]
async fn unknown_or_numeric_names_are_not_loaded_silently() {
    for (name, value) in [("deleteMode", json!("Shred")), ("navigationLayout", json!("Ribbon")), ("navigationLayout", json!(1))] {
        let s = Setup::new();
        s.store().save(&AppConfiguration::default()).await.unwrap();
        let mut document: Value = serde_json::from_str(&s.read()).unwrap();
        document["general"][name] = value;
        assert_eq!(s.load(document.to_string()).await, AppConfiguration::default());
        assert_eq!(s.names("settings.json.corrupt-").len(), 1);
    }
}

#[tokio::test]
async fn rule_execution_is_optional_and_custom_values_round_trip() {
    let s = Setup::new();
    let mut loaded =
        s.load(r#"{ "schemaVersion": 1, "rules": [ { "id": "6f1d7a33-46b0-4c1e-9a55-1d0e3a6d2b10", "name": "Old" } ] }"#).await;
    assert_eq!(loaded.rule_execution, RuleExecutionSettings::default());
    assert!(loaded.rules[0].is_enabled);
    let custom = RuleExecutionSettings { allow_body_fetch_for_rules: false, max_body_fetches_per_cycle: 7, ..Default::default() };
    loaded.rule_execution = custom.clone();
    s.store().save(&loaded).await.unwrap();
    assert_eq!(s.store().load().await.unwrap().rule_execution, custom);

    let partial = s.load(r#"{ "schemaVersion": 1, "ruleExecution": { "maxBodyFetchesPerCycle": 3 } }"#).await;
    assert_eq!(partial.rule_execution, RuleExecutionSettings { max_body_fetches_per_cycle: 3, ..Default::default() });
}

fn with_agents() -> AppConfiguration {
    let mut configuration = dotnet_configuration();
    let target = AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "later-kind".into() };
    configuration.rules[0].agent_handoff = Some(RuleHandoff { include_text: true, ..RuleHandoff::new(target.id) });
    configuration.agents.set_enabled(true);
    configuration.agents.targets.push(target);
    configuration.agents.allow_account(&configuration.accounts[0], true);
    configuration.agents.allow_rule(&configuration.rules[0], true);
    configuration
}

#[tokio::test]
async fn handover_to_agents_is_written_only_when_used() {
    let s = Setup::new();
    s.store().save(&dotnet_configuration()).await.unwrap();
    assert!(!s.read().to_lowercase().contains("agent"));
    let configuration = with_agents();
    s.store().save(&configuration).await.unwrap();
    assert_eq!(s.store().load().await.unwrap(), configuration);
}

#[tokio::test]
async fn permanent_deletion_and_reach_are_stored_so_that_earlier_versions_do_less() {
    let s = Setup::new();
    let mut configuration = dotnet_configuration();
    s.store().save(&configuration).await.unwrap();
    assert!(!s.read().contains("permanently") && !s.read().contains("appliesTo"));
    let action = |kind| RuleAction { kind, argument: None };
    configuration.rules[0].actions = vec![action(RuleActionKind::DeletePermanently), action(RuleActionKind::MoveToTrash)];
    configuration.rules[0].applies_to = RuleReach::All;
    s.store().save(&configuration).await.unwrap();
    assert_eq!(s.store().load().await.unwrap(), configuration);

    // Earlier versions do not know the property "permanently": they move to the Trash.
    let mut document: Value = serde_json::from_str(&s.read()).unwrap();
    let rule = &mut document["rules"][0];
    assert_eq!(rule["actions"][0], json!({"kind": "MoveToTrash", "argument": null, "permanently": true}));
    assert_eq!(rule["actions"][1], json!({"kind": "MoveToTrash", "argument": null}));
    assert_eq!(rule["appliesTo"], "All");

    // What cannot be read becomes the narrower choice.
    rule["actions"][0]["permanently"] = "perhaps".into();
    rule["actions"][1] = json!({"kind": "Flag", "permanently": true});
    rule["appliesTo"] = "Everything".into();
    fs::write(s.file(), document.to_string()).unwrap();
    let loaded = s.store().load().await.unwrap();
    assert_eq!(loaded.rules[0].actions, [action(RuleActionKind::MoveToTrash), action(RuleActionKind::Flag)]);
    assert_eq!(loaded.rules[0].applies_to, RuleReach::New);
}

#[tokio::test]
async fn consents_of_a_deleted_rule_are_not_stored() {
    let s = Setup::new();
    let mut configuration = with_agents();
    let rule = configuration.rules.remove(0);
    s.store().save(&configuration).await.unwrap();
    let mut loaded = s.store().load().await.unwrap();
    loaded.rules.insert(0, rule);
    assert!(!loaded.agents.allows_rule(&loaded.rules[0]));
}

#[tokio::test]
async fn unreadable_handover_settings_turn_it_off_and_keep_the_rest() {
    let s = Setup::new();
    s.store().save(&with_agents()).await.unwrap();
    let mut document: Value = serde_json::from_str(&s.read()).unwrap();
    document["agents"]["enabled"] = "perhaps".into();
    document["rules"][0]["agentHandoff"] = 5.into();
    fs::write(s.file(), document.to_string()).unwrap();
    let loaded = s.store().load().await.unwrap();
    assert_eq!(loaded, dotnet_configuration());
}

#[tokio::test]
async fn consents_do_not_come_back_from_the_backup() {
    let s = Setup::new();
    s.store().save(&with_agents()).await.unwrap();
    let mut withdrawn = with_agents();
    withdrawn.agents.withdraw_all();
    s.store().save(&withdrawn).await.unwrap();
    let restored = s.load("{ broken").await;
    let again = s.store().load().await.unwrap();
    for configuration in [&restored, &again] {
        assert!(!configuration.agents.enabled);
        assert!(configuration.agents.allowed_accounts.is_empty() && configuration.agents.allowed_rules.is_empty());
        assert_eq!((configuration.agents.targets.len(), configuration.rules.len(), configuration.accounts.len()), (1, 1, 2));
        assert!(configuration.rules[0].agent_handoff.is_some());
    }
}
