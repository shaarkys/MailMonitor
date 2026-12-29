//! Reader for PopMan 1.3.18 (docs/migration/popman.md). Opens only `PopMan.ini` or the registry key, the rules file and the
//! two sender lists; never the mail cache or logs. Of passwords only the presence is recorded.
mod mapper;
pub mod registry;
pub mod rule_mapper;
pub mod rules_parser;
pub mod settings;

use super::{
    ImportAccountBuilder, ImportEnvironment, ImportFileSystem, blocking, check, fingerprint, limits,
    text::{has_parent_segment, is_unc, path_segments, strip_suffix_ignore_case},
};
use async_trait::async_trait;
use mailmonitor_core::{
    CancellationToken,
    accounts::AccountSettings,
    import::*,
    rules::transfer::{PopManRuleConversion, RuleTextConverter},
};
use mapper::PopManGlobals;
use registry::{PopManRegistry, RegistryError};
use rule_mapper::{AccountNames, ListEntry};
use settings::{PopManData, PopManKey, PopManSettings};
use std::{
    path::{Path, PathBuf},
    sync::Arc,
};

const INI_FILE_NAME: &str = "PopMan.ini";
const DATA_FOLDER_NAME: &str = "Data";
const BLACK_LIST_FILE_NAME: &str = "BlackList.dat";
const WHITE_LIST_FILE_NAME: &str = "WhiteList.dat";

pub struct PopManImportSource {
    reader: Arc<Reader>,
}
impl PopManImportSource {
    pub fn new(
        files: Arc<dyn ImportFileSystem>,
        environment: Arc<dyn ImportEnvironment>,
        registry: Arc<dyn PopManRegistry>,
        builder: ImportAccountBuilder,
    ) -> Self {
        Self { reader: Arc::new(Reader { files, environment, registry, builder }) }
    }
}

#[async_trait]
impl ImportSource for PopManImportSource {
    fn kind(&self) -> ImportSourceKind {
        ImportSourceKind::PopMan
    }
    async fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError> {
        let reader = self.reader.clone();
        blocking(cancel, move |_| Ok(reader.discover())).await
    }
    async fn read(
        &self,
        location: &ImportSourceLocation,
        options: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportSourceReadResult, ImportError> {
        let (reader, location, options) = (self.reader.clone(), location.clone(), options.clone());
        blocking(cancel, move |cancel| reader.read(&location, &options, cancel)).await
    }
}

struct Reader {
    files: Arc<dyn ImportFileSystem>,
    environment: Arc<dyn ImportEnvironment>,
    registry: Arc<dyn PopManRegistry>,
    builder: ImportAccountBuilder,
}

fn missing(message: &'static str) -> ImportError {
    ImportError::source(ImportNoticeCode::SourceFileMissing, message)
}
fn absolute(path: &Path) -> Result<PathBuf, ImportError> {
    std::path::absolute(path).map_err(|_| missing("The path is invalid."))
}

impl Reader {
    fn installed_data_folder(&self) -> Option<PathBuf> {
        self.environment.roaming_app_data_directory().map(|d| d.join("PopMan"))
    }

    fn discover(&self) -> ImportDiscoveryResult {
        let mut result = ImportDiscoveryResult::default();
        if let Err(error) = self.discover_into(&mut result.candidates) {
            tracing::warn!(code = error.0, "PopMan discovery could not read the registry");
            result.notices.push(ImportNotice::warning(ImportNoticeCode::SourceFileUnreadable).arg("registry"));
        }
        result
    }

    fn discover_into(&self, candidates: &mut Vec<ImportSourceLocation>) -> Result<(), RegistryError> {
        let running = self.environment.is_pop_man_running();
        let mut add = |kind, path, data_folder| {
            let mut location = ImportSourceLocation::new(ImportSourceKind::PopMan, kind, path);
            location.data_folder = data_folder;
            if running {
                location.notices.push(ImportNotice::warning(ImportNoticeCode::SourceAppMayBeRunning));
            }
            candidates.push(location);
        };
        let data_folder = self.installed_data_folder().filter(|f| self.files.directory_exists(f));
        if self.registry.is_supported() && self.registry.settings_key_exists()? {
            add(ImportLocationKind::PopManRegistry, None, data_folder);
        } else if data_folder.is_some() {
            add(ImportLocationKind::PopManDataFolder, data_folder, None);
        }
        let command = self.registry.read_auto_start_command()?;
        let ini = command.as_deref().and_then(portable_folder).map(|folder| folder.join(INI_FILE_NAME));
        if let Some(ini) = ini.filter(|p| self.files.file_exists(p)) {
            add(ImportLocationKind::PopManIniFile, Some(ini), None);
        }
        Ok(())
    }

