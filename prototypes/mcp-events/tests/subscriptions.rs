//! Subscriptions and deliveries with a receiver, storage and clock of the test. Nothing here uses a network.

use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use prototype::callback::{Failure, Request};
use prototype::cases::{Case, Cases, Clock, DEMO_PROFILE, Principal};
use prototype::server::Log;
use prototype::signing;
use prototype::subscriptions::{EncryptedFile, Event, Outcome, Refusal, Subscriptions, Vault};
use serde_json::{Value, json};

mod common;
use common::{Memory, Receiver};

const URL: &str = "https://callback.example/secret-path";

struct Bench {
    subscriptions: Arc<Subscriptions>,
    receiver: Arc<Receiver>,
    vault: Arc<Memory>,
    now: Arc<Mutex<SystemTime>>,
    clock: Clock,
    sink: Log,
    log: Arc<Mutex<Vec<String>>>,
    cases: Cases,
    owner: Principal,
}

fn secret(byte: u8) -> String {
    format!("whsec_{}", STANDARD.encode([byte; 32]))
}

fn params(url: &str, secret: &str) -> Value {
    json!({ "name": "mailmonitor.rule_matched", "arguments": { "profile_id": DEMO_PROFILE },
        "delivery": { "mode": "webhook", "url": url, "secret": secret }, "cursor": null })
}

fn bench() -> Bench {
    let now = Arc::new(Mutex::new(SystemTime::UNIX_EPOCH + Duration::from_secs(1_800_000_000)));
    let time = now.clone();
    let clock: Clock = Arc::new(move || *time.lock().unwrap());
    let log = Arc::new(Mutex::new(Vec::new()));
    let lines = log.clone();
    let sink: Log = Arc::new(move |line| lines.lock().unwrap().push(line.to_owned()));
    let (receiver, vault) = (Arc::new(Receiver::default()), Arc::new(Memory::default()));
    let subscriptions = Subscriptions::open(clock.clone(), receiver.clone(), vault.clone(), sink.clone()).unwrap();
    let cases = Cases::new(clock.clone(), Duration::from_secs(600));
    let owner = Principal("owner".into());
    Bench { subscriptions: Arc::new(subscriptions), receiver, vault, now, clock, sink, log, cases, owner }
}

impl Bench {
    /// Subscribes and drops the challenge from the received requests.
    async fn subscribed() -> Self {
        let b = bench();
        b.subscribe(&params(URL, &secret(1))).await.unwrap();
        b.receiver.taken();
        b
    }

    async fn subscribe(&self, params: &Value) -> Result<Value, Refusal> {
        self.subscriptions.subscribe(&self.owner, params).await
    }

    async fn reason(&self, params: &Value) -> (i32, &'static str) {
        let refusal = self.subscribe(params).await.unwrap_err();
        (refusal.code, refusal.reason)
    }

    fn case(&self, profile: &str, owner: &str) -> Case {
        self.cases.create(profile, &Principal(owner.into())).unwrap()
    }

    fn event(&self) -> Event {
        Event::new(&self.case(DEMO_PROFILE, "owner"), (self.clock)()).unwrap()
    }

    fn pass(&self, seconds: u64) {
        *self.now.lock().unwrap() += Duration::from_secs(seconds);
    }

    /// The same storage opened again, as after a restart.
    fn restart(&mut self) {
        let opened = Subscriptions::open(self.clock.clone(), self.receiver.clone(), self.vault.clone(), self.sink.clone());
        self.subscriptions = Arc::new(opened.unwrap());
    }
}

fn header<'a>(request: &'a Request, name: &str) -> &'a str {
    &request.headers.iter().find(|(n, _)| *n == name).unwrap().1
}

fn signed_with(request: &Request, secrets: &[&str]) -> bool {
    let time = header(request, "webhook-timestamp").parse().unwrap();
    signing::sign(secrets, header(request, "webhook-id"), time, &request.body).as_deref()
        == Some(header(request, "webhook-signature"))
}

fn body(request: &Request) -> Value {
    serde_json::from_slice(&request.body).unwrap()
}

