//! Export and import of all settings, for another computer or as a backup (File menu). Never with passwords or keys.

use crate::{
    app::App,
    config_updater::ConfigurationUpdater,
    rules_text,
    strings::{tr, trf},
};
use mailmonitor_agents::{create_connection, delete_connection};
use mailmonitor_application::accounts::validator;
use mailmonitor_core::{
    accounts::AccountSettings,
    configuration::{AppConfiguration, ConfigurationError},
    secrets::SecretStore,
};
use mailmonitor_infrastructure::{
    configuration::JsonConfigurationStore,
    settings_transfer::{self, MAX_IMPORT_BYTES, SettingsImportSummary, SettingsTransferError},
};
use std::{io::Read, path::PathBuf, sync::Arc};

const MAX_NOTICES: usize = 15;

pub async fn export(app: &App) {
    let (services, dialogs) = (&app.services, &app.dialogs);
    let title = tr("SettingsTransfer_ExportTitle");
    if !dialogs.confirm(title, tr("SettingsTransfer_ExportMessage"), tr("SettingsTransfer_ExportConfirm"), false).await {
        return;
    }
    let failed = |error: &dyn std::fmt::Display| {
        tracing::error!(%error, "The settings could not be exported");
        app.notify(title, tr("SettingsTransfer_ExportFailed"), true);
    };
    let configuration = match services.configuration.load().await {
        Ok(configuration) => configuration,
        Err(error) => return failed(&error),
    };
    let content = match settings_transfer::export(&configuration, services.clock.now_utc()) {
        Ok(content) => content,
        Err(error) => return failed(&error),
    };
    match dialogs.save_file(title, tr("SettingsTransfer_FileName"), tr("Rules_JsonFileType"), "json", content).await {
        Ok(true) => {
            tracing::info!(accounts = configuration.accounts.len(), rules = configuration.rules.len(), "Settings exported");
            app.notify(title, tr("SettingsTransfer_Exported"), false);
        }
        Ok(false) => {}
        Err(error) => failed(&error.kind()),
    }
}

/// Returns whether accounts were added, which need their passwords now.
pub async fn import(app: &App) -> bool {
    let (services, dialogs) = (&app.services, &app.dialogs);
    let title = tr("SettingsTransfer_ImportTitle");
    let Some(path) = dialogs.pick_file(title, tr("Rules_JsonFileType"), &["json"]).await else { return false };
    let imported = match read(path).await {
        Ok(imported) => imported,
        Err(key) => {
            dialogs.message(title, tr(key)).await;
            return false;
        }
    };
    let mut preview = match services.configuration.load().await {
        Ok(configuration) => configuration,
        Err(error) => {
            tracing::error!(%error, "The settings could not be read before an import");
            dialogs.message(title, tr("SettingsTransfer_ImportFailed")).await;
            return false;
        }
    };
    let summary = merge(&mut preview, imported.clone());
    if !dialogs.confirm(title, &question(&summary, &preview), tr("SettingsTransfer_ImportConfirm"), false).await {
        return false;
    }
    let store = &services.infrastructure.configuration;
    match apply(&services.configuration, store, &*services.secrets, services.clock.now_utc(), imported).await {
        Ok((summary, copy)) => {
            services.accounts.notify_accounts_changed_externally();
            services.agents.refresh();
            dialogs.message(title, &result(&summary, copy)).await;
            !summary.accounts.is_empty()
        }
        Err(error) => {
            tracing::error!(%error, "The settings could not be imported");
            dialogs.message(title, tr("SettingsTransfer_ImportFailed")).await;
            false
        }
    }
}

fn merge(current: &mut AppConfiguration, imported: AppConfiguration) -> SettingsImportSummary {
    settings_transfer::merge(current, imported, |account| validator::validate(account).is_empty())
}

