use super::popman::tests::{basic_ini, data_file, ini_path};
use super::test_support::*;
use super::thunderbird::tests::{PREFS_JS, profiles_root};
use super::*;
use ImportNoticeCode::*;
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::*,
    configuration::{AppConfiguration, ConfigurationError, ConfigurationStore},
    import::*,
    rules::*,
    secrets::SecretReference,
};
use std::{
    collections::HashSet,
    path::PathBuf,
    sync::atomic::{AtomicUsize, Ordering},
};
use uuid::Uuid;

fn pop_man_harness() -> ImportHarness {
    let harness = ImportHarness::new();
    harness.files.add(&ini_path(), basic_ini());
    let rules = r#"[Name="Home quiet", Account="Home POP"]
Subject contains "newsletter" -> NotNew

[Account="Work POP TLS"]
Subject contains "invoice" -> Color(00FF00)

Subject contains "lottery" -> Delete
"#;
    harness.files.add(&data_file("Rules.txt"), crlf(rules));
    harness.files.add(&data_file("BlackList.dat"), "spam@example.com\r\n");
    harness
}
fn location() -> ImportSourceLocation {
    ImportSourceLocation::pop_man_ini_file(ini_path())
}
async fn try_read(service: &DefaultImportService, location: &ImportSourceLocation) -> Result<ImportPlan, ImportError> {
    service.read(location, &ImportReadOptions::default(), &CancellationToken::new()).await
}
async fn read(service: &DefaultImportService) -> ImportPlan {
    try_read(service, &location()).await.unwrap()
}
async fn apply(service: &DefaultImportService, plan: &ImportPlan, selection: &ImportSelection) -> ImportResult {
    service.apply(plan, selection, &CancellationToken::new()).await.unwrap()
}
async fn apply_defaults(service: &DefaultImportService, plan: &ImportPlan) -> ImportResult {
    apply(service, plan, &ImportSelection::defaults(plan)).await
}
fn ids(list: &[&str]) -> HashSet<String> {
    list.iter().map(|id| id.to_string()).collect()
}
fn named<'a>(configuration: &'a AppConfiguration, name: &str) -> &'a AccountSettings {
    configuration.accounts.iter().find(|a| a.display_name == name).unwrap()
}
fn rule<'a>(configuration: &'a AppConfiguration, name: &str) -> &'a MailRule {
    configuration.rules.iter().find(|r| r.name == name).unwrap()
}
fn outcome<'a>(results: &'a [ImportItemResult], id: &str) -> &'a ImportItemResult {
    results.iter().find(|r| r.item_id == id).unwrap()
}
fn implicit_tls(host: &str, port: i32) -> Option<ServerEndpoint> {
    Some(ServerEndpoint { host: host.into(), port, security: TransportSecurity::ImplicitTls })
}
fn assert_safe(rules: &[MailRule]) {
    assert!(rules.iter().all(|r| r.mode == RuleExecutionMode::Simulation && !r.destructive_actions_authorized));
}

#[tokio::test]
async fn apply_commits_selected_items_once_and_reapply_does_not_duplicate() {
    let harness = pop_man_harness();
    let service = harness.service();
    let plan = read(&service).await;
    assert!(plan.accounts.iter().all(|a| a.status != ImportItemStatus::Duplicate));
    assert_eq!(plan.created_utc, FixedClock.now_utc());

    let result = apply_defaults(&service, &plan).await;
    assert_eq!(result.imported_account_count(), 3);
    assert_eq!(result.imported_rule_count(), 4);
    assert!(result.general_settings_applied);
    assert_eq!(harness.store.saves(), 1);
    let config = harness.store.current();
    assert_eq!(config.accounts.iter().map(|a| a.sort_order).collect::<Vec<_>>(), [0, 1, 2]);
    assert!(config.accounts.iter().all(|a| a.authentication.password_reference.is_none()));
    assert_eq!(config.rules.len(), 4);
    assert_safe(&config.rules);
    assert_eq!(config.general.language.as_deref(), Some("cs"));
    // Rules are bound to the imported accounts by the PopMan account name.
    assert_eq!(rule(&config, "Home quiet").account_scope, [named(&config, "Home POP").id]);
    assert_eq!(harness.ledger.entries.lock().unwrap().len(), 7);

    // The same plan again: everything is recognized and skipped.
    let again = apply_defaults(&service, &plan).await;
    assert_eq!((again.imported_account_count(), again.imported_rule_count()), (0, 0));
    assert!(again.accounts.iter().chain(&again.rules).all(|r| r.outcome == ImportItemOutcome::SkippedDuplicate));
    let config = harness.store.current();
    assert_eq!((config.accounts.len(), config.rules.len()), (3, 4));

    // A new preview marks everything as duplicate and selects nothing.
    let replan = read(&service).await;
    assert!(replan.accounts.iter().all(|a| a.status == ImportItemStatus::Duplicate));
    assert!(replan.rules.iter().all(|r| r.status == ImportItemStatus::Duplicate));
    assert!(ImportSelection::defaults(&replan).account_item_ids.is_empty());
}

