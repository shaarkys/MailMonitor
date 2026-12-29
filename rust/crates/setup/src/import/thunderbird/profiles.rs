//! `profiles.ini` and `installs.ini`: the profiles, their folders and which one is the default.
use super::super::{
    limits,
    text::{eq_ignore_case, fold, has_parent_segment, is_unc, path_segments},
};
use std::{
    collections::BTreeMap,
    path::{Component, Path, PathBuf},
};

#[derive(Debug, PartialEq, Eq)]
pub struct Profile {
    pub name: String,
    pub folder: PathBuf,
    pub is_default: bool,
}

#[derive(Default)]
pub struct Section {
    name: String,
    values: BTreeMap<String, String>,
}
impl Section {
    fn get(&self, key: &str) -> Option<&str> {
        self.values.get(&fold(key)).map(String::as_str)
    }
    fn has_prefix(&self, prefix: &str) -> bool {
        self.name.get(..prefix.len()).is_some_and(|start| start.eq_ignore_ascii_case(prefix))
    }
}
/// By name in upper case; sections with the same name are merged.
pub type Sections = BTreeMap<String, Section>;

pub fn parse_ini(bytes: &[u8]) -> Sections {
    let text = String::from_utf8_lossy(bytes);
    let mut sections = Sections::new();
    let mut current = None;
    for line in text.trim_start_matches('\u{feff}').split('\n').map(str::trim) {
        if line.is_empty() || line.starts_with([';', '#']) {
            continue;
        }
        if let Some(header) = line.strip_prefix('[') {
            let name = header.split_once(']').map_or(header, |(name, _)| name);
            let key = fold(name);
            sections.entry(key.clone()).or_insert_with(|| Section { name: name.into(), ..Default::default() });
            current = Some(key);
        } else if let Some((key, value)) = line.split_once('=').filter(|(key, _)| !key.is_empty())
            && let Some(section) = current.as_ref().and_then(|c| sections.get_mut(c))
        {
            section.values.insert(fold(key.trim()), value.trim().to_owned());
        }
    }
    sections
}

pub fn resolve(profiles_ini_folder: &Path, profiles_ini: &Sections, installs_ini: Option<&Sections>) -> Vec<Profile> {
    let normalize = |path: &str| path.trim().replace('\\', "/");
    let installs = profiles_ini.values().filter(|s| s.has_prefix("Install"));
    let installs = installs.chain(installs_ini.into_iter().flat_map(|s| s.values()));
    let install_defaults: Vec<_> = installs.filter_map(|s| s.get("Default")).map(normalize).collect();

    let mut profiles = vec![];
    let mut flagged = None;
    let mut install_default = None;
    for section in profiles_ini.values().filter(|s| s.has_prefix("Profile")) {
        if profiles.len() >= limits::MAX_THUNDERBIRD_PROFILES {
            break;
        }
        let Some(raw_path) = section.get("Path") else {
            continue;
        };
        let is_relative = section.get("IsRelative") != Some("0");
        let Some(folder) = resolve_folder(profiles_ini_folder, raw_path, is_relative) else {
            continue;
        };
        let index = profiles.len();
        if section.get("Default") == Some("1") {
            flagged.get_or_insert(index);
        }
        if install_defaults.iter().any(|d| eq_ignore_case(d, &normalize(raw_path))) {
            install_default.get_or_insert(index);
        }
        profiles.push(Profile { name: section.get("Name").unwrap_or(&section.name).into(), folder, is_default: false });
    }
    // The default of an installation wins over the older flag.
    if let Some(index) = install_default.or(flagged) {
        profiles[index].is_default = true;
    }
    profiles
}

/// `None` for anything unsafe: a crafted file must not make the import read from a network share or outside the folder.
fn resolve_folder(base: &Path, raw_path: &str, is_relative: bool) -> Option<PathBuf> {
    let path = raw_path.trim();
    if path.is_empty() || path.chars().count() > 1024 || path.contains(char::is_control) {
        return None;
    }
    if is_unc(path) || has_parent_segment(path) {
        return None;
    }
    let combined = if is_relative {
        let mut combined = base.to_path_buf();
        for (index, segment) in path_segments(path).enumerate() {
            match Path::new(segment).components().next() {
                Some(Component::Normal(_)) => combined.push(segment),
                // An empty first segment means an absolute path.
                Some(Component::CurDir) => {}
                None if index > 0 => {}
                _ => return None,
            }
        }
        combined
    } else {
        Some(PathBuf::from(path)).filter(|p| p.is_absolute())?
    };
    std::path::absolute(combined).ok()
}
