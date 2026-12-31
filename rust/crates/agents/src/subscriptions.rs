//! Subscriptions to the event and the delivery of events to them.
//!
//! Log lines never contain an address, a key, a signature or the content of an event.

use crate::{
    callback::{Request, Transport, belongs_to_openai, parse_url},
    mcp::EVENT,
    random_hex, signing,
};
use chrono::{DateTime, SecondsFormat};
use futures_util::future::join_all;
use mailmonitor_core::{
    agents::{HandoffError, Handover},
    clock::Clock,
    secrets::{SecretReference, SecretStore},
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    sync::{Arc, Mutex, MutexGuard, PoisonError, Weak},
    time::Duration,
};
use subtle::ConstantTimeEq;
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;
use url::Url;
use uuid::Uuid;
use zeroize::Zeroizing;

const HOUR: i64 = 3600;
const DAY: i64 = 24 * HOUR;
/// Granted when the client asks for no expiry, for nothing, or for more.
const MAX_LIFETIME: i64 = DAY;
const MIN_LIFETIME: i64 = 600;
/// How long a successful check of a callback address holds.
const VERIFIED_FOR: i64 = DAY;
/// How long the previous key signs too after it was replaced.
const OLD_KEY_FOR: i64 = 600;
const MAX_SUBSCRIPTIONS: usize = 20;
/// Calls to addresses that are not verified yet, per hour.
const MAX_CHALLENGES: usize = 20;

#[derive(Clone, Serialize, Deserialize)]
struct Subscription {
    id: String,
    url: String,
    target: Uuid,
    key: String,
    /// The key before the last change and until when it still signs.
    previous: Option<(String, i64)>,
    expires: i64,
    verified: i64,
}

/// An answer to the client with a JSON-RPC error.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct Refusal {
    pub code: i32,
    pub message: &'static str,
    pub reason: &'static str,
}

fn invalid(reason: &'static str) -> Refusal {
    Refusal { code: -32602, message: "invalid subscription", reason }
}

/// Code and name as ChatGPT documents them.
fn callback_error(reason: &'static str) -> Refusal {
    Refusal { code: -32015, message: "CallbackEndpointError", reason }
}

/// What is saved. Subscriptions from before the handover was last turned on do not count.
#[derive(Serialize, Deserialize)]
struct Saved {
    session: Uuid,
    list: Vec<Subscription>,
}

/// The saved form of no subscriptions.
pub(crate) const NOTHING: &[u8] = b"[]";

fn forbidden() -> Refusal {
    Refusal { code: -32024, message: "Forbidden", reason: "not_allowed" }
}

struct Wanted {
    url: Url,
    profile: String,
}

/// How one delivery ended.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Outcome {
    /// The receiver took the event, which does not say that an agent acted on it.
    Accepted,
    /// The receiver does not exist any more (410), or the subscription ended meanwhile.
    Gone,
    Failed,
}

pub(crate) struct Subscriptions {
    clock: Arc<dyn Clock>,
    transport: Arc<dyn Transport>,
    storage: (Arc<dyn SecretStore>, SecretReference),
    /// New each time the handover is turned on.
    session: Uuid,
    /// Set at the end; stops what is being sent.
    pub ended: CancellationToken,
    active: Mutex<Vec<Subscription>>,
    /// Targets that can be watched; `None` after the end.
    allowed: Mutex<Option<HashSet<Uuid>>>,
    challenges: Mutex<Vec<i64>>,
    /// Everything that saves runs one after the other.
    changes: tokio::sync::Mutex<()>,
    changed: broadcast::Sender<()>,
}

impl Drop for Subscriptions {
    fn drop(&mut self) {
        self.ended.cancel();
    }
}