#[tokio::test]
async fn existing_accounts_are_detected_by_protocol_host_and_login() {
    let harness = pop_man_harness();
    let mut existing = AccountSettings::new(AccountId::new_random(), "Mine", MailProtocol::Pop3);
    existing.user_name = Some("ALICE@example.com".into());
    existing.server = implicit_tls("POP.EXAMPLE.COM.", 995);
    existing.authentication.password_reference = Some(SecretReference::new_random());
    harness.store.set(AppConfiguration { accounts: vec![existing.clone()], ..Default::default() });
    let service = harness.service();
    let plan = read(&service).await;
    let duplicate = account(&plan.accounts, "Acc1");
    assert_eq!(duplicate.status, ImportItemStatus::Duplicate);
    assert_eq!(duplicate.duplicate_of, Some(existing.id));
    assert!(!duplicate.is_selected_by_default());

    // Selected anyway with the default action (skip): its rule is bound to the existing account.
    let all = plan.accounts.iter().map(|a| a.item_id.clone()).collect();
    let selection = ImportSelection { account_item_ids: all, ..ImportSelection::defaults(&plan) };
    let result = apply(&service, &plan, &selection).await;
    assert_eq!(outcome(&result.accounts, "Acc1").outcome, ImportItemOutcome::SkippedDuplicate);
    let config = harness.store.current();
    assert_eq!(config.accounts.len(), 3);
    assert_eq!(config.accounts[0], existing);
    assert_eq!(rule(&config, "Home quiet").account_scope, [existing.id]);
}

#[tokio::test]
async fn duplicate_can_be_added_as_new_on_explicit_request() {
    let harness = pop_man_harness();
    let service = harness.service();
    apply_defaults(&service, &read(&service).await).await;
    let selection = ImportSelection {
        account_item_ids: ids(&["Acc2"]),
        duplicate_actions: [("Acc2".into(), ImportDuplicateAction::AddAsNew)].into(),
        ..Default::default()
    };
    let result = apply(&service, &read(&service).await, &selection).await;
    assert_eq!(result.imported_account_count(), 1);
    let config = harness.store.current();
    assert_eq!(config.accounts.len(), 4);
    assert_eq!(config.accounts.iter().map(|a| a.id).collect::<HashSet<_>>().len(), 4);
}

#[tokio::test]
async fn unselected_account_leaves_scoped_rule_disabled_instead_of_global() {
    let harness = pop_man_harness();
    let service = harness.service();
    let plan = read(&service).await;
    let selection = ImportSelection { account_item_ids: ids(&["Acc2", "Acc3"]), ..ImportSelection::defaults(&plan) };
    let result = apply(&service, &plan, &selection).await;
    let config = harness.store.current();
    let rule = rule(&config, "Home quiet");
    assert!(!rule.is_enabled && rule.account_scope.is_empty());
    assert!(result.rules.iter().any(|r| has(&r.notices, ApplyRuleScopeUnresolved)));
}

#[tokio::test]
async fn alternative_settings_are_used_when_selected() {
    let harness = pop_man_harness();
    let service = harness.service();
    let plan = read(&service).await;
    let selection = ImportSelection { use_alternative_for: ids(&["Acc1"]), ..ImportSelection::defaults(&plan) };
    apply(&service, &plan, &selection).await;
    assert_eq!(named(&harness.store.current(), "Home POP").server, implicit_tls("pop.example.com", 995));
}