/// The settings of a file, or the key of the text that says why it cannot be used.
async fn read(path: PathBuf) -> Result<AppConfiguration, &'static str> {
    let read = move || {
        let mut source = Vec::new();
        let file = std::fs::File::open(path).map_err(|error| {
            tracing::warn!(kind = ?error.kind(), "A settings file could not be opened");
            "SettingsTransfer_ImportFailed"
        })?;
        file.take(MAX_IMPORT_BYTES as u64 + 1).read_to_end(&mut source).map_err(|_| "SettingsTransfer_ImportFailed")?;
        settings_transfer::read(&source).map_err(|error| {
            tracing::warn!(%error, "A settings file was refused");
            match error {
                SettingsTransferError::TooLarge => "SettingsTransfer_TooLarge",
                SettingsTransferError::NotAnExport => "SettingsTransfer_NotAnExport",
                SettingsTransferError::NewerVersion => "SettingsTransfer_NewerVersion",
            }
        })
    };
    tokio::task::spawn_blocking(read).await.unwrap_or(Err("SettingsTransfer_ImportFailed"))
}

/// Copies the current settings and adds the imported ones. What was added, and the copy.
async fn apply(
    updater: &ConfigurationUpdater,
    store: &Arc<JsonConfigurationStore>,
    secrets: &dyn SecretStore,
    now: chrono::DateTime<chrono::Utc>,
    imported: AppConfiguration,
) -> Result<(SettingsImportSummary, Option<PathBuf>), ConfigurationError> {
    let copy = store.back_up_for_import(now).await?;
    // The endpoint for agents gets a new password here; without one the agents can still be set up again.
    let created = if imported.agents.targets.is_empty() { None } else { create_connection(secrets).await.ok() };
    let mut summary = SettingsImportSummary::default();
    let connection = created.clone();
    let saved = updater
        .update_everything(|c| {
            summary = merge(c, imported);
            if !c.agents.targets.is_empty() {
                c.agents.connection = c.agents.connection.take().or(connection);
            }
        })
        .await;
    if let Some(created) = &created {
        let current = saved.as_ref().ok().and_then(|c| c.agents.connection.as_ref());
        if current != Some(created) {
            delete_connection(secrets, created, current).await;
        }
    }
    saved?;
    let (accounts, rules, agents) = (summary.accounts.len(), summary.rules, summary.agents);
    tracing::info!(accounts, rules, agents, "Settings imported");
    Ok((summary, copy))
}

/// `after` are the settings after the import.
fn question(summary: &SettingsImportSummary, after: &AppConfiguration) -> String {
    let numbers = [summary.accounts.len(), summary.accounts_kept, summary.rules, summary.rules_kept, summary.agents];
    let numbers = numbers.map(|n| n.to_string());
    let mut text = trf("SettingsTransfer_ImportMessage", &numbers.each_ref().map(String::as_str));
    // The server first, so that a forged one is noticed before a password is entered for it. All are shown.
    let added = after.accounts.iter().filter(|a| summary.accounts.contains(&a.id));
    let host = |a: &AccountSettings| a.server.as_ref().map(|s| format!("{}: ", s.host)).unwrap_or_default();
    let added: Vec<_> = added.map(|a| format!("• {}{} ({})", host(a), a.login_name(), a.display_name)).collect();
    if !added.is_empty() {
        text.push_str(&format!("\n\n{}:\n{}", tr("Accounts_Title"), added.join("\n")));
    }
    if summary.accounts_refused > 0 {
        text.push_str("\n\n");
        text.push_str(&trf("SettingsTransfer_AccountsRefused", &[&summary.accounts_refused.to_string()]));
    }
    if summary.safety_kept {
        text.push_str("\n\n");
        text.push_str(tr("SettingsTransfer_SafetyKept"));
    }
    let notices = summary.rule_notices.iter().take(MAX_NOTICES).map(|n| format!("• {}", rules_text::transfer_notice(n)));
    let notices: Vec<_> = notices.collect();
    if !notices.is_empty() {
        text.push_str("\n\n");
        text.push_str(&notices.join("\n"));
        if summary.rule_notices.len() > MAX_NOTICES {
            text.push_str("\n…");
        }
    }
    text
}

