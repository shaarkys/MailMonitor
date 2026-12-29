//! Update check against the project's public GitHub releases: one anonymous GET without identifiers. The answer is
//! untrusted: its size and time are bounded, only strictly parsed version numbers are used, the page address is built from
//! the project's own address, and the release notes become plain text.
use crate::{
    http::{HttpFailure, HttpReply, HttpTransport},
    json,
    text::truncate_utf16,
};
use async_trait::async_trait;
use fancy_regex::Regex;
use mailmonitor_core::updates::{AvailableUpdate, SemanticVersion, UpdateCheckResult, UpdateCheckStatus, UpdateChecker};
use mailmonitor_security::text::{clean_multiline, utf16_len};
use serde_json::Value;
use std::{
    sync::{Arc, LazyLock},
    time::Duration,
};
use tracing::{info, warn};
use url::Url;

pub const MAX_RESPONSE_BYTES: usize = 2 * 1024 * 1024;
pub const REQUEST_TIMEOUT: Duration = Duration::from_secs(20);
const MAX_NOTES_LENGTH: usize = 6000;
const MAX_REDIRECTS: usize = 2;
const API_HOST: &str = "api.github.com";

#[derive(Clone, Debug)]
pub struct UpdateCheckOptions {
    /// The project's GitHub address, `https://github.com/owner/repository`.
    pub project_url: Option<String>,
    /// The installed version.
    pub current_version: String,
    /// Sent as User-Agent, which GitHub requires.
    pub product_name: String,
}

pub struct GitHubUpdateChecker {
    http: Arc<dyn HttpTransport>,
    options: UpdateCheckOptions,
}

impl GitHubUpdateChecker {
    pub fn new(http: Arc<dyn HttpTransport>, mut options: UpdateCheckOptions) -> Self {
        let is_token =
            |part: &str| !part.is_empty() && part.bytes().all(|b| b.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&b));
        if !options.product_name.split(' ').all(is_token) {
            options.product_name = env!("CARGO_PKG_NAME").to_owned();
        }
        Self { http, options }
    }

    async fn run(
        &self,
        repository: &str,
        current: &SemanticVersion,
        include_prereleases: bool,
    ) -> Result<UpdateCheckResult, UpdateCheckStatus> {
        let body = self.releases(repository).await?;
        let releases = json::parse(&body).ok().and_then(|document| match document {
            Value::Array(releases) if releases.iter().all(Value::is_object) => Some(releases),
            _ => None,
        });
        let Some(releases) = releases else {
            warn!("Update check failed (unusable answer)");
            return Err(UpdateCheckStatus::ServerError);
        };
        let Some((version, notes)) =
            newest(&releases, include_prereleases || current.is_prerelease()).filter(|(version, _)| version > current)
        else {
            info!("Update check: this version is the newest one");
            return Err(UpdateCheckStatus::UpToDate);
        };
        let page = Url::parse(&format!("https://github.com/{repository}/releases/tag/v{version}"))
            .map_err(|_| UpdateCheckStatus::NotSupported)?;
        info!("Update check: version {version} is available");
        let update = AvailableUpdate { version, page, notes: plain_notes(notes) };
        Ok(UpdateCheckResult { status: UpdateCheckStatus::UpdateAvailable, update: Some(update) })
    }

    /// Redirects (a renamed project) are followed only on the API host.
    async fn releases(&self, repository: &str) -> Result<Vec<u8>, UpdateCheckStatus> {
        let mut url = Url::parse(&format!("https://{API_HOST}/repos/{repository}/releases?per_page=30"))
            .map_err(|_| UpdateCheckStatus::NotSupported)?;
        let headers = [("User-Agent", self.options.product_name.as_str()), ("Accept", "application/vnd.github+json")];
        let mut redirects = 0;
        loop {
            match self.http.get(&url, &headers, MAX_RESPONSE_BYTES).await {
                Ok(HttpReply { status: 200, body, .. }) => return Ok(body),
                Ok(reply) => {
                    let target = reply.location.filter(|_| (300..400).contains(&reply.status) && redirects < MAX_REDIRECTS);
                    match target.and_then(|location| url.join(&location).ok()).filter(is_api_address) {
                        Some(target) => {
                            url = target;
                            redirects += 1;
                        }
                        None => {
                            warn!("Update check refused by the server (HTTP {})", reply.status);
                            return Err(UpdateCheckStatus::ServerError);
                        }
                    }
                }
                Err(failure) => {
                    warn!("Update check failed ({failure:?})");
                    return Err(match failure {
                        HttpFailure::TooLarge => UpdateCheckStatus::ServerError,
                        _ => UpdateCheckStatus::NetworkError,
                    });
                }
            }
        }
    }
}

