use super::*;
use crate::{
    signing,
    subscriptions::{Refusal, Subscriptions},
};
use mailmonitor_core::agents::{HandoffError, Handover};
use std::sync::Arc;
use tokio::sync::broadcast;

struct Bench {
    subscriptions: Arc<Subscriptions>,
    receiver: Arc<Receiver>,
    secrets: Arc<Secrets>,
    reference: SecretReference,
    clock: Arc<TestClock>,
    target: Uuid,
}

impl Bench {
    async fn new() -> Self {
        let secrets = Arc::new(Secrets::default());
        let reference = secrets.create(b"[]").await.unwrap();
        let (receiver, clock) = (Arc::new(Receiver::default()), Arc::new(TestClock::default()));
        let subscriptions = open(&secrets, &reference, &receiver, &clock).await;
        let bench = Self { subscriptions, receiver, secrets, reference, clock, target: Uuid::new_v4() };
        bench.allow().await;
        bench
    }
    /// Subscribes and drops the challenge from the received requests.
    async fn subscribed() -> Self {
        let b = Self::new().await;
        b.subscribe(&b.params(1)).await.unwrap();
        b.receiver.taken();
        b
    }
    async fn allow(&self) {
        self.subscriptions.allow([self.target].into()).await;
    }
    fn params(&self, key_byte: u8) -> Value {
        params(URL, self.target, &key(key_byte))
    }
    async fn subscribe(&self, params: &Value) -> Result<Value, Refusal> {
        self.subscriptions.subscribe(params).await
    }
    async fn reason(&self, params: &Value) -> (i32, &'static str) {
        let refusal = self.subscribe(params).await.unwrap_err();
        (refusal.code, refusal.reason)
    }
    async fn publish(&self) -> Result<Handover, HandoffError> {
        self.subscriptions.publish(self.target, Uuid::new_v4(), 1).await
    }
    /// The same storage opened again, as after a restart.
    async fn restart(&mut self) {
        self.subscriptions = open(&self.secrets, &self.reference, &self.receiver, &self.clock).await;
        self.allow().await;
    }
}

async fn open(
    secrets: &Arc<Secrets>,
    reference: &SecretReference,
    receiver: &Arc<Receiver>,
    clock: &Arc<TestClock>,
) -> Arc<Subscriptions> {
    let saved = secrets.read(reference).await.unwrap().unwrap();
    let storage = (secrets.clone() as Arc<dyn SecretStore>, reference.clone());
    Arc::new(Subscriptions::open(clock.clone(), receiver.clone(), storage, &saved, Uuid::nil(), broadcast::channel(4).0).unwrap())
}

fn signed_with(request: &Request, keys: &[&str]) -> bool {
    let time = header(request, "webhook-timestamp").parse().unwrap();
    signing::sign(keys, header(request, "webhook-id"), time, &request.body).as_deref()
        == Some(header(request, "webhook-signature"))
}

const NOTIFIED: Result<Handover, HandoffError> = Ok(Handover::Notified);
const NOT_WATCHED: Result<Handover, HandoffError> = Err(HandoffError::NotWatched);

#[tokio::test]
async fn the_callback_is_verified_with_a_signed_challenge() {
    let b = Bench::new().await;
    let answer = b.subscribe(&b.params(1)).await.unwrap();
    let requests = b.receiver.taken();
    assert_eq!(requests.len(), 1);
    assert!(body(&requests[0])["challenge"].as_str().unwrap().len() >= 32);
    assert!(header(&requests[0], "webhook-id").starts_with("msg_verification_"));
    assert_eq!(header(&requests[0], "x-mcp-subscription-id"), answer["id"]);
    assert!(signed_with(&requests[0], &[&key(1)]));
    assert!(b.subscriptions.is_watched(b.target) && !b.subscriptions.is_watched(Uuid::new_v4()));
}

