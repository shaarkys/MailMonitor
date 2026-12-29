use super::{
    AccountCleanupError, AccountCleanupStep, AccountValidationError, AccountValidationFailure, connection_policy, validator,
};
use crate::{
    configuration::ConfigurationWriteGate,
    error::{ApplicationError, ApplicationResult},
    internal::{catch_panic, check},
    providers::MailProviderRegistry,
    sync::AccountSyncGate,
};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, AuthenticationKind},
    authentication::AccessTokenProvider,
    configuration::{AppConfiguration, ConfigurationStore},
    secrets::{SecretReference, SecretStore},
    storage::MailboxCache,
};
use std::sync::Arc;
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

const COPY_SUFFIX: &str = " (copy)";

/// Account lifecycle on top of the configuration store, the secret store and the cache. Let the returned futures run to
/// completion: to stop early, cancel the token instead of dropping them.
pub struct AccountService {
    configuration_store: Arc<dyn ConfigurationStore>,
    secret_store: Arc<dyn SecretStore>,
    cache: Arc<dyn MailboxCache>,
    providers: Arc<MailProviderRegistry>,
    token_provider: Option<Arc<dyn AccessTokenProvider>>,
    write_gate: Arc<ConfigurationWriteGate>,
    sync_gate: Arc<AccountSyncGate>,
    changed: broadcast::Sender<()>,
}

impl AccountService {
    /// `write_gate` and `sync_gate` must be the instances the other components use.
    pub fn new(
        configuration_store: Arc<dyn ConfigurationStore>,
        secret_store: Arc<dyn SecretStore>,
        cache: Arc<dyn MailboxCache>,
        providers: Arc<MailProviderRegistry>,
        token_provider: Option<Arc<dyn AccessTokenProvider>>,
        write_gate: Arc<ConfigurationWriteGate>,
        sync_gate: Arc<AccountSyncGate>,
    ) -> Self {
        let changed = broadcast::channel(16).0;
        Self { configuration_store, secret_store, cache, providers, token_provider, write_gate, sync_gate, changed }
    }

    /// Signals every added, changed or removed account. A lagged receiver only has to reload once.
    pub fn subscribe_accounts_changed(&self) -> broadcast::Receiver<()> {
        self.changed.subscribe()
    }

    /// Announces a change of the accounts that was written elsewhere under the shared write gate (import).
    pub fn notify_accounts_changed_externally(&self) {
        self.raise_accounts_changed();
    }

    /// The accounts in display order.
    pub async fn get_accounts(&self) -> ApplicationResult<Vec<AccountSettings>> {
        let mut accounts = self.configuration_store.load().await?.accounts;
        accounts.sort_by_key(|a| a.sort_order);
        Ok(accounts)
    }

    /// Validates and saves a new account at the end of the list; an empty id is replaced by a new one.
    pub async fn add(&self, mut account: AccountSettings, cancel: &CancellationToken) -> ApplicationResult<AccountSettings> {
        {
            let _guard = self.write_gate.wait(cancel).await?;
            let mut configuration = self.configuration_store.load().await?;
            if account.id.is_empty() {
                account.id = AccountId::new_random();
            }
            if configuration.accounts.iter().any(|a| a.id == account.id) {
                return Err(refused(AccountValidationError::DuplicateAccountId));
            }
            account.sort_order = configuration.accounts.iter().map(|a| a.sort_order).max().map_or(0, |m| m.saturating_add(1));
            validator::ensure_valid(&account)?;
            configuration.accounts.push(account.clone());
            self.save(&configuration, cancel).await?;
        }
        tracing::info!(account = %account.id, protocol = ?account.protocol, "account added");
        self.raise_accounts_changed();
        Ok(account)
    }

    /// Saves an edited account and keeps its stored password. Refused: another protocol, another host of a password
    /// account (use [`Self::update_with_password`]), another server of an OAuth account. When the host or login name
    /// changes, the cached mailbox is deleted and listed again.
    pub async fn update(&self, account: AccountSettings, cancel: &CancellationToken) -> ApplicationResult<AccountSettings> {
        self.update_core(account, None, cancel).await
    }

    /// Like [`Self::update`], and replaces the stored password in the same step: either both change or neither.
    pub async fn update_with_password(
        &self,
        account: AccountSettings,
        utf8_password: &[u8],
        cancel: &CancellationToken,
    ) -> ApplicationResult<AccountSettings> {
        if utf8_password.is_empty() {
            return Err(refused(AccountValidationError::PasswordEmpty));
        }
        self.update_core(account, Some(utf8_password), cancel).await
    }

