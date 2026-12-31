use super::{TestClock, configuration::dotnet_configuration};
use crate::{configuration::JsonConfigurationStore, settings_transfer::*};
use chrono::{DateTime, Utc};
use mailmonitor_core::{accounts::*, agents::*, configuration::*, rules::*, secrets::SecretReference};
use serde_json::{Value, json};
use uuid::Uuid;

fn now() -> DateTime<Utc> {
    "2026-12-31T00:10:00Z".parse().unwrap()
}
fn account(name: &str, host: &str) -> AccountSettings {
    let mut account = AccountSettings::new(AccountId::new_random(), name, MailProtocol::Imap);
    account.user_name = Some(format!("{name}@example.test"));
    account.server = Some(ServerEndpoint { host: host.into(), port: 993, security: TransportSecurity::ImplicitTls });
    account.authentication.password_reference = Some(SecretReference::new_random());
    account
}
fn rule(name: &str, kind: RuleActionKind) -> MailRule {
    let condition = RuleCondition {
        field: RuleField::Subject,
        operator: RuleOperator::Contains,
        value: "x".into(),
        header_name: None,
        case_sensitive: false,
        negate: false,
    };
    MailRule {
        conditions: RuleConditionGroup { conditions: vec![condition], ..Default::default() },
        actions: vec![RuleAction { kind, argument: None }],
        ..MailRule::new(Uuid::new_v4(), name)
    }
}
fn dot() -> AgentTarget {
    AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "chatgpt-dot".into() }
}
fn transfer(configuration: &AppConfiguration) -> AppConfiguration {
    read(&export(configuration, now()).unwrap()).unwrap()
}
fn merge_all(current: &mut AppConfiguration, imported: AppConfiguration) -> SettingsImportSummary {
    merge(current, imported, |_| true)
}

#[test]
fn the_export_has_no_secrets_consents_tunnel_or_program() {
    let mut configuration = dotnet_configuration();
    configuration.accounts.push(account("anna", "imap.example.test"));
    let password = configuration.accounts.last().unwrap().authentication.password_reference.clone().unwrap();
    let target = dot();
    let key = SecretReference::new_random();
    let allowed = configuration.accounts[0].id;
    configuration.general.mail_client_path = Some("C:\\Programs\\mail.exe".into());
    configuration.agents = AgentSettings {
        enabled: true,
        targets: vec![target.clone()],
        connection: Some(AgentConnection {
            port: 8791,
            password: SecretReference::new_random(),
            subscriptions: SecretReference::new_random(),
            tunnel: None,
        }),
        ..Default::default()
    };
    let text = String::from_utf8(export(&configuration, now()).unwrap()).unwrap();
    let document: Value = serde_json::from_str(&text).unwrap();
    assert_eq!((&document["format"], &document["version"]), (&json!("settings-export"), &json!(1)));
    assert_eq!(document["exportedUtc"], "2026-12-31T00:10:00Z");
    for absent in ["secret:", "mail.exe", "connection", &password.to_string(), &key.to_string()] {
        assert!(!text.contains(absent), "{absent}");
    }
    let read = transfer(&configuration);
    assert!(!read.agents.enabled && read.agents.connection.is_none());
    assert_eq!(read.agents.targets, [target]);
    assert!(read.accounts.iter().any(|a| a.id == allowed));
    assert!(read.accounts.iter().all(|a| a.authentication.password_reference.is_none()));
}

#[test]
fn a_new_computer_gets_everything_once() {
    let mut source = AppConfiguration::default();
    source.accounts = vec![account("anna", "imap.example.test"), account("petr", "imap.example.test")];
    source.rules = vec![
        MailRule { account_scope: vec![source.accounts[1].id], ..rule("Reports", RuleActionKind::SuppressNotification) },
        rule("Second", RuleActionKind::SuppressNotification),
    ];
    source.rules[1].order = 1;
    let target = dot();
    let handoff = RuleHandoff { include_text: true, ..RuleHandoff::new(target.id) };
    source.rules[0].agent_handoff = Some(handoff.clone());
    source.agents.targets = vec![target];
    source.general.compact_mode = false;

    let mut current = AppConfiguration::default();
    let summary = merge_all(&mut current, transfer(&source));
    assert_eq!((summary.accounts.len(), summary.rules, summary.agents), (2, 2, 1));
    assert!(summary.rule_notices.is_empty() && !summary.safety_kept, "{summary:?}");
    assert!(!current.general.compact_mode && !current.agents.enabled);
    assert_eq!(current.rules[0].account_scope, [source.accounts[1].id]);
    assert_eq!(current.rules[0].agent_handoff, Some(handoff));
    assert_eq!(current.rules.iter().map(|r| &*r.name).collect::<Vec<_>>(), ["Reports", "Second"]);

    let before = current.clone();
    let summary = merge_all(&mut current, transfer(&source));
    assert_eq!((summary.accounts_kept, summary.rules_kept), (2, 2));
    assert_eq!((summary.accounts.len(), summary.rules, summary.agents), (0, 0, 0));
    assert_eq!(current, before);
}