#[tokio::test]
async fn the_callback_is_verified_with_a_signed_challenge() {
    let b = bench();
    let answer = b.subscribe(&params(URL, &secret(1))).await.unwrap();
    let requests = b.receiver.taken();
    assert_eq!(requests.len(), 1);
    assert_eq!(body(&requests[0])["type"], "verification");
    assert!(body(&requests[0])["challenge"].as_str().unwrap().len() >= 32);
    assert!(header(&requests[0], "webhook-id").starts_with("msg_verification_"));
    assert_eq!(header(&requests[0], "x-mcp-subscription-id"), answer["id"]);
    assert!(signed_with(&requests[0], &[&secret(1)]));
}

#[tokio::test]
async fn an_unverified_callback_gets_no_subscription() {
    let b = bench();
    b.receiver.answer_challenges(false);
    assert_eq!(b.reason(&params(URL, &secret(1))).await, (-32015, "challenge_failed"));
    b.receiver.answer_challenges(true);
    for (result, reason) in [
        (Ok(302), "http_error"),
        (Ok(500), "http_error"),
        (Err(Failure::Timeout), "timeout"),
        (Err(Failure::ForbiddenAddress), "forbidden_address"),
    ] {
        b.receiver.next(&[result]);
        assert_eq!(b.reason(&params(URL, &secret(1))).await, (-32015, reason));
    }
    b.receiver.taken();
    assert!(b.subscriptions.publish(&b.event()).await.is_empty());
    assert!(b.receiver.taken().is_empty() && b.vault.data.lock().unwrap().is_none());
}

#[tokio::test]
async fn invalid_requests_are_refused_without_a_call() {
    let b = bench();
    for (path, value, reason) in [
        ("/name", json!("other.event"), "name"),
        ("/delivery/mode", json!("poll"), "delivery.mode"),
        ("/delivery/url", json!("http://callback.example/"), "delivery.url"),
        ("/delivery/url", json!("https://127.0.0.1/"), "delivery.url"),
        ("/delivery/secret", json!("whsec_c2hvcnQ="), "secret"),
        ("/delivery/secret", Value::Null, "secret"),
        ("/arguments", json!({}), "arguments"),
        ("/arguments", json!({ "profile_id": DEMO_PROFILE, "more": 1 }), "arguments"),
        ("/arguments/profile_id", json!(5), "arguments"),
    ] {
        let mut wrong = params(URL, &secret(1));
        *wrong.pointer_mut(path).unwrap() = value;
        assert_eq!(b.reason(&wrong).await, (-32602, reason), "{path}");
    }
    let mut foreign = params(URL, &secret(1));
    foreign["arguments"]["profile_id"] = json!("somebody-else");
    assert_eq!(b.reason(&foreign).await, (-32024, "not_allowed"));
    assert!(b.receiver.taken().is_empty());
}

#[tokio::test]
async fn an_event_is_delivered_signed_and_in_the_documented_form() {
    let b = Bench::subscribed().await;
    let case = b.case(DEMO_PROFILE, "owner");
    let event = Event::new(&case, (b.clock)()).unwrap();
    assert_eq!(b.subscriptions.publish(&event).await, [Outcome::Accepted]);
    let requests = b.receiver.taken();
    let sent = body(&requests[0]);
    assert_eq!(sent["name"], "mailmonitor.rule_matched");
    assert_eq!(sent["timestamp"], "2027-01-15T08:00:00Z");
    assert_eq!(sent["data"], json!({ "case_id": case.id, "profile_id": DEMO_PROFILE }));
    assert_eq!(sent["cursor"], Value::Null);
    assert!(sent.get("type").is_none());
    assert_eq!(header(&requests[0], "webhook-id"), sent["eventId"]);
    assert_eq!(header(&requests[0], "content-type"), "application/json");
    assert!(signed_with(&requests[0], &[&secret(1)]));
    assert!(!String::from_utf8_lossy(&requests[0].body).contains(&case.code));
}

