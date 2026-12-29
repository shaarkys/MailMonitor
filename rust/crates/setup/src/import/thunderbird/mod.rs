//! Reader for Thunderbird (docs/migration/thunderbird.md). Discovery opens only `profiles.ini` and `installs.ini`, an
//! import only `prefs.js`; `logins.json`, `key4.db` and other profile files are never opened.
mod prefs;
mod profiles;
#[cfg(test)]
pub mod tests;

use super::{
    ImportAccountBuilder, ImportEnvironment, ImportFileSystem,
    account_builder::{ImportedServerAccount, clamp_poll_interval, default_port},
    blocking, check, fingerprint, limits,
    text::{clean, clean_name},
};
use async_trait::async_trait;
use mailmonitor_core::{
    CancellationToken,
    accounts::{MailProtocol, TransportSecurity},
    import::*,
};
use prefs::Prefs;
use std::{path::PathBuf, sync::Arc, time::Duration};

const PREFS_FILE_NAME: &str = "prefs.js";
const PROFILES_INI_FILE_NAME: &str = "profiles.ini";
const INSTALLS_INI_FILE_NAME: &str = "installs.ini";

pub struct ThunderbirdImportSource {
    reader: Arc<Reader>,
}
impl ThunderbirdImportSource {
    pub fn new(files: Arc<dyn ImportFileSystem>, environment: Arc<dyn ImportEnvironment>, builder: ImportAccountBuilder) -> Self {
        Self { reader: Arc::new(Reader { files, environment, builder }) }
    }
}

#[async_trait]
impl ImportSource for ThunderbirdImportSource {
    fn kind(&self) -> ImportSourceKind {
        ImportSourceKind::Thunderbird
    }
    async fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError> {
        let reader = self.reader.clone();
        blocking(cancel, move |cancel| match reader.discover(cancel) {
            Err(ImportError::Source { code, .. }) => {
                tracing::warn!(code = code.as_str(), "Thunderbird discovery could not read the profile list");
                let notices = vec![ImportNotice::warning(code).arg(PROFILES_INI_FILE_NAME)];
                Ok(ImportDiscoveryResult { candidates: vec![], notices })
            }
            result => result,
        })
        .await
    }
    async fn read(
        &self,
        location: &ImportSourceLocation,
        _: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportSourceReadResult, ImportError> {
        let is_profile = location.kind == ImportLocationKind::ThunderbirdProfile;
        let path = location.path.clone().filter(|p| is_profile && !p.as_os_str().is_empty());
        let error = "The location is not a Thunderbird profile.";
        let path = path.ok_or(ImportError::source(ImportNoticeCode::SourceFileUnreadable, error))?;
        let reader = self.reader.clone();
        blocking(cancel, move |_| reader.read(path)).await
    }
}

struct Reader {
    files: Arc<dyn ImportFileSystem>,
    environment: Arc<dyn ImportEnvironment>,
    builder: ImportAccountBuilder,
}

impl Reader {
    /// The folder of `profiles.ini` on this platform.
    fn profiles_root(&self) -> Option<PathBuf> {
        if self.environment.is_windows() {
            return self.environment.roaming_app_data_directory().map(|d| d.join("Thunderbird"));
        }
        let home = self.environment.home_directory()?;
        Some(if self.environment.is_macos() { home.join("Library").join("Thunderbird") } else { home.join(".thunderbird") })
    }

    fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError> {
        let mut result = ImportDiscoveryResult::default();
        let Some(root) = self.profiles_root() else {
            return Ok(result);
        };
        let read = |name| {
            check(cancel)?;
            let path = root.join(name);
            if !self.files.file_exists(&path) {
                return Ok(None);
            }
            let bytes = self.files.read(&path, limits::MAX_PROFILES_INI_BYTES)?;
            Ok(Some(profiles::parse_ini(&bytes)))
        };
        let Some(list) = read(PROFILES_INI_FILE_NAME)? else {
            return Ok(result);
        };
        let installs = read(INSTALLS_INI_FILE_NAME)?;
        for profile in profiles::resolve(&root, &list, installs.as_ref()) {
            if self.files.file_exists(&profile.folder.join(PREFS_FILE_NAME)) {
                let mut location = ImportSourceLocation::thunderbird_profile(profile.folder);
                location.label = clean(&profile.name, 100);
                location.is_default = profile.is_default;
                result.candidates.push(location);
            }
        }
        result.candidates.sort_by_key(|c| !c.is_default);
        Ok(result)
    }