#[tokio::test]
async fn changed_source_is_refused_at_apply_and_nothing_is_written() {
    let harness = pop_man_harness();
    let service = harness.service();
    let plan = read(&service).await;
    harness.files.add(&data_file("BlackList.dat"), "spam@example.com\r\nmore@example.com\r\n");
    let result = service.apply(&plan, &ImportSelection::defaults(&plan), &CancellationToken::new()).await;
    assert!(matches!(result, Err(ImportError::SourceChanged)));
    assert_eq!(harness.store.saves(), 0);
    assert!(harness.ledger.entries.lock().unwrap().is_empty());
}

#[tokio::test]
async fn tampered_plan_cannot_import_credentials_or_active_rules() {
    let harness = pop_man_harness();
    let service = harness.service();
    let mut plan = read(&service).await;
    let selection = ImportSelection::defaults(&plan);
    for account in &mut plan.accounts {
        account.settings.authentication.password_reference = Some(SecretReference::new_random());
    }
    for draft in &mut plan.rules {
        draft.rule.mode = RuleExecutionMode::Active;
        draft.rule.destructive_actions_authorized = true;
    }
    apply(&service, &plan, &selection).await;
    let config = harness.store.current();
    assert_eq!((config.accounts.len(), config.rules.len()), (3, 4));
    assert!(config.accounts.iter().all(|a| a.authentication.password_reference.is_none()));
    assert_safe(&config.rules);
}

#[tokio::test]
async fn invalid_account_is_reported_and_the_rest_is_imported() {
    let harness = pop_man_harness();
    let target = harness.target().with_validator(Box::new(|account| {
        let is_rejected = account.display_name == "Office IMAP";
        is_rejected.then(|| "Rejected by the application validator.".to_owned()).into_iter().collect()
    }));
    let service = harness.service_with(target);
    let result = apply_defaults(&service, &read(&service).await).await;
    let invalid = outcome(&result.accounts, "Acc3");
    assert_eq!(invalid.outcome, ImportItemOutcome::Invalid);
    assert!(has(&invalid.notices, AccountValidationFailed));
    assert_eq!(harness.store.current().accounts.len(), 2);
}

#[tokio::test]
async fn ledger_write_failure_is_reported_but_the_import_is_kept() {
    let harness = pop_man_harness();
    harness.ledger.fail_writes.store(true, Ordering::Relaxed);
    let service = harness.service();
    let result = apply_defaults(&service, &read(&service).await).await;
    assert!(has(&result.notices, ApplyLedgerNotWritten));
    let config = harness.store.current();
    assert_eq!(config.accounts.len(), 3);

    // Accounts and rules are recognized without the ledger too, so repeating the import adds nothing.
    let replan = read(&service).await;
    assert!(replan.accounts.iter().all(|a| a.status == ImportItemStatus::Duplicate));
    for draft in &replan.rules {
        assert_eq!(draft.status, ImportItemStatus::Duplicate);
        assert!(config.rules.iter().any(|r| Some(r.id) == draft.duplicate_of));
    }
    assert_eq!(apply_defaults(&service, &replan).await.imported_rule_count(), 0);
    assert_eq!(harness.store.current().rules.len(), 4);
}

#[tokio::test]
async fn a_rule_that_differs_from_the_existing_ones_is_not_a_duplicate() {
    let harness = pop_man_harness();
    harness.ledger.fail_writes.store(true, Ordering::Relaxed);
    let service = harness.service();
    apply_defaults(&service, &read(&service).await).await;

    // The user changed one imported rule. Disabling or activating the others does not matter.
    let mut config = harness.store.current();
    for rule in &mut config.rules {
        if rule.name == "Home quiet" {
            rule.name = "Home quiet (edited)".into();
        } else {
            rule.is_enabled = false;
            rule.mode = RuleExecutionMode::Active;
        }
    }
    harness.store.set(config);
    let replan = read(&service).await;
    let edited = replan.rules.iter().find(|r| r.rule.name == "Home quiet").unwrap();
    assert_ne!(edited.status, ImportItemStatus::Duplicate);
    assert_eq!(replan.rules.iter().filter(|r| r.status == ImportItemStatus::Duplicate).count(), 3);
}