#[tokio::test]
async fn two_events_differ_and_a_repeated_one_keeps_its_id() {
    let b = Bench::subscribed().await;
    let (first, second) = (b.event(), b.event());
    for event in [&first, &second, &first] {
        b.subscriptions.publish(event).await;
        b.pass(5);
    }
    let sent = b.receiver.taken();
    assert_ne!(body(&sent[0])["eventId"], body(&sent[1])["eventId"]);
    assert_eq!(sent[0].body, sent[2].body);
    assert_ne!(header(&sent[0], "webhook-timestamp"), header(&sent[2], "webhook-timestamp"));
    assert!(signed_with(&sent[2], &[&secret(1)]));
}

#[tokio::test]
async fn nothing_is_sent_without_a_matching_subscription() {
    let b = bench();
    assert!(b.subscriptions.publish(&b.event()).await.is_empty());
    b.subscribe(&params(URL, &secret(1))).await.unwrap();
    b.receiver.taken();
    for (profile, owner) in [("demo-other", "owner"), (DEMO_PROFILE, "other")] {
        let event = Event::new(&b.case(profile, owner), (b.clock)()).unwrap();
        assert!(b.subscriptions.publish(&event).await.is_empty(), "{profile} {owner}");
    }
    assert!(b.receiver.taken().is_empty());
}

#[tokio::test(start_paused = true)]
async fn a_failed_delivery_is_repeated_a_limited_number_of_times() {
    let b = Bench::subscribed().await;
    b.receiver.next(&[Ok(503), Err(Failure::Timeout), Ok(302)]);
    let (event, now) = (b.event(), b.now.clone());
    // Every pause of the delivery also moves the clock on.
    let ticking = tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(1)).await;
            *now.lock().unwrap() += Duration::from_secs(1);
        }
    });
    assert_eq!(b.subscriptions.publish(&event).await, [Outcome::Accepted]);
    ticking.abort();
    let sent = b.receiver.taken();
    assert_eq!(sent.len(), 4);
    let times: std::collections::BTreeSet<_> = sent.iter().map(|r| header(r, "webhook-timestamp")).collect();
    assert_eq!(times.len(), 4, "a fresh time for every attempt");
    assert!(sent.iter().all(|r| signed_with(r, &[&secret(1)])));
    assert!(sent.iter().all(|r| r.body == sent[0].body && header(r, "webhook-id") == header(&sent[0], "webhook-id")));
    b.receiver.next(&[Ok(500); 4]);
    assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::GaveUp]);
    assert_eq!(b.receiver.taken().len(), 4);
}

#[tokio::test(start_paused = true)]
async fn a_dead_receiver_does_not_delay_the_others() {
    let b = bench();
    for url in ["https://dead.example/", URL] {
        b.subscribe(&params(url, &secret(1))).await.unwrap();
    }
    b.receiver.taken();
    *b.receiver.dead.lock().unwrap() = Some("dead.example");
    let (subscriptions, event) = (b.subscriptions.clone(), b.event());
    let delivery = tokio::spawn(async move { subscriptions.publish(&event).await });
    tokio::time::sleep(Duration::from_secs(1)).await;
    assert!(b.receiver.taken().iter().any(|r| r.url.as_str() == URL));
    assert_eq!(delivery.await.unwrap(), [Outcome::GaveUp, Outcome::Accepted]);
}