#[tokio::test]
async fn an_unverified_callback_gets_no_subscription() {
    let b = Bench::new().await;
    b.receiver.wrong_challenge.store(true, SeqCst);
    assert_eq!(b.reason(&b.params(1)).await, (-32015, "challenge_failed"));
    b.receiver.wrong_challenge.store(false, SeqCst);
    for (result, reason) in [
        (Ok(302), "http_error"),
        (Ok(500), "http_error"),
        (Err(Failure::Timeout), "timeout"),
        (Err(Failure::ForbiddenAddress), "forbidden_address"),
    ] {
        b.receiver.next(&[result]);
        assert_eq!(b.reason(&b.params(1)).await, (-32015, reason));
    }
    b.receiver.taken();
    assert_eq!(b.publish().await, NOT_WATCHED);
    assert!(b.receiver.taken().is_empty());
}

#[tokio::test]
async fn invalid_requests_are_refused_without_a_call() {
    let b = Bench::new().await;
    for (path, value, reason) in [
        ("/name", json!("other.event"), "name"),
        ("/delivery/mode", json!("poll"), "delivery.mode"),
        ("/delivery/url", json!("http://callback.example/"), "delivery.url"),
        ("/delivery/url", json!("https://127.0.0.1/"), "delivery.url"),
        ("/delivery/secret", json!("whsec_c2hvcnQ="), "secret"),
        ("/delivery/secret", Value::Null, "secret"),
        ("/arguments", json!({}), "arguments"),
        ("/arguments", json!({ "profile_id": b.target.to_string(), "more": 1 }), "arguments"),
        ("/arguments/profile_id", json!(5), "arguments"),
    ] {
        let mut wrong = b.params(1);
        *wrong.pointer_mut(path).unwrap() = value;
        assert_eq!(b.reason(&wrong).await, (-32602, reason), "{path}");
    }
    let mut wrong = b.params(1);
    wrong["ttlMs"] = json!(-1);
    assert_eq!(b.reason(&wrong).await, (-32602, "ttlMs"));
    for profile in [Uuid::new_v4().to_string(), "somebody-else".into()] {
        let mut foreign = b.params(1);
        foreign["arguments"]["profile_id"] = json!(profile);
        assert_eq!(b.reason(&foreign).await, (-32024, "not_allowed"));
    }
    assert!(b.receiver.taken().is_empty());
}

#[tokio::test]
async fn an_event_is_signed_and_carries_only_identifiers() {
    let b = Bench::subscribed().await;
    let case = Uuid::new_v4();
    assert_eq!(b.subscriptions.publish(b.target, case, 1).await, NOTIFIED);
    b.clock.pass(5);
    assert_eq!(b.subscriptions.publish(b.target, case, 1).await, NOTIFIED);
    let requests = b.receiver.taken();
    let sent = body(&requests[0]);
    let expected = json!({
        "eventId": sent["eventId"], "name": "mailmonitor.rule_matched", "timestamp": "2027-01-15T08:00:00Z",
        "data": { "case_id": case.to_string(), "profile_id": b.target.to_string() }, "cursor": null
    });
    assert_eq!(sent, expected);
    assert_eq!(header(&requests[0], "webhook-id"), sent["eventId"]);
    assert_eq!(header(&requests[0], "content-type"), "application/json");
    assert!(requests.iter().all(|r| signed_with(r, &[&key(1)])));
    assert_eq!(sent["eventId"], body(&requests[1])["eventId"], "the receiver recognizes a repetition");
}

#[tokio::test]
async fn the_result_tells_whether_repeating_helps() {
    let b = Bench::subscribed().await;
    assert_eq!(b.subscriptions.publish(Uuid::new_v4(), Uuid::new_v4(), 1).await, NOT_WATCHED);
    for failure in [Ok(503), Ok(302), Err(Failure::Timeout), Err(Failure::Tls)] {
        b.receiver.next(&[failure]);
        assert_eq!(b.publish().await, Err(HandoffError::NotSent));
    }
    // One of two receivers is enough.
    b.subscribe(&params("https://callback.example/other", b.target, &key(1))).await.unwrap();
    b.receiver.next(&[Ok(500)]);
    assert_eq!(b.publish().await, NOTIFIED);
}