fn locked<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Subscriptions {
    /// `None` when the saved subscriptions are damaged. Nothing can be watched before [`Self::allow`].
    pub fn open(
        clock: Arc<dyn Clock>,
        transport: Arc<dyn Transport>,
        storage: (Arc<dyn SecretStore>, SecretReference),
        saved: &[u8],
        session: Uuid,
        changed: broadcast::Sender<()>,
    ) -> Option<Self> {
        let saved = match saved {
            NOTHING => vec![],
            _ => serde_json::from_slice::<Saved>(saved).ok().map(|s| if s.session == session { s.list } else { vec![] })?,
        };
        Some(Self {
            clock,
            transport,
            storage,
            session,
            ended: CancellationToken::new(),
            active: Mutex::new(saved),
            allowed: Mutex::new(Some(HashSet::new())),
            challenges: Mutex::default(),
            changes: tokio::sync::Mutex::default(),
            changed,
        })
    }

    #[cfg(test)]
    pub fn changes(&self) -> broadcast::Receiver<()> {
        self.changed.subscribe()
    }

    fn now(&self) -> i64 {
        self.clock.now_utc().timestamp()
    }

    /// The subscriptions that have not expired.
    fn lock(&self) -> MutexGuard<'_, Vec<Subscription>> {
        let now = self.now();
        let mut active = locked(&self.active);
        active.retain(|s| s.expires > now);
        active
    }

    /// Reports each subscription that expires, which nothing else would notice. Runs until the end, or until
    /// nobody else uses the subscriptions.
    pub async fn report_expired(subscriptions: Weak<Self>) {
        let Some((mut changed, ended)) = subscriptions.upgrade().map(|s| (s.changed.subscribe(), s.ended.clone())) else {
            return;
        };
        loop {
            let Some((now, next)) = subscriptions.upgrade().map(|s| (s.now(), s.lock().iter().map(|s| s.expires).min())) else {
                return;
            };
            let wait = async {
                match next {
                    // Not longer, because the clock of the computer can change.
                    Some(at) => tokio::time::sleep(Duration::from_secs((at - now).clamp(1, HOUR / 4) as u64)).await,
                    None => std::future::pending().await,
                }
            };
            let expired = tokio::select! {
                () = ended.cancelled() => return,
                event = changed.recv() => match event {
                    Err(broadcast::error::RecvError::Closed) => return,
                    _ => false,
                },
                () = wait => true,
            };
            let Some(this) = subscriptions.upgrade().filter(|_| expired) else { continue };
            if next.is_some_and(|at| at <= this.now()) {
                tracing::info!("an agent no longer watches: its subscription expired");
                let _ = this.changed.send(());
            }
        }
    }

    async fn save(&self, list: &[Subscription]) -> Result<(), Refusal> {
        let refusal = Refusal { code: -32603, message: "internal error", reason: "storage" };
        let data = match list {
            [] => Ok(NOTHING.to_vec()),
            _ => serde_json::to_vec(&Saved { session: self.session, list: list.to_vec() }),
        };
        let Ok(data) = data.map(Zeroizing::new) else { return Err(refusal) };
        self.storage.0.update(&self.storage.1, &data).await.map_err(|error| {
            tracing::error!(%error, "the subscriptions of agents could not be saved");
            refusal
        })
    }

    pub fn is_empty(&self) -> bool {
        self.lock().is_empty()
    }

    pub fn is_watched(&self, target: Uuid) -> bool {
        self.lock().iter().any(|s| s.target == target)
    }

    /// Only these targets can be watched; other subscriptions end.
    pub async fn allow(&self, targets: HashSet<Uuid>) {
        if locked(&self.allowed).as_ref() == Some(&targets) {
            return;
        }
        *locked(&self.allowed) = Some(targets.clone());
        // After a subscription that is just being created; it sees the new targets.
        let _one = self.changes.lock().await;
        let rest = {
            let mut active = self.lock();
            let before = active.len();
            active.retain(|s| targets.contains(&s.target));
            (active.len() < before).then(|| active.clone())
        };
        if let Some(rest) = rest {
            let _ = self.save(&rest).await;
            let _ = self.changed.send(());
        }
    }

    /// Ends every subscription for good; nothing is saved afterwards.
    pub async fn end(&self) {
        self.ended.cancel();
        *locked(&self.allowed) = None;
        self.lock().clear();
        let _one = self.changes.lock().await;
        self.lock().clear();
        let _ = self.save(&[]).await;
        let _ = self.changed.send(());
    }

    fn may_watch(&self, profile: &str) -> Result<Uuid, Refusal> {
        let allowed = locked(&self.allowed);
        let target = Uuid::try_parse(profile).ok().filter(|id| allowed.as_ref().is_some_and(|a| a.contains(id)));
        target.ok_or(forbidden())
    }

    /// The answer to `events/subscribe`: creates the subscription or prolongs the same one.
    pub async fn subscribe(&self, params: &Value) -> Result<Value, Refusal> {
        let wanted = parse(params)?;
        let key = params["delivery"]["secret"].as_str().filter(|s| signing::key(s).is_some()).ok_or(invalid("secret"))?;
        let lifetime = match params.get("ttlMs") {
            None | Some(Value::Null) => MAX_LIFETIME,
            Some(ms) => {
                let seconds = ms.as_u64().ok_or(invalid("ttlMs"))? / 1000;
                i64::try_from(seconds).unwrap_or(i64::MAX).clamp(MIN_LIFETIME, MAX_LIFETIME)
            }
        };
        let target = self.may_watch(&wanted.profile)?;

        let _one = self.changes.lock().await;
        // Access may have been withdrawn while others were handled; nobody is contacted then.
        self.may_watch(&wanted.profile)?;
        let id = subscription_id(&wanted.url, target);
        let (known, verified) = {
            let active = self.lock();
            let known = active.iter().any(|s| s.id == id);
            if active.len() >= MAX_SUBSCRIPTIONS && !known {
                return Err(Refusal { code: -32025, message: "ResourceExhausted", reason: "subscriptions" });
            }
            let verified = active.iter().filter(|s| s.url == wanted.url.as_str()).map(|s| s.verified).max();
            (known, verified.filter(|v| v + VERIFIED_FOR > self.now()))
        };
        let verified = match verified {
            Some(time) => time,
            None => {
                self.verify(&wanted.url, key, &id).await?;
                self.now()
            }
        };
        // Access may have been withdrawn during the verification.
        self.may_watch(&wanted.profile)?;

        let now = self.now();
        let mut list = self.lock().clone();
        let old = list.iter().position(|s| s.id == id).map(|at| list.remove(at));
        let previous = old.and_then(|o| if o.key == key { o.previous } else { Some((o.key, now + OLD_KEY_FOR)) });
        let expires = now + lifetime;
        list.push(Subscription {
            id: id.clone(),
            url: wanted.url.into(),
            target,
            key: key.to_owned(),
            previous: previous.filter(|(_, until)| *until > now),
            expires,
            verified,
        });
        self.save(&list).await?;
        let kept = {
            // Both locks, so that a withdrawal cannot be overtaken.
            let allowed = locked(&self.allowed);
            let kept = allowed.as_ref().is_some_and(|a| a.contains(&target));
            if kept {
                *locked(&self.active) = list;
            }
            kept
        };
        if !kept {
            // Nothing of the refused subscription stays saved.
            let rest = self.lock().clone();
            self.save(&rest).await?;
            return Err(forbidden());
        }
        tracing::info!(%target, prolonged = known, "an agent watches a target");
        let _ = self.changed.send(());
        Ok(json!({
            "id": id,
            "refreshBefore": iso(expires),
            "cursor": null,
            // Events are not kept, so a position from earlier cannot be continued.
            "truncated": params.get("cursor").is_some_and(|c| !c.is_null())
        }))
    }

    /// The answer to `events/unsubscribe`. Repeating it is no error.
    pub async fn unsubscribe(&self, params: &Value) -> Result<Value, Refusal> {
        let wanted = parse(params)?;
        let Ok(target) = Uuid::try_parse(&wanted.profile) else { return Ok(json!({})) };
        self.remove(&subscription_id(&wanted.url, target)).await?;
        Ok(json!({}))
    }

    /// The delivery ends at once, even if saving fails.
    async fn remove(&self, id: &str) -> Result<(), Refusal> {
        let _one = self.changes.lock().await;
        let rest = {
            let mut active = self.lock();
            let before = active.len();
            active.retain(|s| s.id != id);
            (active.len() < before).then(|| active.clone())
        };
        let Some(rest) = rest else { return Ok(()) };
        tracing::info!("an agent no longer watches a target");
        let _ = self.changed.send(());
        self.save(&rest).await
    }

    /// Sends a signed single-use challenge. The address counts as verified only when it returns the challenge.
    async fn verify(&self, url: &Url, key: &str, id: &str) -> Result<(), Refusal> {
        let now = self.now();
        {
            let mut challenges = locked(&self.challenges);
            challenges.retain(|t| t + HOUR > now);
            if challenges.len() >= MAX_CHALLENGES {
                return Err(Refusal { code: -32025, message: "ResourceExhausted", reason: "verifications" });
            }
            challenges.push(now);
        }
        let random = || random_hex::<32>().map_err(|_| Refusal { code: -32603, message: "internal error", reason: "random" });
        let challenge = random()?;
        let body = json!({ "type": "verification", "challenge": challenge }).to_string().into_bytes();
        let message = format!("msg_verification_{}", &random()?[..32]);
        let mut request = self.signed(url.clone(), &[key], id, &message, body).ok_or(invalid("secret"))?;
        request.read_answer = true;
        let answer = tokio::select! {
            answer = self.transport.post(request) => answer,
            _ = self.ended.cancelled() => return Err(forbidden()),
        };
        let result = match answer {
            Err(failure) => Err(failure.reason()),
            Ok(a) if !(200..300).contains(&a.status) => Err("http_error"),
            Ok(a) => {
                let echo = serde_json::from_slice::<Value>(&a.body).ok();
                let echo = echo.as_ref().and_then(|v| v["challenge"].as_str()).unwrap_or_default();
                if bool::from(echo.as_bytes().ct_eq(challenge.as_bytes())) { Ok(()) } else { Err("challenge_failed") }
            }
        };
        let failure = result.err();
        tracing::info!(openai = belongs_to_openai(url), failure, "the callback address of an agent was checked");
        result.map_err(callback_error)
    }

    fn signed(&self, url: Url, keys: &[&str], subscription: &str, message: &str, body: Vec<u8>) -> Option<Request> {
        let timestamp = u64::try_from(self.now()).ok()?;
        let headers = vec![
            ("content-type", "application/json".to_owned()),
            ("webhook-id", message.to_owned()),
            ("webhook-timestamp", timestamp.to_string()),
            ("webhook-signature", signing::sign(keys, message, timestamp, &body)?),
            ("x-mcp-subscription-id", subscription.to_owned()),
        ];
        Some(Request { url, headers, body, read_answer: false })
    }

    /// Notifies every subscriber of the target of a case, once. It succeeds when at least one took the event.
    /// A repetition has the same event ID, so that the receiver recognizes it; another `announcement` is a new event.
    pub async fn publish(&self, target: Uuid, case: Uuid, announcement: u32) -> Result<Handover, HandoffError> {
        let matching: Vec<_> = self.lock().iter().filter(|s| s.target == target).cloned().collect();
        let event = format!("evt_{}_{announcement}", case.simple());
        let body = json!({
            "eventId": event,
            "name": EVENT,
            "timestamp": iso(self.now()),
            "data": { "case_id": case.to_string(), "profile_id": target.to_string() },
            "cursor": null
        })
        .to_string()
        .into_bytes();
        // At the same time, so that a dead receiver does not delay the others.
        let outcomes = join_all(matching.iter().map(|s| self.deliver(s, &event, &body))).await;
        tracing::info!(
            %case,
            subscribers = outcomes.len(),
            accepted = outcomes.iter().filter(|o| **o == Outcome::Accepted).count(),
            "agents were notified"
        );
        if outcomes.contains(&Outcome::Accepted) {
            Ok(Handover::Notified)
        } else if outcomes.contains(&Outcome::Failed) {
            Err(HandoffError::NotSent)
        } else {
            Err(HandoffError::NotWatched)
        }
    }

    async fn deliver(&self, to: &Subscription, event: &str, body: &[u8]) -> Outcome {
        let now = self.now();
        let mut keys = vec![to.key.as_str()];
        keys.extend(to.previous.iter().filter(|(_, until)| *until > now).map(|(old, _)| old.as_str()));
        let request = parse_url(&to.url).and_then(|url| self.signed(url, &keys, &to.id, event, body.to_vec()));
        let Some(request) = request else { return Outcome::Failed };
        match self.transport.post(request).await {
            Ok(a) if (200..300).contains(&a.status) => Outcome::Accepted,
            Ok(a) if a.status == 410 => {
                let _ = self.remove(&to.id).await;
                Outcome::Gone
            }
            Ok(a) => {
                tracing::warn!(status = a.status, "an agent could not be notified");
                Outcome::Failed
            }
            Err(failure) => {
                tracing::warn!(reason = failure.reason(), "an agent could not be notified");
                Outcome::Failed
            }
        }
    }
}