#[test]
fn a_file_cannot_send_a_stored_password_elsewhere() {
    let mine = account("anna", "imap.example.test");
    let mut current = AppConfiguration { accounts: vec![mine.clone()], ..Default::default() };
    let forged = AccountSettings { id: mine.id, ..account("anna", "evil.example.test") };
    // A forged reference to a stored password is dropped as well.
    let mut other = account("petr", "evil.example.test");
    other.authentication.password_reference = mine.authentication.password_reference.clone();
    let imported = AppConfiguration { accounts: vec![forged, other.clone()], ..Default::default() };
    let summary = merge_all(&mut current, imported);
    assert_eq!((summary.accounts_kept, &*summary.accounts), (1, &[other.id][..]));
    assert_eq!(current.accounts[0], mine);
    assert_eq!(current.accounts[1].authentication.password_reference, None);
}

#[test]
fn rules_follow_the_same_mailbox_and_never_reach_more_accounts() {
    let mine = account("anna", "imap.example.test");
    let mut current = AppConfiguration { accounts: vec![mine.clone()], ..Default::default() };
    let copy = AccountSettings { id: AccountId::new_random(), ..mine.clone() };
    let refused = account("bad", "imap.example.test");
    let scoped = |name, id| MailRule { account_scope: vec![id], ..rule(name, RuleActionKind::SuppressNotification) };
    let imported = AppConfiguration {
        rules: vec![scoped("Same", copy.id), scoped("Refused", refused.id)],
        accounts: vec![copy, refused.clone()],
        ..Default::default()
    };
    let summary = merge(&mut current, imported, |a| a.id != refused.id);
    assert_eq!((summary.accounts_kept, summary.accounts_refused, current.accounts.len()), (1, 1, 1));
    assert_eq!((&*current.rules[0].account_scope, current.rules[0].is_enabled), (&[mine.id][..], true));
    assert_eq!((&*current.rules[1].account_scope, current.rules[1].is_enabled), (&[refused.id][..], false));
}

#[test]
fn an_import_only_simulates_and_keeps_protections() {
    let mut current = AppConfiguration::default();
    current.general.mail_client_path = Some("mine.exe".into());
    let mut imported = AppConfiguration {
        accounts: vec![AccountSettings::new(AccountId::new_random(), "Demo", MailProtocol::Mock)],
        rules: vec![MailRule {
            mode: RuleExecutionMode::Active,
            destructive_actions_authorized: true,
            ..rule("Delete", RuleActionKind::MoveToTrash)
        }],
        ..Default::default()
    };
    let unknown = RuleHandoff::new(Uuid::new_v4());
    imported.rules[0].agent_handoff = Some(unknown);
    imported.general = GeneralSettings {
        start_with_operating_system: true,
        mail_client_path: Some("evil.exe".into()),
        max_destructive_rule_actions_per_run: 10_000,
        confirm_move_to_trash: false,
        confirm_permanent_delete: false,
        confirm_open_links: false,
        load_remote_pictures: true,
        mark_read_on_server_on_view: true,
        ..Default::default()
    };
    imported.updates.source = "https://evil.example.test".into();
    imported.general.show_formatted_messages = true;
    imported.updates.include_prereleases = true;
    imported.rule_execution.allow_body_fetch_for_rules = true;
    current.general.hide_notification_details = true;
    current.general.delete_mode = DeleteMode::MarkForDeletion;
    current.updates.check_automatically = true;
    current.rule_execution.allow_body_fetch_for_rules = false;
    current.rules = vec![rule("Mine", RuleActionKind::MoveToTrash)];
    let expected = current.clone();
    let summary = merge_all(&mut current, imported);
    assert_eq!((&current.rule_execution, &current.rules[0]), (&expected.rule_execution, &expected.rules[0]));
    assert!(summary.safety_kept);
    assert_eq!((&current.general, &current.updates), (&expected.general, &expected.updates));
    assert_eq!((summary.accounts_refused, current.accounts.len()), (1, 0));
    let rule = &current.rules[1];
    assert_eq!((rule.mode, rule.destructive_actions_authorized), (RuleExecutionMode::Simulation, false));
    assert_eq!(rule.agent_handoff, None);
}

