//! Read-only access to PopMan's registry data of the current user.
use super::settings::PopManKey;
use mailmonitor_core::import::ImportNotice;

/// Carries the system error code only.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
#[error("The registry could not be read (error {0:#x}).")]
pub struct RegistryError(pub i32);

/// Blocking.
pub trait PopManRegistry: Send + Sync {
    /// False on systems without a registry.
    fn is_supported(&self) -> bool;
    fn settings_key_exists(&self) -> Result<bool, RegistryError>;
    /// The tree of `HKCU\Software\PopMan`, or `None` when the key does not exist.
    fn read_settings(&self, notices: &mut Vec<ImportNotice>) -> Result<Option<PopManKey>, RegistryError>;
    /// The `PopMan` value of the current user's `Run` key.
    fn read_auto_start_command(&self) -> Result<Option<String>, RegistryError>;
}

pub struct SystemPopManRegistry;

#[cfg(windows)]
mod system {
    use super::super::{super::limits, settings::PopManData};
    use super::*;
    use mailmonitor_core::import::ImportNoticeCode;
    use windows::Win32::Foundation::ERROR_FILE_NOT_FOUND;
    use windows_registry::{CURRENT_USER, Key, Type};

    const SETTINGS_KEY_PATH: &str = r"Software\PopMan";
    const RUN_KEY_PATH: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
    /// PopMan reads strings into a buffer of 300 characters and treats longer ones as absent.
    const POP_MAN_STRING_LIMIT: usize = 299;

    fn open(path: &str) -> Result<Option<Key>, RegistryError> {
        optional(CURRENT_USER.open(path))
    }
    fn optional<T>(result: windows_registry::Result<T>) -> Result<Option<T>, RegistryError> {
        match result {
            Ok(value) => Ok(Some(value)),
            Err(error) if error.code() == ERROR_FILE_NOT_FOUND.to_hresult() => Ok(None),
            Err(error) => Err(RegistryError(error.code().0)),
        }
    }

    impl PopManRegistry for SystemPopManRegistry {
        fn is_supported(&self) -> bool {
            true
        }
        fn settings_key_exists(&self) -> Result<bool, RegistryError> {
            Ok(open(SETTINGS_KEY_PATH)?.is_some())
        }
        fn read_settings(&self, notices: &mut Vec<ImportNotice>) -> Result<Option<PopManKey>, RegistryError> {
            let Some(key) = open(SETTINGS_KEY_PATH)? else {
                return Ok(None);
            };
            let mut root = PopManKey::default();
            let mut copy = Copy { notices, remaining: limits::MAX_SETTINGS_KEYS };
            copy.run(&key, &mut root, 1).map_err(|e| RegistryError(e.code().0))?;
            Ok(Some(root))
        }
        fn read_auto_start_command(&self) -> Result<Option<String>, RegistryError> {
            let Some(key) = open(RUN_KEY_PATH)? else {
                return Ok(None);
            };
            let value = optional(key.get_value("PopMan"))?.filter(|v| v.ty() == Type::String);
            Ok(value.and_then(|v| v.try_into().ok()))
        }
    }

    struct Copy<'a> {
        notices: &'a mut Vec<ImportNotice>,
        remaining: usize,
    }
    impl Copy<'_> {
        fn limit(&mut self, argument: &str) {
            self.notices.push(ImportNotice::warning(ImportNoticeCode::SourceLimitExceeded).arg(argument));
        }

        /// False when the value limit is reached.
        fn run(&mut self, source: &Key, target: &mut PopManKey, depth: usize) -> windows_registry::Result<bool> {
            for (name, value) in source.values()?.take(limits::MAX_REGISTRY_VALUES_PER_KEY) {
                if self.remaining == 0 {
                    self.limit("values");
                    return Ok(false);
                }
                self.remaining -= 1;
                let data = match value.ty() {
                    Type::String => {
                        let text = String::try_from(value).unwrap_or_default();
                        let length = text.encode_utf16().count();
                        if length > limits::MAX_REGISTRY_STRING_CHARS {
                            self.limit(&name);
                            continue;
                        }
                        if length > POP_MAN_STRING_LIMIT {
                            let notice = ImportNotice::warning(ImportNoticeCode::SourceValueIgnoredByPopMan);
                            self.notices.push(notice.arg(&name));
                        }
                        PopManData::Text(text)
                    }
                    Type::U32 => PopManData::Dword(value.try_into().unwrap_or_default()),
                    _ => {
                        self.notices.push(ImportNotice::info(ImportNoticeCode::SourceUnsupportedValueType).arg(&name));
                        PopManData::UnsupportedType
                    }
                };
                target.set_value(&name, data);
            }
            let mut children = source.keys()?;
            if depth >= limits::MAX_REGISTRY_DEPTH {
                if children.next().is_some() {
                    self.limit("depth");
                }
                return Ok(true);
            }
            for name in children {
                // A key may disappear or be protected.
                if let Ok(child) = source.open(&name)
                    && !self.run(&child, target.add_child(&name), depth + 1)?
                {
                    return Ok(false);
                }
            }
            Ok(true)
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn copies_strings_and_numbers_and_reports_other_types() {
            // A key with a unique name that only this test uses; never PopMan's own key.
            let path = format!(r"Software\MailMonitor-Test-{}", uuid::Uuid::new_v4().simple());
            let key = CURRENT_USER.create(&path).unwrap();
            let account = key.create(r"Accounts\Acc1").unwrap();
            account.set_string("Name", "Žofie").unwrap();
            account.set_u32("Port", 995).unwrap();
            account.set_bytes("Blob", Type::Bytes, &[1, 2, 3]).unwrap();
            account.set_string("Long", "x".repeat(300)).unwrap();
            let mut notices = vec![];
            let mut root = PopManKey::default();
            let result = Copy { notices: &mut notices, remaining: 100 }.run(&key, &mut root, 1);
            let mut limited = vec![];
            let stopped = Copy { notices: &mut limited, remaining: 2 }.run(&key, &mut PopManKey::default(), 1);
            CURRENT_USER.remove_tree(&path).unwrap();

            assert!(result.unwrap());
            let copied = root.find(r"accounts\acc1").unwrap();
            let value = |name: &str| copied.values.iter().find(|(n, _)| n == name).map(|(_, v)| v.clone());
            assert_eq!(value("Name"), Some(PopManData::Text("Žofie".into())));
            assert_eq!(value("Port"), Some(PopManData::Dword(995)));
            assert_eq!(value("Blob"), Some(PopManData::UnsupportedType));
            let codes: Vec<_> = notices.iter().map(|n| (n.code, n.argument.as_deref())).collect();
            assert!(codes.contains(&(ImportNoticeCode::SourceUnsupportedValueType, Some("Blob"))));
            assert!(codes.contains(&(ImportNoticeCode::SourceValueIgnoredByPopMan, Some("Long"))));
            assert!(!stopped.unwrap());
            assert!(limited.iter().any(|n| n.code == ImportNoticeCode::SourceLimitExceeded));
        }
    }
}

#[cfg(not(windows))]
impl PopManRegistry for SystemPopManRegistry {
    fn is_supported(&self) -> bool {
        false
    }
    fn settings_key_exists(&self) -> Result<bool, RegistryError> {
        Ok(false)
    }
    fn read_settings(&self, _: &mut Vec<ImportNotice>) -> Result<Option<PopManKey>, RegistryError> {
        Ok(None)
    }
    fn read_auto_start_command(&self) -> Result<Option<String>, RegistryError> {
        Ok(None)
    }
}