    fn read(
        &self,
        location: &ImportSourceLocation,
        options: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportSourceReadResult, ImportError> {
        let unsupported_kind =
            ImportError::source(ImportNoticeCode::SourceFileUnreadable, "The location does not belong to PopMan.");
        if location.source != ImportSourceKind::PopMan {
            return Err(unsupported_kind);
        }
        let mut result = ImportSourceReadResult::default();
        if self.environment.is_pop_man_running() {
            result.notices.push(ImportNotice::warning(ImportNoticeCode::SourceAppMayBeRunning));
        }
        let path = location.path.clone().filter(|p| !p.as_os_str().is_empty()).ok_or(missing("No path was given."));
        let (settings, data_folder) = match location.kind {
            ImportLocationKind::PopManIniFile => self.read_portable(&path?, options, &mut result)?,
            ImportLocationKind::PopManProgramFolder => self.read_portable(&path?.join(INI_FILE_NAME), options, &mut result)?,
            ImportLocationKind::PopManRegistry => {
                let unreadable = |_| ImportError::source(ImportNoticeCode::SourceFileUnreadable, "The registry cannot be read.");
                let root = self.registry.read_settings(&mut result.notices).map_err(unreadable)?;
                let root = root.ok_or(missing("The PopMan registry key does not exist."))?;
                let mut dump = String::new();
                dump_registry(&root, "", &mut dump);
                result.fingerprints.push(fingerprint("registry", dump.as_bytes()));
                let settings = PopManSettings { root, value_names_case_sensitive: false };
                (Some(settings), location.data_folder.clone().or_else(|| self.installed_data_folder()))
            }
            ImportLocationKind::PopManDataFolder => (None, Some(path?)),
            ImportLocationKind::ThunderbirdProfile => return Err(unsupported_kind),
        };

        let mut globals = PopManGlobals::default();
        if let Some(settings) = &settings {
            let (general, mapped) = mapper::map_general(settings, &mut result.notices);
            globals = mapped;
            result.general_settings = Some(general);
            for account in mapper::map_accounts(settings, &globals, &mut result.notices, &mut result.unsupported) {
                match self.builder.build(account) {
                    Ok(draft) => result.accounts.push(draft),
                    Err(item) => result.unsupported.push(item),
                }
            }
            if result.accounts.is_empty() {
                result.notices.push(ImportNotice::info(ImportNoticeCode::SourceNoAccounts));
            }
            result.notices.push(ImportNotice::info(ImportNoticeCode::SourcePasswordsNotImported));
        }
        if let Some(folder) = data_folder.filter(|f| self.files.directory_exists(f)) {
            self.read_data_files(&folder, &globals, options, &mut result, cancel)?;
        }
        tracing::info!(
            accounts = result.accounts.len(),
            rules = result.rules.len(),
            unsupported = result.unsupported.len(),
            "PopMan import read"
        );
        if result.notices.len() > limits::MAX_NOTICES {
            result.notices.truncate(limits::MAX_NOTICES);
            result.notices.push(ImportNotice::warning(ImportNoticeCode::SourceLimitExceeded).arg("notices"));
        }
        Ok(result)
    }

    /// The settings of the INI file and the data folder next to it.
    fn read_portable(
        &self,
        ini: &Path,
        options: &ImportReadOptions,
        result: &mut ImportSourceReadResult,
    ) -> Result<(Option<PopManSettings>, Option<PathBuf>), ImportError> {
        if !self.files.file_exists(ini) {
            return Err(missing("PopMan.ini was not found."));
        }
        let data_folder = absolute(ini)?.parent().map(|p| p.join(DATA_FOLDER_NAME));
        let bytes = self.files.read(ini, limits::MAX_INI_BYTES)?;
        result.fingerprints.push(fingerprint(INI_FILE_NAME, &bytes));
        if bytes.is_empty() {
            // PopMan has not copied the registry into the file yet.
            let in_registry = self.registry.is_supported() && self.registry.settings_key_exists().unwrap_or(false);
            let notice = ImportNotice::warning(ImportNoticeCode::SourceEmptyIniUseRegistry);
            result.notices.push(notice.maybe_arg(in_registry.then(|| "registry".into())));
            let root = PopManKey::default();
            return Ok((Some(PopManSettings { root, value_names_case_sensitive: true }), data_folder));
        }
        if bytes.contains(&0) {
            return Err(ImportError::source(ImportNoticeCode::SourceBinaryContent, "PopMan.ini is not a text file."));
        }
        let decoded = settings::decode_ansi_file(&bytes, options.code_page_override)?;
        result.notices.push(decoded.notice);
        result.encoding_name = Some(decoded.encoding_name.into());
        Ok((Some(settings::parse_ini(&decoded.text, &mut result.notices)), data_folder))
    }

    /// The white list comes first, because Protect affects only the rules after it.
    fn read_data_files(
        &self,
        folder: &Path,
        globals: &PopManGlobals,
        options: &ImportReadOptions,
        result: &mut ImportSourceReadResult,
        cancel: &CancellationToken,
    ) -> Result<(), ImportError> {
        check(cancel)?;
        let white_list = self.read_list(folder, WHITE_LIST_FILE_NAME, options, result)?;
        result.rules.extend(rule_mapper::map_white_list(&white_list));

        check(cancel)?;
        match resolve_rules_file(folder, &globals.rules_file_name) {
            None => result.notices.push(ImportNotice::warning(ImportNoticeCode::SourceRulesFileNameRejected)),
            Some(path) if self.files.file_exists(&path) => {
                let bytes = self.files.read(&path, limits::MAX_RULES_BYTES)?;
                result.fingerprints.push(fingerprint("rules", &bytes));
                if bytes.contains(&0) {
                    result.notices.push(ImportNotice::error(ImportNoticeCode::SourceBinaryContent).arg("rules"));
                } else {
                    let mut names = AccountNames::default();
                    result.accounts.iter().for_each(|a| names.add(&a.source_name, a.settings.id));
                    let document = rules_parser::parse(&settings::decode_rules_file(&bytes));
                    let mapped = rule_mapper::map_rules(&document, &names);
                    result.rules.extend(mapped.rules);
                    result.unsupported.extend(mapped.unsupported);
                    result.notices.extend(mapped.notices);
                }
            }
            Some(_) => {}
        }

        check(cancel)?;
        let black_list = self.read_list(folder, BLACK_LIST_FILE_NAME, options, result)?;
        result.rules.extend(rule_mapper::map_black_list(&black_list, globals.black_list_marks_only));
        Ok(())
    }

    fn read_list(
        &self,
        folder: &Path,
        file_name: &str,
        options: &ImportReadOptions,
        result: &mut ImportSourceReadResult,
    ) -> Result<Vec<ListEntry>, ImportError> {
        let path = folder.join(file_name);
        if !self.files.file_exists(&path) {
            return Ok(vec![]);
        }
        let bytes = self.files.read(&path, limits::MAX_ADDRESS_LIST_BYTES)?;
        result.fingerprints.push(fingerprint(file_name, &bytes));
        if bytes.contains(&0) {
            result.notices.push(ImportNotice::error(ImportNoticeCode::SourceBinaryContent).arg(file_name));
            return Ok(vec![]);
        }
        let text = settings::decode_ansi_file(&bytes, options.code_page_override)?.text;
        Ok(rule_mapper::parse_sender_list(&text, file_name, &mut result.unsupported, &mut result.notices))
    }
}

/// Canonical dump for the fingerprint; secrets contribute only their presence.
fn dump_registry(key: &PopManKey, path: &str, dump: &mut String) {
    dump.push_str(&format!("[{path}]\n"));
    for (name, value) in &key.values {
        let is_secret = name.eq_ignore_ascii_case("Pass") || name.eq_ignore_ascii_case("CurrPd");
        let value = match value {
            PopManData::Text(text) if is_secret && text.is_empty() => "<empty>",
            PopManData::Text(text) if !is_secret => text,
            PopManData::Dword(number) if !is_secret => &number.to_string(),
            PopManData::UnsupportedType => "<unsupported>",
            _ => "<set>",
        };
        dump.push_str(&format!("{name}={value}\n"));
    }
    for child in &key.children {
        dump_registry(child, &format!("{path}\\{}", child.name), dump);
    }
}

/// The program folder from the auto-start command, which PopMan writes unquoted as `<folder>\PopMan.exe -minimize`.
fn portable_folder(command: &str) -> Option<PathBuf> {
    if command.chars().count() > 1024 {
        return None;
    }
    let text = command.trim();
    let text = strip_suffix_ignore_case(text, " -minimize").unwrap_or(text).trim_end();
    let text = match text.strip_prefix('"') {
        Some(quoted) => quoted.split_once('"')?.0,
        None => text,
    };
    let folder = strip_suffix_ignore_case(text, "\\PopMan.exe").or_else(|| strip_suffix_ignore_case(text, "/PopMan.exe"))?;
    let is_local = Path::new(folder).is_absolute() && !has_parent_segment(folder) && !is_unc(folder);
    is_local.then(|| folder.into())
}

/// The rules file inside the data folder, or `None` when the name leaves the folder or names a file that must not be read.
/// Windows drops trailing dots and spaces and resolves 8.3 short names, so such names are refused.
fn resolve_rules_file(data_folder: &Path, file_name: &str) -> Option<PathBuf> {
    let name = file_name.trim();
    let is_forbidden_char = |c: char| c.is_control() || matches!(c, ':' | '*' | '?' | '"' | '<' | '>' | '|' | '~');
    if name.chars().count() > 260 || name.contains(is_forbidden_char) {
        return None;
    }
    let segments: Vec<_> = path_segments(name).collect();
    // An empty segment also covers the empty name, absolute and UNC paths; the dot also covers "..".
    if segments.iter().any(|s| s.is_empty() || s.ends_with(['.', ' '])) {
        return None;
    }
    let file = segments.last()?;
    let forbidden = ["MailCache.dat", BLACK_LIST_FILE_NAME, WHITE_LIST_FILE_NAME, INI_FILE_NAME];
    if forbidden.iter().any(|f| f.eq_ignore_ascii_case(file)) || strip_suffix_ignore_case(file, ".log").is_some() {
        return None;
    }
    let root = std::path::absolute(data_folder).ok()?;
    let path = std::path::absolute(segments.iter().fold(root.clone(), |path, segment| path.join(segment))).ok()?;
    // Fails for device names such as "NUL", which Windows resolves elsewhere.
    (path.starts_with(&root) && path != root).then_some(path)
}

/// Longest rule text accepted by [`PopManRuleTextConverter`], in bytes.
pub const MAX_RULE_TEXT_LENGTH: usize = limits::MAX_RULES_BYTES as usize;

/// Converts pasted rules with the parser and safety defaults of the import.
pub struct PopManRuleTextConverter;
impl RuleTextConverter for PopManRuleTextConverter {
    fn convert_popman_rules(&self, text: &str, accounts: &[AccountSettings]) -> PopManRuleConversion {
        if text.len() > MAX_RULE_TEXT_LENGTH {
            let notice = ImportNotice::error(ImportNoticeCode::SourceFileTooLarge).arg("rules");
            return PopManRuleConversion { rules: vec![], unsupported: vec![], notices: vec![notice] };
        }
        let mut names = AccountNames::default();
        accounts.iter().for_each(|a| names.add(a.display_name.trim(), a.id));
        let mapped = rule_mapper::map_rules(&rules_parser::parse(text), &names);
        PopManRuleConversion { rules: mapped.rules, unsupported: mapped.unsupported, notices: mapped.notices }
    }
}

#[cfg(test)]
pub mod tests;