    fn read(&self, profile: PathBuf) -> Result<ImportSourceReadResult, ImportError> {
        let path = profile.join(PREFS_FILE_NAME);
        if !self.files.file_exists(&path) {
            let message = "prefs.js was not found in the profile folder.";
            return Err(ImportError::source(ImportNoticeCode::SourceFileMissing, message));
        }
        let bytes = self.files.read(&path, limits::MAX_PREFS_BYTES)?;
        let text = std::str::from_utf8(&bytes)
            .map_err(|_| ImportError::source(ImportNoticeCode::SourceBinaryContent, "prefs.js is not valid UTF-8."))?;
        let prefs = prefs::parse(text.strip_prefix('\u{feff}').unwrap_or(text));

        let mut result = ImportSourceReadResult {
            encoding_name: Some("utf-8".into()),
            fingerprints: vec![fingerprint(PREFS_FILE_NAME, &bytes)],
            notices: vec![ImportNotice::info(ImportNoticeCode::SourcePasswordsNotImported)],
            ..Default::default()
        };
        if prefs.error_count > 0 {
            let notice = ImportNotice::warning(ImportNoticeCode::SourceParseErrors);
            result.notices.push(notice.arg(prefs.error_count.to_string()));
        }
        if prefs.truncated_at_limit {
            result.notices.push(ImportNotice::warning(ImportNoticeCode::SourceLimitExceeded).arg("prefs"));
        }
        for account in map_accounts(&prefs, &mut result.notices, &mut result.unsupported) {
            match self.builder.build(account) {
                Ok(draft) => result.accounts.push(draft),
                Err(item) => result.unsupported.push(item),
            }
        }
        if result.accounts.is_empty() {
            result.notices.push(ImportNotice::info(ImportNoticeCode::SourceNoAccounts));
        }
        tracing::info!(
            accounts = result.accounts.len(),
            unsupported = result.unsupported.len(),
            skipped_statements = prefs.error_count,
            "Thunderbird import read"
        );
        Ok(result)
    }
}

/// Keys such as "account1", "server2" and "id1".
fn is_pref_key(key: &str) -> bool {
    (1..=64).contains(&key.len()) && key.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
}
fn split_list(list: Option<&str>) -> impl Iterator<Item = &str> {
    list.unwrap_or_default().split(',').map(str::trim).filter(|k| !k.is_empty())
}

fn map_accounts(
    prefs: &Prefs,
    notices: &mut Vec<ImportNotice>,
    unsupported: &mut Vec<ImportUnsupportedItem>,
) -> Vec<ImportedServerAccount> {
    use ImportNoticeCode::*;
    let default_account = prefs.string("mail.accountmanager.defaultaccount");
    let mut seen = std::collections::HashSet::new();
    let mut keys: Vec<_> =
        split_list(prefs.string("mail.accountmanager.accounts")).filter(|key| is_pref_key(key) && seen.insert(*key)).collect();
    // The default account first, the others in Thunderbird's order.
    keys.sort_by_key(|key| Some(*key) != default_account);

    let mut result = vec![];
    let mut local_folders_reported = false;
    for account_key in keys {
        if result.len() >= limits::MAX_ACCOUNTS {
            notices.push(ImportNotice::warning(SourceLimitExceeded).arg("accounts"));
            break;
        }
        // Accounts without a server only send mail.
        let server_key = prefs.string(&format!("mail.account.{account_key}.server"));
        let Some(server_key) = server_key.filter(|key| is_pref_key(key)) else {
            continue;
        };
        let kind = prefs.string(&format!("mail.server.{server_key}.type"));
        let name = prefs.string(&format!("mail.server.{server_key}.name")).and_then(clean_name);
        let name = name.unwrap_or_else(|| server_key.to_owned());
        let protocol = match kind {
            Some("imap") => MailProtocol::Imap,
            Some("pop3") => MailProtocol::Pop3,
            Some("none") => {
                if !local_folders_reported {
                    notices.push(ImportNotice::info(AccountLocalFoldersSkipped));
                    local_folders_reported = true;
                }
                continue;
            }
            _ => {
                let reason = ImportNotice::error(AccountServerTypeUnsupported);
                unsupported.push(ImportUnsupportedItem {
                    category: ImportItemCategory::Account,
                    name,
                    reason: reason.maybe_arg(kind.and_then(|k| clean(k, 32))),
                });
                continue;
            }
        };
        let is_default = Some(account_key) == default_account;
        result.push(map_server(prefs, account_key, server_key, protocol, name, is_default));
    }
    result
}

fn map_server(
    prefs: &Prefs,
    account_key: &str,
    server_key: &str,
    protocol: MailProtocol,
    source_name: String,
    is_default: bool,
) -> ImportedServerAccount {
    use ImportNoticeCode::*;
    let key = |name: &str| format!("mail.server.{server_key}.{name}");
    let int = |name: &str| prefs.int(&key(name));
    let mut notices = vec![];
    let mut needs_review = false;

    let mut host = prefs.string(&key("hostname"));
    let mut host_port = None;
    // Thunderbird itself splits a "host:port" value with exactly one colon.
    if let Some((name, port)) = host.and_then(|h| h.split_once(':')).filter(|(_, port)| !port.contains(':')) {
        host = Some(name);
        host_port = Some(port).filter(|p| p.bytes().all(|b| b.is_ascii_digit())).and_then(|p| p.parse::<i32>().ok());
    }
    // 3 is SSL/TLS, 2 STARTTLS; plaintext (0), "STARTTLS if available" (1) and unknown values are upgraded.
    let socket_type = int("socketType").unwrap_or(0);
    let mut security = if socket_type == 3 { TransportSecurity::ImplicitTls } else { TransportSecurity::StartTlsRequired };
    let security_upgraded = !matches!(socket_type, 2 | 3);
    let port = int("port").or(host_port).filter(|p| *p != -1).unwrap_or_else(|| default_port(protocol, security));
    if security_upgraded && port == default_port(protocol, TransportSecurity::ImplicitTls) {
        security = TransportSecurity::ImplicitTls;
    }

    // 3 is the normal password, 4 the encrypted password, 10 OAuth 2.0.
    let auth_method = int("authMethod").unwrap_or(3);
    if !matches!(auth_method, 3 | 4 | 10) {
        notices.push(ImportNotice::warning(AccountAuthMethodUnsupported).arg(auth_method.to_string()));
        needs_review = true;
    }
    let identity = split_list(prefs.string(&format!("mail.account.{account_key}.identities"))).next();
    let identity = identity.filter(|key| is_pref_key(key));
    let email_address = identity.and_then(|id| prefs.string(&format!("mail.identity.{id}.useremail")));
    let minutes = u64::try_from(int("check_time").unwrap_or(10)).unwrap_or(0);
    let poll_interval = clamp_poll_interval(Duration::from_secs(minutes * 60), &mut notices);

    let is_set = |name: &str| prefs.bool(&key(name)) == Some(true);
    let deferred = prefs.string(&key("deferred_to_account")).is_some_and(|a| !a.is_empty());
    for (applies, code) in [
        (prefs.bool(&key("check_new_mail")) == Some(false), AccountAutoCheckDisabled),
        (protocol == MailProtocol::Imap && is_set("check_all_folders_for_new"), AccountAllFoldersCheckNotMapped),
        (protocol == MailProtocol::Pop3 && deferred, AccountDeferredToOtherAccount),
        (is_default, AccountIsDefault),
    ] {
        if applies {
            notices.push(ImportNotice::info(code));
        }
    }
    ImportedServerAccount {
        item_id: server_key.into(),
        source_name,
        protocol,
        host: host.map(Into::into),
        port: port.into(),
        security,
        security_upgraded,
        user_name: prefs.string(&key("userName")).map(Into::into),
        email_address: email_address.map(Into::into),
        is_enabled: true,
        poll_interval,
        color: None,
        monitored_folders: vec![],
        sound_name: None,
        source_uses_oauth: auth_method == 10,
        source_had_saved_password: None,
        notices,
        needs_review,
    }
}