    async fn update_core(
        &self,
        mut account: AccountSettings,
        new_password: Option<&[u8]>,
        cancel: &CancellationToken,
    ) -> ApplicationResult<AccountSettings> {
        validator::ensure_valid(&account)?;
        let uses_password = connection_policy::uses_password(&account);
        if new_password.is_some() && !uses_password {
            return Err(refused(AccountValidationError::PasswordNotApplicable));
        }

        let orphaned_secret = {
            let _guard = self.write_gate.wait(cancel).await?;
            let configuration = self.configuration_store.load().await?;
            let existing = find_required(&configuration, account.id)?.clone();
            ensure_change_allowed(&existing, &account, new_password.is_some())?;

            // The password reference is owned by this service. A new password always gets a new reference, stored before
            // anything else changes: until the configuration is saved the old settings keep using the old password, and
            // the new password can never be sent to the old server.
            let previous_secret = existing.authentication.password_reference.clone();
            let created_secret = match new_password {
                Some(password) => {
                    check(cancel)?;
                    Some(self.secret_store.create(password).await?)
                }
                None => None,
            };
            account.authentication.password_reference =
                if uses_password { created_secret.clone().or_else(|| previous_secret.clone()) } else { None };

            let mut mailbox_reset = false;
            let saved =
                self.save_update(configuration, &existing, &account, created_secret.is_some(), &mut mailbox_reset, cancel).await;
            if let Err(error) = saved {
                if let Some(secret) = &created_secret {
                    // Do not leave an unreferenced password in the vault.
                    self.delete_secret_after_failed_link(account.id, secret).await;
                }
                if mailbox_reset {
                    // The settings are unchanged but the cache is empty: the workers and the UI must notice.
                    self.raise_accounts_changed();
                }
                return Err(error);
            }
            if created_secret.is_some() || !uses_password { previous_secret } else { None }
        };

        tracing::info!(account = %account.id, "account updated");
        self.raise_accounts_changed();
        if let Some(secret) = orphaned_secret
            && let Err(error) = self.secret_store.delete(&secret).await
        {
            // The new configuration no longer references the old password, but it is still there.
            tracing::error!(account = %account.id, %error, "deleting the previous password failed");
            let steps = vec![AccountCleanupStep::DeletePreviousPassword];
            return Err(AccountCleanupError { account_id: account.id, steps }.into());
        }
        Ok(account)
    }

    async fn save_update(
        &self,
        mut configuration: AppConfiguration,
        existing: &AccountSettings,
        account: &AccountSettings,
        password_changed: bool,
        mailbox_reset: &mut bool,
        cancel: &CancellationToken,
    ) -> ApplicationResult<()> {
        for entry in configuration.accounts.iter_mut().filter(|a| a.id == account.id) {
            *entry = account.clone();
        }
        if !password_changed && !connection_policy::is_different_connection(existing, account) {
            return self.save(&configuration, cancel).await;
        }

        let different_mailbox = connection_policy::is_different_mailbox(existing, account);
        let mut block = self.sync_gate.block(account.id, different_mailbox, cancel).await?;
        if different_mailbox {
            // Deleted before the save: if anything fails or the process ends in between, the old mailbox is simply listed
            // again. The reverse order could leave old cursors and messages for the new one.
            check(cancel)?;
            block.mark_mailbox_reset();
            *mailbox_reset = true;
            self.cache.delete_account_data(account.id).await?;
            tracing::info!(account = %account.id, "host or login name changed: cached mailbox data deleted");
        }
        self.save(&configuration, cancel).await?;
        block.mark_connection_changed();
        Ok(())
    }

    /// Removes the account, its stored credentials and its cached data. [`ApplicationError::Cleanup`] means that the
    /// account is gone but something was left behind.
    pub async fn remove(&self, account_id: AccountId, cancel: &CancellationToken) -> ApplicationResult<()> {
        let mut steps = vec![];
        {
            let _guard = self.write_gate.wait(cancel).await?;
            let mut configuration = self.configuration_store.load().await?;
            let account = find_required(&configuration, account_id)?.clone();

            // The cleanup steps run to completion even when one of them fails, and are not cancelled half-way: a partially
            // removed account is worse than a slightly slower removal.
            if let Some(secret) = &account.authentication.password_reference
                && let Err(error) = self.secret_store.delete(secret).await
            {
                tracing::error!(account = %account_id, %error, "deleting the stored password failed");
                steps.push(AccountCleanupStep::DeleteStoredPassword);
            }
            if account.authentication.kind == AuthenticationKind::OAuth2
                && let Some(tokens) = &self.token_provider
            {
                match catch_panic(tokens.sign_out(&account, &CancellationToken::new())).await {
                    Some(Ok(())) => {}
                    failure => {
                        let kind = failure.and_then(Result::err).map(|e| e.kind);
                        tracing::error!(account = %account_id, ?kind, "signing out failed");
                        steps.push(AccountCleanupStep::SignOut);
                    }
                }
            }
            if let Err(error) = self.cache.delete_account_data(account_id).await {
                tracing::error!(account = %account_id, %error, "deleting cached data failed");
                steps.push(AccountCleanupStep::DeleteCachedData);
            }
            self.providers.release(account_id).await;

            configuration.accounts.retain(|a| a.id != account_id);
            self.configuration_store.save(&configuration).await?;
        }
        tracing::info!(account = %account_id, failed_steps = steps.len(), "account removed");
        self.raise_accounts_changed();
        if steps.is_empty() { Ok(()) } else { Err(AccountCleanupError { account_id, steps }.into()) }
    }

