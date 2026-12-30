//! Nothing here uses a network outside of this computer: a receiver of the test takes the webhooks.
mod adapter;
mod subscriptions;

use crate::callback::{Answer, Failure, Reply, Request, Transport};
use async_trait::async_trait;
use base64::{Engine, engine::general_purpose::STANDARD};
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{clock::Clock, secrets::*};
use mailmonitor_security::secrets::InMemorySecretStore;
use serde_json::{Value, json};
use std::{
    collections::VecDeque,
    sync::{
        Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
};
use uuid::Uuid;

pub const URL: &str = "https://callback.example/secret-path";

/// Takes every request, answers challenges and otherwise the prepared results, then 200.
#[derive(Default)]
pub struct Receiver {
    requests: Mutex<Vec<Request>>,
    results: Mutex<VecDeque<Result<u16, Failure>>>,
    pub wrong_challenge: AtomicBool,
    /// Never answers.
    pub silent: AtomicBool,
}
impl Receiver {
    pub fn next(&self, results: &[Result<u16, Failure>]) {
        self.results.lock().unwrap().extend(results);
    }
    /// What arrived since the last call.
    pub fn taken(&self) -> Vec<Request> {
        std::mem::take(&mut self.requests.lock().unwrap())
    }
}
impl Transport for Receiver {
    fn post(&self, request: Request) -> Reply<'_> {
        let body = body(&request);
        // Only the answer to a challenge is read.
        assert_eq!(request.read_answer, body["type"] == "verification");
        self.requests.lock().unwrap().push(request);
        let result = self.results.lock().unwrap().pop_front().unwrap_or(Ok(200));
        let echo = if self.wrong_challenge.load(SeqCst) { json!("wrong") } else { body["challenge"].clone() };
        let silent = self.silent.load(SeqCst);
        Box::pin(async move {
            if silent {
                std::future::pending::<()>().await;
            }
            // Gives other tasks a chance to run in between, as a real call does.
            tokio::task::yield_now().await;
            result.map(|status| Answer { status, body: json!({ "challenge": echo }).to_string().into_bytes() })
        })
    }
}

/// Secrets in memory that can refuse to be written.
#[derive(Default)]
pub struct Secrets {
    pub store: InMemorySecretStore,
    pub broken: AtomicBool,
}
#[async_trait]
impl SecretStore for Secrets {
    async fn status(&self) -> SecretStoreStatus {
        self.store.status().await
    }
    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
        self.store.create(secret).await
    }
    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
        if self.broken.load(SeqCst) {
            return Err(SecretStoreError("full".into()));
        }
        // As with a real store, other tasks run meanwhile.
        tokio::task::yield_now().await;
        self.store.update(reference, secret).await
    }
    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        self.store.read(reference).await
    }
    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
        self.store.delete(reference).await
    }
}

pub struct TestClock(Mutex<DateTime<Utc>>);
impl Default for TestClock {
    fn default() -> Self {
        Self(Mutex::new("2027-01-15T08:00:00Z".parse().unwrap()))
    }
}
impl TestClock {
    pub fn pass(&self, seconds: i64) {
        *self.0.lock().unwrap() += TimeDelta::seconds(seconds);
    }
}
impl Clock for TestClock {
    fn now_utc(&self) -> DateTime<Utc> {
        *self.0.lock().unwrap()
    }
}

pub fn key(byte: u8) -> String {
    format!("whsec_{}", STANDARD.encode([byte; 32]))
}

pub fn params(url: &str, target: Uuid, key: &str) -> Value {
    json!({ "name": "mailmonitor.rule_matched", "arguments": { "profile_id": target.to_string() },
        "delivery": { "mode": "webhook", "url": url, "secret": key }, "cursor": null })
}

pub fn body(request: &Request) -> Value {
    serde_json::from_slice(&request.body).unwrap()
}

pub fn header<'a>(request: &'a Request, name: &str) -> &'a str {
    &request.headers.iter().find(|(n, _)| *n == name).unwrap().1
}