/// ISO 8601 in UTC, in whole seconds.
fn iso(seconds: i64) -> String {
    DateTime::from_timestamp(seconds, 0).unwrap_or_default().to_rfc3339_opts(SecondsFormat::Secs, true)
}

/// Everything that identifies a subscription. Unknown members of the request are ignored.
fn parse(params: &Value) -> Result<Wanted, Refusal> {
    if params["name"] != EVENT {
        return Err(invalid("name"));
    }
    if params["delivery"]["mode"] != "webhook" {
        return Err(invalid("delivery.mode"));
    }
    let arguments = params["arguments"].as_object().filter(|a| a.len() == 1).ok_or(invalid("arguments"))?;
    let profile = arguments.get("profile_id").and_then(Value::as_str).filter(|p| (1..=64).contains(&p.len()));
    Ok(Wanted {
        url: params["delivery"]["url"].as_str().and_then(parse_url).ok_or(invalid("delivery.url"))?,
        profile: profile.ok_or(invalid("arguments"))?.to_owned(),
    })
}

/// The same for the same address and target, also after a restart.
fn subscription_id(url: &Url, target: Uuid) -> String {
    // A JSON array keeps the parts apart whatever they contain.
    let identity = json!([url.as_str(), EVENT, { "profile_id": target.to_string() }]).to_string();
    let hash = Sha256::digest(identity.as_bytes());
    format!("sub_{}", hash[..16].iter().map(|b| format!("{b:02x}")).collect::<String>())
}