#[async_trait]
impl UpdateChecker for GitHubUpdateChecker {
    async fn check(&self, include_prereleases: bool) -> UpdateCheckResult {
        let repository = self.options.project_url.as_deref().and_then(repository);
        let (Some(repository), Some(current)) = (repository, SemanticVersion::parse(&self.options.current_version)) else {
            return UpdateCheckStatus::NotSupported.into();
        };
        match tokio::time::timeout(REQUEST_TIMEOUT, self.run(repository, &current, include_prereleases)).await {
            Ok(result) => result.unwrap_or_else(Into::into),
            Err(_) => {
                warn!("Update check failed (timeout)");
                UpdateCheckStatus::NetworkError.into()
            }
        }
    }
}

/// `owner/repository` of the project's address.
fn repository(project_url: &str) -> Option<&str> {
    let path = project_url.strip_prefix("https://github.com/")?;
    let path = path.strip_suffix('/').unwrap_or(path);
    let (owner, name) = path.split_once('/')?;
    let valid = |text: &str, max: usize, extra: &[u8]| {
        (1..=max).contains(&text.len()) && text.bytes().all(|b| b.is_ascii_alphanumeric() || extra.contains(&b))
    };
    (valid(owner, 39, b"-") && valid(name, 100, b"._-") && !matches!(name, "." | "..")).then_some(path)
}

fn is_api_address(url: &Url) -> bool {
    url.scheme() == "https"
        && url.host_str() == Some(API_HOST)
        && url.port().is_none()
        && url.username().is_empty()
        && url.password().is_none()
}

fn newest(releases: &[Value], include_prereleases: bool) -> Option<(SemanticVersion, &str)> {
    let mut newest: Option<(SemanticVersion, &str)> = None;
    for release in releases.iter().filter(|r| r["draft"] != true) {
        let version = release["tag_name"].as_str().and_then(|tag| SemanticVersion::parse(tag.strip_prefix('v')?));
        let Some(version) = version else { continue };
        if !include_prereleases && (version.is_prerelease() || release["prerelease"] == true) {
            continue;
        }
        if newest.as_ref().is_none_or(|(best, _)| version > *best) {
            newest = Some((version, release["body"].as_str().unwrap_or_default()));
        }
    }
    newest
}