fn result(summary: &SettingsImportSummary, copy: Option<PathBuf>) -> String {
    let mut parts = vec![tr("SettingsTransfer_Imported").to_owned()];
    if let Some(copy) = copy {
        parts.push(trf("SettingsTransfer_Copy", &[&copy.display().to_string()]));
    }
    if summary.agents > 0 {
        parts.push(tr("SettingsTransfer_NextAgents").to_owned());
    }
    if !summary.accounts.is_empty() {
        parts.push(tr("SettingsTransfer_NextAccounts").to_owned());
    }
    parts.join("\n\n")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        strings::{Language, test_language},
    };
    use mailmonitor_core::{accounts::AccountId, agents::AgentTarget, configuration::ConfigurationStore as _};
    use mailmonitor_security::secrets::InMemorySecretStore;
    use uuid::Uuid;

    fn imported() -> AppConfiguration {
        let id = AccountId::parse("3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b").unwrap();
        let account = AccountSettings { id, ..imap_account() };
        let mut configuration = AppConfiguration { accounts: vec![account], ..Default::default() };
        configuration.general.compact_mode = false;
        configuration.agents.targets = vec![AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "chatgpt-dot".into() }];
        configuration
    }

    #[tokio::test]
    async fn an_import_is_saved_with_a_copy_and_a_new_password_for_agents() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let store = &fixture.infrastructure.configuration;
        store.save(&AppConfiguration::default()).await.unwrap();
        let updater = ConfigurationUpdater::new(store.clone(), fixture.gate.clone());
        let secrets = InMemorySecretStore::new();

        let (summary, copy) = apply(&updater, store, &secrets, chrono::Utc::now(), imported()).await.unwrap();
        let saved = store.load().await.unwrap();
        let connection = saved.agents.connection.clone().unwrap();
        assert!(secrets.read(&connection.password).await.unwrap().is_some() && connection.tunnel.is_none());
        assert!(!saved.general.compact_mode && !saved.agents.enabled);
        assert_eq!((summary.accounts.len(), summary.agents), (1, 1));
        assert!(copy.as_ref().unwrap().exists());
        let text = result(&summary, copy);
        assert!(text.contains("before-import") && text.contains("OpenAI key") && text.contains("password of every"));

        // Again: nothing is added and the password for agents stays.
        let (summary, _) = apply(&updater, store, &secrets, chrono::Utc::now(), imported()).await.unwrap();
        let again = store.load().await.unwrap();
        assert_eq!((summary.accounts.len(), again.accounts.len()), (0, 1));
        assert_eq!(again.agents.connection, Some(connection));
    }

    #[tokio::test]
    async fn without_the_secret_store_the_rest_is_imported() {
        let fixture = Fixture::new();
        let store = &fixture.infrastructure.configuration;
        let updater = ConfigurationUpdater::new(store.clone(), fixture.gate.clone());
        fixture.secrets.fail_create.store(true, std::sync::atomic::Ordering::Relaxed);
        let (summary, copy) = apply(&updater, store, &*fixture.secrets, chrono::Utc::now(), imported()).await.unwrap();
        assert_eq!((summary.accounts.len(), copy), (1, None));
        assert_eq!(store.load().await.unwrap().agents.connection, None);
    }

    #[test]
    fn the_question_says_what_will_change() {
        let _language = test_language(Language::English);
        let mut current = AppConfiguration::default();
        let mut file = imported();
        file.general.confirm_permanent_delete = false;
        let summary = merge(&mut current, file);
        let text = question(&summary, &current);
        assert!(text.contains("• imap.example.com: user (Personal)"), "{text}");
        assert!(text.contains("add accounts: 1") && text.contains("add agents: 1") && text.contains("less safe"), "{text}");
        let same = question(&merge(&mut current.clone(), current.clone()), &current);
        assert!(same.contains("add accounts: 0 (already here and left unchanged: 1)") && !same.contains("less safe"), "{same}");
    }

    #[tokio::test]
    async fn unusable_files_are_explained() {
        let fixture = Fixture::new();
        let path = fixture.infrastructure.configuration.file().with_file_name("import.json");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        assert_eq!(read(path.clone()).await.unwrap_err(), "SettingsTransfer_ImportFailed");
        std::fs::write(&path, "{}").unwrap();
        assert_eq!(read(path.clone()).await.unwrap_err(), "SettingsTransfer_NotAnExport");
        std::fs::write(&path, vec![b' '; MAX_IMPORT_BYTES + 1]).unwrap();
        assert_eq!(read(path).await.unwrap_err(), "SettingsTransfer_TooLarge");
    }
}