#[tokio::test]
async fn a_final_rejection_is_not_repeated() {
    let b = Bench::subscribed().await;
    for status in [410, 413] {
        b.receiver.next(&[Ok(status)]);
        assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::Rejected]);
        assert_eq!(b.receiver.taken().len(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn unsubscribing_stops_a_delivery_that_is_being_repeated() {
    let b = Bench::subscribed().await;
    b.receiver.next(&[Ok(503)]);
    let (subscriptions, event) = (b.subscriptions.clone(), b.event());
    let delivery = tokio::spawn(async move { subscriptions.publish(&event).await });
    tokio::time::sleep(Duration::from_secs(1)).await;
    b.subscriptions.unsubscribe(&b.owner, &params(URL, &secret(1))).await.unwrap();
    assert_eq!(delivery.await.unwrap(), [Outcome::Stopped]);
    assert_eq!(b.receiver.taken().len(), 1);
}

#[tokio::test]
async fn subscribing_again_prolongs_the_same_subscription() {
    let b = bench();
    let first = b.subscribe(&params(URL, &secret(1))).await.unwrap();
    b.pass(3600);
    let mut again = params(URL, &secret(1));
    again["cursor"] = json!("from-elsewhere");
    let second = b.subscribe(&again).await.unwrap();
    assert_eq!(first["id"], second["id"]);
    assert_ne!(first["refreshBefore"], second["refreshBefore"]);
    assert_eq!((&second["cursor"], &second["truncated"]), (&Value::Null, &json!(true)));
    assert_eq!(b.receiver.taken().len(), 1, "one challenge is enough for the address");
    assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::Accepted]);
}

#[tokio::test]
async fn the_check_of_the_address_does_not_hold_forever() {
    let b = Bench::subscribed().await;
    b.pass(23 * 3600);
    b.subscribe(&params(URL, &secret(1))).await.unwrap();
    assert!(b.receiver.taken().is_empty());
    b.pass(2 * 3600);
    b.subscribe(&params(URL, &secret(1))).await.unwrap();
    assert_eq!(b.receiver.taken().len(), 1);
}

#[tokio::test]
async fn a_replaced_secret_signs_along_for_a_short_time() {
    let b = Bench::subscribed().await;
    b.subscribe(&params(URL, &secret(2))).await.unwrap();
    b.subscriptions.publish(&b.event()).await;
    assert!(signed_with(&b.receiver.taken()[0], &[&secret(2), &secret(1)]));
    // Prolonging with the same secret keeps the time limit of the old one.
    b.pass(300);
    b.subscribe(&params(URL, &secret(2))).await.unwrap();
    b.pass(300);
    b.subscriptions.publish(&b.event()).await;
    assert!(signed_with(&b.receiver.taken()[0], &[&secret(2)]));
}

#[tokio::test]
async fn the_requested_time_is_granted_within_limits() {
    let b = bench();
    for (requested, granted) in [
        (Value::Null, "2027-01-16T08:00:00Z"),
        (json!(3_600_000), "2027-01-15T09:00:00Z"),
        (json!(1), "2027-01-15T08:10:00Z"),
        (json!(u64::MAX), "2027-01-16T08:00:00Z"),
    ] {
        let mut wanted = params(URL, &secret(1));
        wanted["ttlMs"] = requested;
        assert_eq!(b.subscribe(&wanted).await.unwrap()["refreshBefore"], granted);
    }
    let mut wrong = params(URL, &secret(1));
    wrong["ttlMs"] = json!(-1);
    assert_eq!(b.reason(&wrong).await, (-32602, "ttlMs"));
}

#[tokio::test]
async fn an_expired_subscription_gets_nothing() {
    let b = Bench::subscribed().await;
    b.pass(24 * 3600 - 1);
    assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::Accepted]);
    b.pass(1);
    assert!(b.subscriptions.publish(&b.event()).await.is_empty());
    assert!(b.subscriptions.status().is_empty());
}

#[tokio::test]
async fn subscriptions_survive_a_restart_and_unsubscribing_does_too() {
    let mut b = Bench::subscribed().await;
    b.restart();
    assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::Accepted]);
    assert!(signed_with(&b.receiver.taken()[0], &[&secret(1)]));
    for _ in 0..2 {
        assert_eq!(b.subscriptions.unsubscribe(&b.owner, &params(URL, &secret(1))).await, Ok(json!({})));
    }
    b.restart();
    assert!(b.subscriptions.publish(&b.event()).await.is_empty());
    assert!(b.receiver.taken().is_empty());
}

#[tokio::test]
async fn another_caller_cannot_end_a_subscription() {
    let b = Bench::subscribed().await;
    b.subscriptions.unsubscribe(&Principal("other".into()), &params(URL, &secret(1))).await.unwrap();
    assert_eq!(b.subscriptions.publish(&b.event()).await, [Outcome::Accepted]);
}

