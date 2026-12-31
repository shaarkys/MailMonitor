//! Tests of the parts that work together, on temporary folders.
mod cache;
mod cache_states;
mod configuration;
mod handoffs;
mod interop;
mod oauth;
mod rule_store;
mod rule_transfer;
mod settings_transfer;

use crate::paths::AppPaths;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::clock::Clock;
use std::{
    io,
    path::Path,
    sync::{Arc, Mutex},
};
use tracing::{level_filters::LevelFilter, subscriber::DefaultGuard};
use tracing_subscriber::{fmt::MakeWriter, layer::SubscriberExt};

pub(crate) struct TestClock(Mutex<DateTime<Utc>>);
impl TestClock {
    pub fn at(time: &str) -> Arc<Self> {
        Arc::new(Self(Mutex::new(time.parse().unwrap())))
    }
    pub fn advance(&self, by: TimeDelta) {
        *self.0.lock().unwrap() += by;
    }
}
impl Clock for TestClock {
    fn now_utc(&self) -> DateTime<Utc> {
        *self.0.lock().unwrap()
    }
}

/// Collects what is logged while it lives.
pub(crate) struct Log {
    text: Buffer,
    _guard: DefaultGuard,
}
#[derive(Clone, Default)]
struct Buffer(Arc<Mutex<Vec<u8>>>);
impl io::Write for Buffer {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(data);
        Ok(data.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}
impl<'a> MakeWriter<'a> for Buffer {
    type Writer = Self;
    fn make_writer(&'a self) -> Self {
        self.clone()
    }
}
impl Log {
    pub fn start() -> Self {
        let text = Buffer::default();
        let layer = tracing_subscriber::fmt::layer().with_ansi(false).with_writer(text.clone());
        let subscriber = tracing_subscriber::registry().with(LevelFilter::DEBUG).with(layer);
        Self { text, _guard: tracing::subscriber::set_default(subscriber) }
    }
    pub fn text(&self) -> String {
        String::from_utf8(self.text.0.lock().unwrap().clone()).unwrap()
    }
    pub fn has_warning(&self) -> bool {
        self.text().contains(" WARN ")
    }
}

pub(crate) fn paths(root: &Path) -> AppPaths {
    let [exe, c, d, l, s] = ["exe", "config", "data", "logs", "secrets"].map(|name| root.join(name));
    std::fs::create_dir_all(&exe).unwrap();
    AppPaths::new("Product", exe, false, c, d, l, s).unwrap()
}

/// Names in the folder that start with `prefix`.
pub(crate) fn files(directory: &Path, prefix: &str) -> Vec<String> {
    let entries = std::fs::read_dir(directory).into_iter().flatten();
    let mut names: Vec<_> = entries.map(|e| e.unwrap().file_name().into_string().unwrap()).collect();
    names.retain(|name| name.starts_with(prefix));
    names.sort();
    names
}

#[tokio::test]
async fn the_services_are_bound_to_the_given_paths() {
    use mailmonitor_core::{authentication::OAuthProviderRegistry, storage::MailboxCache};
    let temp = tempfile::tempdir().unwrap();
    let paths = paths(temp.path());
    let (config, database) = (paths.config_file(), paths.database_file());
    let services = crate::Infrastructure::new(paths, TestClock::at("2026-12-09T08:00:00Z"));
    assert_eq!(services.configuration.file(), config);
    assert_eq!(services.cache.database_file(), database);
    assert!(services.oauth.find("google").is_some());
    assert!(!database.exists());
    services.cache.initialize().await.unwrap();
    assert!(database.exists());
}