    /// Copies the settings under a new id directly after the original. Credentials are never copied, so a copy that needs
    /// them starts disabled.
    pub async fn duplicate(&self, account_id: AccountId, cancel: &CancellationToken) -> ApplicationResult<AccountSettings> {
        let copy = {
            let _guard = self.write_gate.wait(cancel).await?;
            let mut configuration = self.configuration_store.load().await?;
            let index = configuration
                .accounts
                .iter()
                .position(|a| a.id == account_id)
                .ok_or(ApplicationError::AccountNotFound(account_id))?;
            let mut copy = configuration.accounts[index].clone();
            let original_order = copy.sort_order;
            copy.id = AccountId::new_random();
            copy.display_name.push_str(COPY_SUFFIX);
            copy.authentication.password_reference = None;
            if let Some(oauth) = &mut copy.authentication.oauth {
                oauth.provider_account_id = None;
            }
            copy.is_enabled &= copy.authentication.kind == AuthenticationKind::None;
            copy.sort_order = original_order.saturating_add(1);
            for account in configuration.accounts.iter_mut().filter(|a| a.id != account_id && a.sort_order > original_order) {
                account.sort_order = account.sort_order.saturating_add(1);
            }
            configuration.accounts.insert(index + 1, copy.clone());
            self.save(&configuration, cancel).await?;
            copy
        };
        tracing::info!(account = %account_id, copy = %copy.id, "account duplicated without credentials");
        self.raise_accounts_changed();
        Ok(copy)
    }

    /// Starts or stops monitoring the account.
    pub async fn set_enabled(&self, account_id: AccountId, enabled: bool, cancel: &CancellationToken) -> ApplicationResult<()> {
        {
            let _guard = self.write_gate.wait(cancel).await?;
            let mut configuration = self.configuration_store.load().await?;
            if find_required(&configuration, account_id)?.is_enabled == enabled {
                return Ok(());
            }
            for account in configuration.accounts.iter_mut().filter(|a| a.id == account_id) {
                account.is_enabled = enabled;
            }
            self.save(&configuration, cancel).await?;
        }
        tracing::info!(account = %account_id, enabled, "account enabled state changed");
        self.raise_accounts_changed();
        Ok(())
    }

    /// Stores a password or app password in the secret store and links it to the account.
    pub async fn set_password(
        &self,
        account_id: AccountId,
        utf8_password: &[u8],
        cancel: &CancellationToken,
    ) -> ApplicationResult<AccountSettings> {
        if utf8_password.is_empty() {
            return Err(refused(AccountValidationError::PasswordEmpty));
        }
        let updated = {
            let _guard = self.write_gate.wait(cancel).await?;
            let mut configuration = self.configuration_store.load().await?;
            let mut account = find_required(&configuration, account_id)?.clone();
            if !connection_policy::uses_password(&account) {
                return Err(refused(AccountValidationError::PasswordNotApplicable));
            }
            check(cancel)?;
            if let Some(reference) = &account.authentication.password_reference {
                self.secret_store.update(reference, utf8_password).await?;
            } else {
                let created = self.secret_store.create(utf8_password).await?;
                account.authentication.password_reference = Some(created.clone());
                for entry in configuration.accounts.iter_mut().filter(|a| a.id == account_id) {
                    *entry = account.clone();
                }
                if let Err(error) = self.save(&configuration, cancel).await {
                    // Do not leave an unreferenced password in the vault.
                    self.delete_secret_after_failed_link(account_id, &created).await;
                    return Err(error);
                }
            }
            account
        };
        tracing::info!(account = %account_id, "password stored in the secret store");
        self.raise_accounts_changed();
        Ok(updated)
    }

    async fn save(&self, configuration: &AppConfiguration, cancel: &CancellationToken) -> ApplicationResult<()> {
        check(cancel)?;
        Ok(self.configuration_store.save(configuration).await?)
    }

    async fn delete_secret_after_failed_link(&self, account_id: AccountId, secret: &SecretReference) {
        if let Err(error) = self.secret_store.delete(secret).await {
            tracing::error!(account = %account_id, %error, "deleting an unused stored password failed");
        }
    }

    fn raise_accounts_changed(&self) {
        // An error only means that nobody listens.
        let _ = self.changed.send(());
    }
}

fn refused(code: AccountValidationError) -> ApplicationError {
    AccountValidationFailure::from(code).into()
}

fn find_required(configuration: &AppConfiguration, id: AccountId) -> ApplicationResult<&AccountSettings> {
    configuration.accounts.iter().find(|a| a.id == id).ok_or(ApplicationError::AccountNotFound(id))
}

/// Credentials stay with the server they belong to, whatever the caller (UI) checked before.
fn ensure_change_allowed(existing: &AccountSettings, edited: &AccountSettings, has_new_password: bool) -> ApplicationResult<()> {
    if existing.protocol != edited.protocol {
        return Err(refused(AccountValidationError::ProtocolChangeNotSupported));
    }
    if connection_policy::changes_oauth_server(existing, edited) {
        return Err(refused(AccountValidationError::OAuthServerChangeNotAllowed));
    }
    if !has_new_password && connection_policy::requires_new_password(existing, edited) {
        return Err(refused(AccountValidationError::PasswordRequiredForHostChange));
    }
    Ok(())
}