/// The "Changes" part of the release text (the rest is download help), without Markdown markup and links.
fn plain_notes(markdown: &str) -> String {
    static LINK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\[([^\[\]]*)\]\([^()\s]*\)").expect("constant pattern"));
    static BLANK_LINES: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\n{3,}").expect("constant pattern"));

    let text = clean_multiline(markdown, MAX_NOTES_LENGTH * 4);
    let changes = text.split_once("\n## Changes\n").map_or(text.as_str(), |(_, changes)| changes);
    let lines: Vec<String> = changes
        .split('\n')
        .map(|line| {
            let plain = LINK.replace_all(line.trim_end(), "$1").replace('`', "").replace("**", "");
            if plain.starts_with('#') {
                plain.trim_start_matches('#').trim().to_owned()
            } else if let Some(item) = plain.strip_prefix("- ") {
                format!("\u{2022} {item}")
            } else {
                plain
            }
        })
        .collect();
    let joined = lines.join("\n");
    let result = BLANK_LINES.replace_all(&joined, "\n\n");
    let result = result.trim();
    if utf16_len(result) > MAX_NOTES_LENGTH {
        format!("{}\u{2026}", truncate_utf16(result, MAX_NOTES_LENGTH).trim_end())
    } else {
        result.to_owned()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::http::fake::FakeHttp;
    use serde_json::json;

    const API: &str = "https://api.github.com/repos/owner/App/releases";

    fn release(tag: &str) -> Value {
        json!({ "tag_name": tag, "prerelease": false, "draft": false, "body": "", "html_url": "https://evil.example/" })
    }
    fn with(mut release: Value, name: &str, value: impl Into<Value>) -> Value {
        release[name] = value.into();
        release
    }
    fn checker(http: &Arc<FakeHttp>, installed: &str) -> GitHubUpdateChecker {
        checker_for(http, Some("https://github.com/owner/App"), installed)
    }
    fn checker_for(http: &Arc<FakeHttp>, url: Option<&str>, installed: &str) -> GitHubUpdateChecker {
        let options = UpdateCheckOptions {
            project_url: url.map(str::to_owned),
            current_version: installed.into(),
            product_name: "Product".into(),
        };
        GitHubUpdateChecker::new(http.clone(), options)
    }

    #[tokio::test]
    async fn offers_only_a_newer_version() {
        for (installed, published, include_prereleases, expected) in [
            ("0.1.0-beta.2", "0.1.0-beta.10", false, Some("0.1.0-beta.10")), // a preview always gets newer previews
            ("0.1.0-beta.2", "0.1.0", false, Some("0.1.0")),
            ("0.1.0-beta.2", "0.1.0-beta.2", false, None),
            ("0.1.0-beta.2", "0.1.0-beta.1", false, None), // never a downgrade
            ("0.1.0", "0.2.0-beta.1", false, None),
            ("0.1.0", "0.2.0-beta.1", true, Some("0.2.0-beta.1")),
            ("0.9.0", "0.10.0", false, Some("0.10.0")),
        ] {
            let http = Arc::new(FakeHttp::default());
            http.body(API, json!([release(&format!("v{published}"))]).to_string());
            let result = checker(&http, installed).check(include_prereleases).await;
            let status = if expected.is_some() { UpdateCheckStatus::UpdateAvailable } else { UpdateCheckStatus::UpToDate };
            assert_eq!(result.status, status);
            assert_eq!(result.update.map(|u| u.version.to_string()).as_deref(), expected);
        }
    }

    #[tokio::test]
    async fn picks_the_newest_and_ignores_drafts_flagged_previews_and_unusable_tags() {
        let http = Arc::new(FakeHttp::default());
        let releases = json!([
            with(release("v9.0.0"), "draft", true),
            with(release("v8.0.0"), "prerelease", true),
            release("v7.0.0/../../evil"),
            release("7.0.0"),
            release("v01.0.0"),
            release("v1.1.0"),
            release("v1.2.0"),
        ]);
        http.body(API, releases.to_string());
        let update = checker(&http, "1.0.0").check(false).await.update.unwrap();
        assert_eq!(update.version.to_string(), "1.2.0");
        assert_eq!(update.page.as_str(), "https://github.com/owner/App/releases/tag/v1.2.0");
        let requests = http.requests.lock().unwrap();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].0.query(), Some("per_page=30"));
        let headers = [("User-Agent", "Product"), ("Accept", "application/vnd.github+json")];
        assert_eq!(requests[0].1, headers.map(|(n, v)| (n.to_owned(), v.to_owned())));
    }

    #[tokio::test]
    async fn notes_are_the_changes_as_sanitized_plain_text() {
        let http = Arc::new(FakeHttp::default());
        let body = "Download [x](https://evil.example/a.exe)\r\n\r\n## Changes\r\n\r\n### Fixed\r\n\r\n- **Bold** `code` \
                    [link](https://example.org).\u{202E}\r\n";
        http.body(API, json!([with(release("v2.0.0"), "body", body)]).to_string());
        let update = checker(&http, "1.0.0").check(false).await.update.unwrap();
        assert_eq!(update.notes, "Fixed\n\n\u{2022} Bold code link.");
        assert!(utf16_len(&plain_notes(&"a".repeat(100_000))) <= MAX_NOTES_LENGTH + 1);
    }

    #[tokio::test(start_paused = true)]
    async fn failures_are_told_apart() {
        let http = Arc::new(FakeHttp::default());
        let checker = checker(&http, "1.0.0");
        http.status(API, 403);
        assert_eq!(checker.check(false).await.status, UpdateCheckStatus::ServerError);

        let too_large = format!("[{}]", " ".repeat(MAX_RESPONSE_BYTES));
        for body in ["not json", "{}", "[1]", &too_large] {
            http.body(API, body);
            assert_eq!(checker.check(false).await.status, UpdateCheckStatus::ServerError);
        }

        http.fail(API, HttpFailure::Connect);
        assert_eq!(checker.check(false).await.status, UpdateCheckStatus::NetworkError);

        http.hang(API);
        let started = tokio::time::Instant::now();
        assert_eq!(checker.check(false).await.status, UpdateCheckStatus::NetworkError);
        assert_eq!(started.elapsed().as_secs(), REQUEST_TIMEOUT.as_secs());
    }

    #[tokio::test]
    async fn redirects_are_followed_only_on_the_api_host() {
        let http = Arc::new(FakeHttp::default());
        let moved = "https://api.github.com/repositories/1/releases";
        http.redirect(API, moved);
        http.body(moved, json!([release("v2.0.0")]).to_string());
        assert_eq!(checker(&http, "1.0.0").check(false).await.status, UpdateCheckStatus::UpdateAvailable);

        for target in ["https://evil.example/releases", "http://api.github.com/releases", "https://u@api.github.com/releases"] {
            http.clear_requests();
            http.redirect(API, target);
            assert_eq!(checker(&http, "1.0.0").check(false).await.status, UpdateCheckStatus::ServerError);
            assert_eq!(http.request_count(), 1);
        }
    }

    #[tokio::test]
    async fn builds_without_a_usable_address_or_version_make_no_request() {
        for (url, version) in [
            (None, "1.0.0"),
            (Some("https://example.org/owner/App"), "1.0.0"),
            (Some("https://github.com/owner/App/../x"), "1.0.0"),
            (Some("https://github.com/owner/.."), "1.0.0"),
            (Some("https://github.com/owner/App"), "local"),
        ] {
            let http = Arc::new(FakeHttp::default());
            assert_eq!(checker_for(&http, url, version).check(true).await.status, UpdateCheckStatus::NotSupported);
            assert_eq!(http.request_count(), 0);
        }
        assert_eq!(repository("https://github.com/owner/App/"), Some("owner/App"));
    }
}