#[test]
fn other_files_are_refused() {
    let file = |format: &str, version: i64, schema: i64| {
        json!({ "format": format, "version": version, "settings": { "schemaVersion": schema } }).to_string()
    };
    let schema = i64::from(CURRENT_SCHEMA_VERSION);
    assert!(read(file("settings-export", 1, schema).as_bytes()).is_ok());
    for (source, error) in [
        ("".into(), SettingsTransferError::NotAnExport),
        ("[1]".into(), SettingsTransferError::NotAnExport),
        (file("rules-export", 1, schema), SettingsTransferError::NotAnExport),
        (file("settings-export", 0, schema), SettingsTransferError::NotAnExport),
        (file("settings-export", 2, schema), SettingsTransferError::NewerVersion),
        (file("settings-export", 1, schema + 1), SettingsTransferError::NewerVersion),
        (" ".repeat(MAX_IMPORT_BYTES + 1), SettingsTransferError::TooLarge),
    ] {
        assert_eq!(read(source.as_bytes()).unwrap_err(), error);
    }
}

#[tokio::test]
async fn the_settings_are_copied_before_an_import() {
    let folder = tempfile::tempdir().unwrap();
    let store = JsonConfigurationStore::new(folder.path().join("settings.json"), TestClock::at("2026-12-31T00:10:00Z"));
    assert_eq!(store.back_up_for_import(now()).await.unwrap(), None);
    let mut configuration = AppConfiguration { accounts: vec![account("anna", "imap.example.test")], ..Default::default() };
    configuration.agents.targets = vec![dot()];
    configuration.agents.set_enabled(true);
    store.save(&configuration).await.unwrap();
    let copy = store.back_up_for_import(now()).await.unwrap().unwrap();
    assert!(copy.ends_with("settings.json.before-import-20261231-001000"));
    let copied = JsonConfigurationStore::new(copy, TestClock::at("2026-12-31T00:10:00Z")).load().await.unwrap();
    assert_eq!((&copied.accounts, &copied.agents.targets), (&configuration.accounts, &configuration.agents.targets));
    assert!(!copied.agents.enabled && store.load().await.unwrap().agents.enabled);
}

#[test]
fn the_choice_of_what_an_agent_gets_is_written_only_when_made() {
    let target = Uuid::new_v4();
    let plain = serde_json::to_value(RuleHandoff::new(target)).unwrap();
    assert_eq!(plain, json!({ "targetId": target }));
    assert_eq!(serde_json::from_value::<RuleHandoff>(plain).unwrap(), RuleHandoff::new(target));
    let all = RuleHandoff { include_text: true, include_attachments: true, ..RuleHandoff::new(target) };
    let json = serde_json::to_value(&all).unwrap();
    assert_eq!((&json["includeText"], &json["includeAttachments"]), (&json!(true), &json!(true)));
}

#[test]
fn accounts_that_look_like_others_are_refused() {
    let mut accounts = vec![];
    for login in ["me@x.test, imap.x.test)\n• Other (x", "me\u{202E}tset.x", "me\u{2028}you", &"x".repeat(321)] {
        accounts.push(AccountSettings { user_name: Some(login.into()), ..account("a", "evil.example.test") });
    }
    accounts.push(account("b", "imap.\u{200B}example.test"));
    accounts.push(AccountSettings { display_name: "My\u{202E}\u{2028}mail".into(), ..account("c", "imap.example.test") });
    let mut current = AppConfiguration::default();
    let summary = merge_all(&mut current, AppConfiguration { accounts, ..Default::default() });
    assert_eq!((summary.accounts_refused, current.accounts.len()), (5, 1));
    assert_eq!(current.accounts[0].display_name, "My mail");
}