#[tokio::test]
async fn ledger_entry_is_ignored_once_the_imported_account_was_deleted() {
    let harness = pop_man_harness();
    let service = harness.service();
    apply_defaults(&service, &read(&service).await).await;

    // The user changes the host of one imported account and deletes another one.
    let mut config = harness.store.current();
    config.accounts.retain(|a| a.display_name != "Work POP TLS");
    let home = config.accounts.iter_mut().find(|a| a.display_name == "Home POP").unwrap();
    home.server.as_mut().unwrap().host = "pop.example.org".into();
    harness.store.set(config);
    let replan = read(&service).await;
    let home = account(&replan.accounts, "Acc1");
    assert_eq!(home.status, ImportItemStatus::Duplicate);
    assert!(has(&home.notices, AccountPreviouslyImported));
    assert_ne!(account(&replan.accounts, "Acc2").status, ImportItemStatus::Duplicate);
}

#[tokio::test]
async fn duplicates_inside_one_source_are_imported_once() {
    let harness = ImportHarness::new();
    let account = |id: &str, name: &str| {
        format!("[Accounts\\{id}]\nName={name}\nProtocol=POP3 TLS\nServer=pop.example.com\nPort=995\nUser=same\nPass=\n\n")
    };
    harness.files.add(&ini_path(), crlf(&(account("Acc1", "A") + &account("Acc2", "B"))));
    let service = harness.service();
    let plan = read(&service).await;
    assert_eq!(plan.accounts[1].duplicate_of_item_id.as_deref(), Some("Acc1"));
    let everything = ImportSelection { account_item_ids: ids(&["Acc1", "Acc2"]), ..ImportSelection::defaults(&plan) };
    assert_eq!(apply(&service, &plan, &everything).await.imported_account_count(), 1);
    assert_eq!(harness.store.current().accounts.len(), 1);
}

#[tokio::test]
async fn read_rejects_unknown_sources_and_missing_files() {
    let harness = ImportHarness::new();
    let missing = try_read(&harness.service(), &location()).await.unwrap_err();
    assert_eq!(error_code(&missing), Some(SourceFileMissing));

    let sources: Vec<Arc<dyn ImportSource>> = vec![Arc::new(harness.pop_man())];
    let only_pop_man =
        DefaultImportService::new(sources, Arc::new(harness.target()), harness.ledger.clone(), Arc::new(FixedClock));
    let thunderbird = ImportSourceLocation::thunderbird_profile(ini_path());
    assert!(matches!(try_read(&only_pop_man, &thunderbird).await, Err(ImportError::Source { .. })));
}

#[tokio::test]
async fn cancellation_is_honoured() {
    let harness = pop_man_harness();
    let cancel = CancellationToken::new();
    cancel.cancel();
    let result = harness.service().read(&location(), &ImportReadOptions::default(), &cancel).await;
    assert!(matches!(result, Err(ImportError::Cancelled)));
    assert_eq!(harness.store.saves(), 0);
}

#[tokio::test]
async fn discovery_combines_sources_without_reading_settings() {
    let harness = ImportHarness::new();
    harness.registry.dword("Settings", "UpdateInterval", 5);
    let ini = "[Profile0]\nName=p\nIsRelative=1\nPath=Profiles/p\nDefault=1\n";
    harness.files.add(&profiles_root().join("profiles.ini"), ini);
    harness.files.add(&profiles_root().join("Profiles").join("p").join("prefs.js"), PREFS_JS);
    let discovery = harness.service().discover(&CancellationToken::new()).await.unwrap();
    let kinds: Vec<_> = discovery.candidates.iter().map(|c| c.kind).collect();
    assert_eq!(kinds, [ImportLocationKind::PopManRegistry, ImportLocationKind::ThunderbirdProfile]);
    assert_eq!(harness.registry.read_count.load(Ordering::Relaxed), 0);
    assert!(!file_names(&harness.files.opened()).contains(&"prefs.js".into()));
}