#[tokio::test]
async fn withdrawn_access_ends_everything() {
    let mut b = Bench::subscribed().await;
    b.subscriptions.block().await.unwrap();
    assert!(b.subscriptions.publish(&b.event()).await.is_empty());
    assert_eq!(b.reason(&params(URL, &secret(1))).await, (-32024, "not_allowed"));
    assert!(b.receiver.taken().is_empty());
    b.restart();
    assert!(b.subscriptions.status().is_empty());
}

#[tokio::test]
async fn access_withdrawn_during_the_verification_wins() {
    let b = bench();
    let (wanted, mut answer) = (params(URL, &secret(1)), None);
    let subscribing = async { answer = Some(b.subscribe(&wanted).await) };
    let ((), blocked) = tokio::join!(subscribing, b.subscriptions.block());
    blocked.unwrap();
    assert_eq!(b.receiver.taken().len(), 1, "the challenge was on its way");
    assert_eq!(answer.unwrap().unwrap_err().reason, "not_allowed");
    assert!(b.subscriptions.status().is_empty());
}

#[tokio::test]
async fn what_cannot_be_saved_is_not_active() {
    let b = bench();
    b.vault.broken.store(true, Ordering::SeqCst);
    assert_eq!(b.reason(&params(URL, &secret(1))).await, (-32603, "storage"));
    assert!(b.subscriptions.status().is_empty());
    b.vault.broken.store(false, Ordering::SeqCst);
    b.subscribe(&params(URL, &secret(1))).await.unwrap();
    b.vault.broken.store(true, Ordering::SeqCst);
    assert!(b.subscriptions.unsubscribe(&b.owner, &params(URL, &secret(1))).await.is_err());
    assert!(b.subscriptions.status().is_empty(), "the delivery ends even so");
}

#[tokio::test]
async fn subscriptions_and_challenges_are_limited() {
    let b = bench();
    for n in 0..10 {
        b.subscribe(&params(&format!("{URL}/{n}"), &secret(1))).await.unwrap();
    }
    assert_eq!(b.reason(&params(&format!("{URL}/more"), &secret(1))).await, (-32025, "subscriptions"));
    b.subscribe(&params(&format!("{URL}/0"), &secret(1))).await.unwrap();
    let b = bench();
    b.receiver.answer_challenges(false);
    for _ in 0..20 {
        assert_eq!(b.reason(&params(URL, &secret(1))).await.1, "challenge_failed");
    }
    assert_eq!(b.reason(&params(URL, &secret(1))).await, (-32025, "verifications"));
    b.pass(3600);
    assert_eq!(b.reason(&params(URL, &secret(1))).await.1, "challenge_failed");
}

#[tokio::test]
async fn the_log_contains_nothing_confidential() {
    let b = Bench::subscribed().await;
    let event = b.event();
    b.receiver.next(&[Ok(410)]);
    b.subscriptions.publish(&event).await;
    b.subscriptions.unsubscribe(&b.owner, &params(URL, &secret(1))).await.unwrap();
    let log = b.log.lock().unwrap().join("\n");
    for part in ["callback.example", "secret-path", "whsec_", "v1,", "case-", "evt_", "sub_", DEMO_PROFILE] {
        assert!(!log.contains(part), "{part} in {log}");
    }
}

#[test]
fn the_file_is_encrypted_and_a_damaged_one_is_refused() {
    let folder = std::env::temp_dir().join(format!("mcp-events-{}", std::process::id()));
    let file = EncryptedFile(folder.join("a/subscriptions.bin"));
    assert!(file.load().unwrap().is_none());
    file.save(b"first").unwrap();
    file.save(b"whsec_plain").unwrap();
    assert_eq!(&**file.load().unwrap().unwrap(), b"whsec_plain");
    assert!(!std::fs::read(&file.0).unwrap().windows(6).any(|w| w == b"whsec_"));
    std::fs::write(&file.0, b"damaged").unwrap();
    assert!(file.load().is_err());
    std::fs::remove_dir_all(&folder).unwrap();
}