#[tokio::test]
async fn a_receiver_that_is_gone_loses_its_subscription() {
    let mut b = Bench::subscribed().await;
    b.receiver.next(&[Ok(410)]);
    assert_eq!(b.publish().await, NOT_WATCHED);
    assert!(!b.subscriptions.is_watched(b.target));
    b.restart().await;
    assert!(!b.subscriptions.is_watched(b.target));
}

#[tokio::test]
async fn subscribing_again_prolongs_the_same_subscription() {
    let b = Bench::new().await;
    let first = b.subscribe(&b.params(1)).await.unwrap();
    b.clock.pass(3600);
    let mut again = b.params(1);
    again["cursor"] = json!("from-elsewhere");
    let second = b.subscribe(&again).await.unwrap();
    assert_eq!(first["id"], second["id"]);
    assert_eq!(
        (&first["refreshBefore"], &second["refreshBefore"]),
        (&json!("2027-01-16T08:00:00Z"), &json!("2027-01-16T09:00:00Z"))
    );
    assert_eq!((&second["cursor"], &second["truncated"]), (&Value::Null, &json!(true)));
    assert_eq!(b.receiver.taken().len(), 1, "one challenge is enough for the address");
    b.publish().await.unwrap();
    assert_eq!(b.receiver.taken().len(), 1);
}

#[tokio::test]
async fn the_check_of_the_address_does_not_hold_forever() {
    let b = Bench::subscribed().await;
    b.clock.pass(23 * 3600);
    b.subscribe(&b.params(1)).await.unwrap();
    assert!(b.receiver.taken().is_empty());
    b.clock.pass(2 * 3600);
    b.subscribe(&b.params(1)).await.unwrap();
    assert_eq!(b.receiver.taken().len(), 1);
}

#[tokio::test]
async fn a_replaced_key_signs_along_for_a_short_time() {
    let b = Bench::subscribed().await;
    b.subscribe(&b.params(2)).await.unwrap();
    b.publish().await.unwrap();
    assert!(signed_with(&b.receiver.taken()[0], &[&key(2), &key(1)]));
    // Prolonging with the same key keeps the time limit of the old one.
    b.clock.pass(300);
    b.subscribe(&b.params(2)).await.unwrap();
    b.clock.pass(300);
    b.publish().await.unwrap();
    assert!(signed_with(&b.receiver.taken()[0], &[&key(2)]));
}

#[tokio::test]
async fn the_requested_time_is_granted_within_limits() {
    let b = Bench::new().await;
    for (requested, granted) in [
        (Value::Null, "2027-01-16T08:00:00Z"),
        (json!(3_600_000), "2027-01-15T09:00:00Z"),
        (json!(1), "2027-01-15T08:10:00Z"),
        (json!(u64::MAX), "2027-01-16T08:00:00Z"),
    ] {
        let mut wanted = b.params(1);
        wanted["ttlMs"] = requested;
        assert_eq!(b.subscribe(&wanted).await.unwrap()["refreshBefore"], granted);
    }
    b.clock.pass(24 * 3600 - 1);
    assert_eq!(b.publish().await, NOTIFIED);
    b.clock.pass(1);
    assert_eq!(b.publish().await, NOT_WATCHED);
}

#[tokio::test]
async fn subscriptions_survive_a_restart_and_unsubscribing_does_too() {
    let mut b = Bench::subscribed().await;
    b.restart().await;
    assert_eq!(b.publish().await, NOTIFIED);
    assert!(signed_with(&b.receiver.taken()[0], &[&key(1)]));
    for _ in 0..2 {
        assert_eq!(b.subscriptions.unsubscribe(&b.params(1)).await, Ok(json!({})));
    }
    b.restart().await;
    assert_eq!(b.publish().await, NOT_WATCHED);
}

#[tokio::test]
async fn a_removed_target_and_the_end_stop_everything_for_good() {
    for end in [false, true] {
        let mut b = Bench::subscribed().await;
        if end {
            b.subscriptions.end().await
        } else {
            b.subscriptions.allow([Uuid::new_v4()].into()).await
        }
        assert_eq!(b.publish().await, NOT_WATCHED);
        assert_eq!(b.reason(&b.params(1)).await, (-32024, "not_allowed"));
        assert!(b.receiver.taken().is_empty());
        b.restart().await;
        assert!(!b.subscriptions.is_watched(b.target));
    }
}

