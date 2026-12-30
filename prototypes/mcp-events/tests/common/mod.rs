//! A receiver of webhooks without a network, and storage in memory.
#![allow(dead_code)]

use std::collections::VecDeque;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};

use prototype::callback::{Answer, Failure, Reply, Request, Transport};
use prototype::subscriptions::Vault;
use serde_json::{Value, json};
use zeroize::Zeroizing;

/// Takes every request, answers challenges and otherwise the prepared results, then 200.
#[derive(Default)]
pub struct Receiver {
    requests: Mutex<Vec<Request>>,
    results: Mutex<VecDeque<Result<u16, Failure>>>,
    wrong_challenge: AtomicBool,
    /// Addresses containing this text never accept anything.
    pub dead: Mutex<Option<&'static str>>,
}

impl Receiver {
    pub fn answer_challenges(&self, correctly: bool) {
        self.wrong_challenge.store(!correctly, Ordering::SeqCst);
    }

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
        let body: Value = serde_json::from_slice(&request.body).unwrap();
        let dead = self.dead.lock().unwrap().is_some_and(|d| request.url.as_str().contains(d));
        // Only the answer to a challenge is read.
        assert_eq!(request.read_answer, body["type"] == "verification");
        self.requests.lock().unwrap().push(request);
        let prepared = if dead { Some(Ok(500)) } else { self.results.lock().unwrap().pop_front() };
        let result = prepared.unwrap_or(Ok(200));
        let echo = if self.wrong_challenge.load(Ordering::SeqCst) { json!("wrong") } else { body["challenge"].clone() };
        Box::pin(async move {
            // Gives other tasks a chance to run in between, as a real call does.
            tokio::task::yield_now().await;
            result.map(|status| Answer { status, body: json!({ "challenge": echo }).to_string().into_bytes() })
        })
    }
}

#[derive(Default)]
pub struct Memory {
    pub data: Mutex<Option<Vec<u8>>>,
    pub broken: AtomicBool,
}

impl Vault for Memory {
    fn load(&self) -> Result<Option<Zeroizing<Vec<u8>>>, String> {
        Ok(self.data.lock().unwrap().clone().map(Zeroizing::new))
    }

    fn save(&self, data: &[u8]) -> Result<(), String> {
        if self.broken.load(Ordering::SeqCst) {
            return Err("full".into());
        }
        *self.data.lock().unwrap() = Some(data.to_vec());
        Ok(())
    }
}
