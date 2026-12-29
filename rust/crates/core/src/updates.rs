//! Update check contract and version numbers.
use async_trait::async_trait;
use std::{cmp::Ordering, fmt};
use url::Url;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum UpdateCheckStatus {
    UpToDate = 0,
    /// [`UpdateCheckResult::update`] is newer than this version.
    UpdateAvailable = 1,
    /// No connection, a timeout or a TLS failure.
    NetworkError = 2,
    /// The server refused, asked to wait, or answered with something unusable.
    ServerError = 3,
    /// This build has no usable project address or version.
    NotSupported = 4,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AvailableUpdate {
    /// The newer version (strictly parsed).
    pub version: SemanticVersion,
    /// Its download page, built from the project's own address, never taken from the answer.
    pub page: Url,
    /// What changed: untrusted, sanitized plain text; may be empty.
    pub notes: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UpdateCheckResult {
    pub status: UpdateCheckStatus,
    pub update: Option<AvailableUpdate>,
}
impl From<UpdateCheckStatus> for UpdateCheckResult {
    fn from(status: UpdateCheckStatus) -> Self {
        Self { status, update: None }
    }
}

/// Asks whether a newer version was published. Nothing is downloaded or installed.
#[async_trait]
pub trait UpdateChecker: Send + Sync {
    /// A pre-release build always gets newer pre-releases. Dropping the future cancels the request.
    async fn check(&self, include_prereleases: bool) -> UpdateCheckResult;
}

const MAX_LENGTH: usize = 64;

/// A version of Semantic Versioning 2.0 (`1.2.3`, `1.2.3-beta.4`) with its ordering: a pre-release comes before the version
/// it leads to. Build metadata is not accepted.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct SemanticVersion {
    core: [i32; 3],
    prerelease: Vec<String>,
}

impl SemanticVersion {
    /// Parses untrusted text strictly; only ASCII digits, letters, '-' and '.' can be part of the result.
    pub fn parse(text: &str) -> Option<Self> {
        if text.len() > MAX_LENGTH {
            return None;
        }
        let (numbers, prerelease) = match text.split_once('-') {
            Some((numbers, prerelease)) => (numbers, prerelease.split('.').map(str::to_owned).collect()),
            None => (text, vec![]),
        };
        let numbers: Vec<i32> =
            numbers.split('.').map(|n| is_number(n).then(|| n.parse().ok()).flatten()).collect::<Option<_>>()?;
        let core = numbers.try_into().ok()?;
        let valid = |part: &String| {
            !part.is_empty()
                && part.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
                && (!is_digits(part) || is_number(part))
        };
        prerelease.iter().all(valid).then_some(Self { core, prerelease })
    }

    pub fn is_prerelease(&self) -> bool {
        !self.prerelease.is_empty()
    }
}

impl fmt::Display for SemanticVersion {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let [major, minor, patch] = self.core;
        write!(f, "{major}.{minor}.{patch}")?;
        if self.is_prerelease() { write!(f, "-{}", self.prerelease.join(".")) } else { Ok(()) }
    }
}

impl PartialOrd for SemanticVersion {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}
impl Ord for SemanticVersion {
    fn cmp(&self, other: &Self) -> Ordering {
        self.core.cmp(&other.core).then_with(|| other.is_prerelease().cmp(&self.is_prerelease())).then_with(|| {
            let parts = self.prerelease.iter().zip(&other.prerelease);
            let different = parts.map(|(l, r)| compare_part(l, r)).find(|o| o.is_ne());
            different.unwrap_or_else(|| self.prerelease.len().cmp(&other.prerelease.len()))
        })
    }
}

fn compare_part(left: &str, right: &str) -> Ordering {
    match (is_digits(left), is_digits(right)) {
        (true, false) => Ordering::Less,
        (false, true) => Ordering::Greater,
        // Numbers have no leading zeros, so the longer one is the larger one.
        (true, true) => left.len().cmp(&right.len()).then_with(|| left.cmp(right)),
        (false, false) => left.cmp(right),
    }
}

fn is_digits(text: &str) -> bool {
    text.bytes().all(|b| b.is_ascii_digit())
}
fn is_number(text: &str) -> bool {
    !text.is_empty() && is_digits(text) && (text.len() == 1 || !text.starts_with('0'))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn versions_are_ordered_as_semantic_versioning_says() {
        let ordered = [
            "1.0.0-1",
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1",
            "1.1.0",
            "2.0.0",
        ];
        let versions = ordered.map(|text| {
            let version = SemanticVersion::parse(text).unwrap();
            assert_eq!(version.to_string(), text);
            version
        });
        for (i, left) in versions.iter().enumerate() {
            for (j, right) in versions.iter().enumerate() {
                assert_eq!(left.cmp(right), i.cmp(&j));
            }
        }
        for invalid in [
            "",
            "1",
            "1.0",
            "1.0.0.0",
            "1.0.0-",
            "1.0.0-a..b",
            "1.0.0-01",
            "1.0.0+x",
            " 1.0.0",
            "1.0.0-a/b",
            "99999999999.0.0",
            "\u{661}.0.0",
        ] {
            assert_eq!(SemanticVersion::parse(invalid), None, "{invalid}");
        }
    }
}