#[tokio::test]
async fn access_withdrawn_during_the_verification_wins() {
    let mut b = Bench::new().await;
    let wanted = b.params(1);
    let (answer, ()) = tokio::join!(b.subscribe(&wanted), b.subscriptions.end());
    assert_eq!(answer.unwrap_err().reason, "not_allowed");
    assert_eq!(b.receiver.taken().len(), 1, "the challenge was on its way");
    b.restart().await;
    assert!(!b.subscriptions.is_watched(b.target));
}

#[tokio::test]
async fn what_cannot_be_saved_is_not_active() {
    let b = Bench::new().await;
    b.secrets.broken.store(true, SeqCst);
    assert_eq!(b.reason(&b.params(1)).await, (-32603, "storage"));
    assert!(!b.subscriptions.is_watched(b.target));
    b.secrets.broken.store(false, SeqCst);
    b.subscribe(&b.params(1)).await.unwrap();
    b.secrets.broken.store(true, SeqCst);
    assert!(b.subscriptions.unsubscribe(&b.params(1)).await.is_err());
    assert!(!b.subscriptions.is_watched(b.target), "the delivery ends even so");
}

#[tokio::test]
async fn subscriptions_and_challenges_are_limited() {
    let b = Bench::new().await;
    let numbered = |n: &str| params(&format!("{URL}/{n}"), b.target, &key(1));
    for n in 0..20 {
        b.subscribe(&numbered(&n.to_string())).await.unwrap();
    }
    b.clock.pass(3600);
    assert_eq!(b.reason(&numbered("more")).await, (-32025, "subscriptions"));
    b.subscribe(&numbered("0")).await.unwrap();
    let b = Bench::new().await;
    b.receiver.wrong_challenge.store(true, SeqCst);
    for _ in 0..20 {
        assert_eq!(b.reason(&b.params(1)).await.1, "challenge_failed");
    }
    assert_eq!(b.reason(&b.params(1)).await, (-32025, "verifications"));
}

#[tokio::test]
async fn a_repeated_event_keeps_its_identifier() {
    let b = Bench::subscribed().await;
    let case = Uuid::new_v4();
    let mut ids = vec![];
    for announcement in [1, 1, 2] {
        b.receiver.next(&[Err(Failure::Timeout)]);
        assert_eq!(b.subscriptions.publish(b.target, case, announcement).await, Err(HandoffError::NotSent));
        let request = b.receiver.taken().remove(0);
        assert_eq!(body(&request)["eventId"], header(&request, "webhook-id"));
        ids.push(header(&request, "webhook-id").to_owned());
    }
    assert!(ids[0] == ids[1] && ids[1] != ids[2], "{ids:?}");
}

#[tokio::test]
async fn nothing_stays_saved_of_a_target_removed_while_it_is_subscribed() {
    for pause in 0..8 {
        let b = Bench::new().await;
        let remove = async {
            for _ in 0..pause {
                tokio::task::yield_now().await;
            }
            b.subscriptions.allow(Default::default()).await;
        };
        let params = b.params(1);
        let _ = tokio::join!(b.subscribe(&params), remove);
        assert!(!b.subscriptions.is_watched(b.target));
        assert_eq!(b.secrets.read(&b.reference).await.unwrap().unwrap(), b"[]", "after {pause}");
    }
}

#[tokio::test(start_paused = true)]
async fn an_expired_subscription_is_reported() {
    let b = Bench::subscribed().await;
    let mut changed = b.subscriptions.changes();
    let task = tokio::spawn(Subscriptions::report_expired(Arc::downgrade(&b.subscriptions)));
    tokio::time::sleep(std::time::Duration::from_secs(3600)).await;
    assert!(changed.try_recv().is_err() && b.subscriptions.is_watched(b.target));
    b.clock.pass(25 * 3600);
    tokio::time::timeout(std::time::Duration::from_secs(1000), changed.recv()).await.unwrap().unwrap();
    assert!(!b.subscriptions.is_watched(b.target));
    // Also when the subscriptions are dropped without their end.
    drop(b);
    task.await.unwrap();
}