/// Keeps the configuration as JSON, so that imported settings pass through their serialized form.
struct JsonStore(PathBuf);
#[async_trait]
impl ConfigurationStore for JsonStore {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        let json = std::fs::read(&self.0).ok();
        Ok(json.map(|j| serde_json::from_slice(&j).unwrap()).unwrap_or_default())
    }
    async fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError> {
        std::fs::write(&self.0, serde_json::to_vec(configuration).unwrap()).unwrap();
        Ok(())
    }
}

#[tokio::test]
async fn thunderbird_import_end_to_end_with_files() {
    let harness = ImportHarness::new();
    let profile = path_of(&["tb", "Profiles", "main"]);
    harness.files.add(&profile.join("prefs.js"), PREFS_JS);
    let directory = tempfile::tempdir().unwrap();
    let ledger_path = directory.path().join(LEDGER_FILE_NAME);
    let store = Arc::new(JsonStore(directory.path().join("settings.json")));
    // Each service stands for a new process.
    let service = || {
        let target = ConfigurationImportTarget::new(Arc::new(StoreConfigurationEditor::new(store.clone())));
        let ledger = Arc::new(JsonImportLedger::new(ledger_path.clone()));
        DefaultImportService::new(vec![Arc::new(harness.thunderbird())], Arc::new(target), ledger, Arc::new(FixedClock))
    };
    let location = ImportSourceLocation::thunderbird_profile(profile);
    let first = service();
    let plan = try_read(&first, &location).await.unwrap();
    assert_eq!(apply_defaults(&first, &plan).await.imported_account_count(), 4);

    let reloaded = store.load().await.unwrap();
    assert_eq!(reloaded.accounts.len(), 4);
    let is_google = |a: &AccountSettings| a.authentication.oauth.as_ref().is_some_and(|o| o.registration_id == "google");
    assert!(reloaded.accounts.iter().any(|a| a.protocol == MailProtocol::GmailApi && is_google(a)));
    let ledger = std::fs::read_to_string(&ledger_path).unwrap();
    for private in ["example", "@", "//"] {
        assert!(!ledger.contains(private), "{ledger}");
    }
    let replan = try_read(&service(), &location).await.unwrap();
    assert!(replan.accounts.iter().all(|a| a.status == ImportItemStatus::Duplicate));
}

#[tokio::test]
async fn configuration_target_validates_the_commit_and_reports_saved_ones() {
    let harness = ImportHarness::new();
    let committed = Arc::new(AtomicUsize::new(0));
    let counter = committed.clone();
    let target = harness.target().on_committed(Box::new(move |_| {
        counter.fetch_add(1, Ordering::Relaxed);
    }));
    let mut account = AccountSettings::new(AccountId::new_random(), "A", MailProtocol::Imap);
    account.server = implicit_tls("imap.example.com", 993);
    let accounts = |account: &AccountSettings| ImportCommit { accounts_to_add: vec![account.clone()], ..Default::default() };
    let rules = |rule: &MailRule| ImportCommit { rules_to_add: vec![rule.clone()], ..Default::default() };
    target.commit(accounts(&account)).await.unwrap();
    assert_eq!(committed.load(Ordering::Relaxed), 1);

    let mut active = MailRule::new(Uuid::new_v4(), "r");
    active.mode = RuleExecutionMode::Active;
    let mut with_secret = AccountSettings { id: AccountId::new_random(), ..account.clone() };
    with_secret.authentication.password_reference = Some(SecretReference::new_random());
    let mut unknown_scope = MailRule::new(Uuid::new_v4(), "r");
    unknown_scope.account_scope = vec![AccountId::new_random()];
    for commit in [rules(&active), accounts(&account), accounts(&with_secret), rules(&unknown_scope)] {
        assert!(matches!(target.commit(commit).await, Err(ImportError::Validation(_))));
    }
    let config = harness.store.current();
    assert_eq!((config.accounts.len(), config.rules.len()), (1, 0));
    assert_eq!((committed.load(Ordering::Relaxed), harness.store.saves()), (1, 1));
}
