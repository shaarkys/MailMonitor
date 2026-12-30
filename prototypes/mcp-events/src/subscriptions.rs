//! Subscriptions to the event and the delivery of events to them.
//!
//! Log lines name only what happened. They never contain an address, a secret, a signature or the content of an event.

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use futures_util::future::join_all;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use subtle::ConstantTimeEq;
use url::Url;
use zeroize::Zeroizing;

use crate::callback::{Request, Transport, belongs_to_openai, parse_url};
use crate::cases::{Case, Clock, DEMO_PROFILE, Principal, random_hex};
use crate::server::{EVENT, Log};
use crate::{dpapi, signing};

const HOUR: u64 = 3600;
const DAY: u64 = 24 * HOUR;
/// Granted when the client asks for no expiry, for nothing, or for more.
const MAX_LIFETIME: u64 = DAY;
const MIN_LIFETIME: u64 = 600;
/// How long a successful check of a callback address holds.
const VERIFIED_FOR: u64 = DAY;
/// How long the previous secret signs too after it was replaced.
const OLD_SECRET_FOR: u64 = 600;
const MAX_SUBSCRIPTIONS: usize = 10;
/// Calls to addresses that are not verified yet, per hour.
const MAX_CHALLENGES: usize = 20;
/// Pauses before the repeated attempts.
const PAUSES: [Duration; 3] = [Duration::from_secs(2), Duration::from_secs(10), Duration::from_secs(60)];

#[derive(Clone, Serialize, Deserialize)]
struct Subscription {
    id: String,
    principal: String,
    url: String,
    profile_id: String,
    secret: String,
    /// The secret before the last change and until when it still signs.
    previous: Option<(String, u64)>,
    expires: u64,
    verified: u64,
}

/// Where the subscriptions survive a restart.
pub trait Vault: Send + Sync {
    /// `None` when nothing was saved yet.
    fn load(&self) -> Result<Option<Zeroizing<Vec<u8>>>, String>;
    fn save(&self, data: &[u8]) -> Result<(), String>;
}

/// A file encrypted by Windows for the current user.
pub struct EncryptedFile(pub PathBuf);

impl Vault for EncryptedFile {
    fn load(&self) -> Result<Option<Zeroizing<Vec<u8>>>, String> {
        match std::fs::read(&self.0) {
            Ok(data) => dpapi::unprotect(&data).map(Some).map_err(|_| "the file cannot be decrypted".into()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e.to_string()),
        }
    }

    fn save(&self, data: &[u8]) -> Result<(), String> {
        let data = dpapi::protect(data).map_err(|_| "encryption failed")?;
        if let Some(folder) = self.0.parent() {
            std::fs::create_dir_all(folder).map_err(|e| e.to_string())?;
        }
        let new = self.0.with_extension("new");
        std::fs::write(&new, data).and_then(|()| std::fs::rename(&new, &self.0)).map_err(|e| e.to_string())
    }
}

/// An answer to the client with a JSON-RPC error.
#[derive(Debug, PartialEq, Eq)]
pub struct Refusal {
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

/// One thing that happened. A repeated delivery uses the same value again.
#[derive(Clone)]
pub struct Event {
    id: String,
    time: SystemTime,
    owner: Principal,
    profile_id: String,
    case_id: String,
}

impl Event {
    pub fn new(case: &Case, time: SystemTime) -> Result<Self, String> {
        Ok(Self {
            id: format!("evt_{}", random_hex::<16>()?),
            time,
            owner: case.owner.clone(),
            profile_id: case.profile_id.clone(),
            case_id: case.id.clone(),
        })
    }

    fn body(&self) -> Vec<u8> {
        json!({
            "eventId": self.id,
            "name": EVENT,
            "timestamp": iso(seconds(self.time)),
            "data": { "case_id": self.case_id, "profile_id": self.profile_id },
            "cursor": null
        })
        .to_string()
        .into_bytes()
    }
}

/// How one delivery ended. `Accepted` says that the receiver took the event, not that an agent acted on it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Outcome {
    Accepted,
    /// The receiver does not want this event (410 or 413).
    Rejected,
    GaveUp,
    /// The subscription ended meanwhile.
    Stopped,
}

struct Wanted {
    url: Url,
    profile_id: String,
}

pub struct Subscriptions {
    clock: Clock,
    transport: Arc<dyn Transport>,
    vault: Arc<dyn Vault>,
    log: Log,
    active: Mutex<Vec<Subscription>>,
    challenges: Mutex<Vec<u64>>,
    allowed: AtomicBool,
    /// Subscribing and unsubscribing run one after the other.
    changes: tokio::sync::Mutex<()>,
}

impl Subscriptions {
    pub fn open(clock: Clock, transport: Arc<dyn Transport>, vault: Arc<dyn Vault>, log: Log) -> Result<Self, String> {
        let active = match vault.load()? {
            Some(data) => serde_json::from_slice(&data).map_err(|_| "the saved subscriptions are damaged")?,
            None => Vec::new(),
        };
        Ok(Self {
            clock,
            transport,
            vault,
            log,
            active: Mutex::new(active),
            challenges: Mutex::default(),
            allowed: AtomicBool::new(true),
            changes: tokio::sync::Mutex::default(),
        })
    }

    fn now(&self) -> u64 {
        seconds((self.clock)())
    }

    /// The subscriptions that have not expired.
    fn lock(&self) -> MutexGuard<'_, Vec<Subscription>> {
        let now = self.now();
        let mut active = self.active.lock().unwrap_or_else(PoisonError::into_inner);
        active.retain(|s| s.expires > now);
        active
    }

    fn save(&self, list: &[Subscription]) -> Result<(), Refusal> {
        let data = serde_json::to_vec(list).map(Zeroizing::new).map_err(|e| e.to_string());
        data.and_then(|d| self.vault.save(&d)).map_err(|_| {
            (self.log)("the subscriptions could not be saved");
            Refusal { code: -32603, message: "internal error", reason: "storage" }
        })
    }

    pub fn status(&self) -> Vec<String> {
        let now = self.now();
        self.lock().iter().map(|s| format!("profile {}, {} min left", s.profile_id, (s.expires - now) / 60)).collect()
    }

    /// Access was withdrawn: every subscription ends at once and new ones are refused until [`Self::allow`].
    pub async fn block(&self) -> Result<(), Refusal> {
        self.allowed.store(false, Ordering::SeqCst);
        self.lock().clear();
        // A subscription that is just being verified sees the refusal; what it saved is overwritten here.
        let _one = self.changes.lock().await;
        self.lock().clear();
        self.save(&[])
    }

    pub fn allow(&self) {
        self.allowed.store(true, Ordering::SeqCst);
    }

    fn may_watch(&self, profile_id: &str) -> Result<(), Refusal> {
        if self.allowed.load(Ordering::SeqCst) && profile_id == DEMO_PROFILE {
            return Ok(());
        }
        Err(Refusal { code: -32024, message: "Forbidden", reason: "not_allowed" })
    }

    /// The answer to `events/subscribe`: creates the subscription or prolongs the same one.
    pub async fn subscribe(&self, principal: &Principal, params: &Value) -> Result<Value, Refusal> {
        let wanted = parse(params)?;
        let secret = params["delivery"]["secret"].as_str().filter(|s| signing::key(s).is_some()).ok_or(invalid("secret"))?;
        let lifetime = match params.get("ttlMs") {
            None | Some(Value::Null) => MAX_LIFETIME,
            Some(ms) => (ms.as_u64().ok_or(invalid("ttlMs"))? / 1000).clamp(MIN_LIFETIME, MAX_LIFETIME),
        };
        self.may_watch(&wanted.profile_id)?;

        let _one = self.changes.lock().await;
        let id = subscription_id(principal, &wanted);
        let (known, verified) = {
            let active = self.lock();
            let mine = || active.iter().filter(|s| s.principal == principal.0);
            if mine().count() >= MAX_SUBSCRIPTIONS && !active.iter().any(|s| s.id == id) {
                return Err(Refusal { code: -32025, message: "ResourceExhausted", reason: "subscriptions" });
            }
            let verified = mine().filter(|s| s.url == wanted.url.as_str()).map(|s| s.verified).max();
            (active.iter().any(|s| s.id == id), verified.filter(|v| v + VERIFIED_FOR > self.now()))
        };
        let verified = match verified {
            Some(time) => time,
            None => {
                self.verify(&wanted.url, secret, &id).await?;
                self.now()
            }
        };
        // Access may have been withdrawn during the verification.
        self.may_watch(&wanted.profile_id)?;

        let now = self.now();
        let mut list = self.lock().clone();
        let old = list.iter().position(|s| s.id == id).map(|at| list.remove(at));
        let previous = old.and_then(|o| if o.secret == secret { o.previous } else { Some((o.secret, now + OLD_SECRET_FOR)) });
        let expires = now + lifetime;
        list.push(Subscription {
            id: id.clone(),
            principal: principal.0.clone(),
            url: wanted.url.into(),
            profile_id: wanted.profile_id,
            secret: secret.to_owned(),
            previous: previous.filter(|(_, until)| *until > now),
            expires,
            verified,
        });
        self.save(&list)?;
        {
            let mut active = self.lock();
            // Checked under the lock, so that `block` cannot be overtaken.
            if !self.allowed.load(Ordering::SeqCst) {
                return self.may_watch("").map(|()| Value::Null);
            }
            *active = list;
        }
        (self.log)(if known { "events/subscribe: subscription prolonged" } else { "events/subscribe: SUBSCRIBED" });
        Ok(json!({
            "id": id,
            "refreshBefore": iso(expires),
            "cursor": null,
            // Events are not kept, so a position from earlier cannot be continued.
            "truncated": params.get("cursor").is_some_and(|c| !c.is_null())
        }))
    }

    /// The answer to `events/unsubscribe`. Repeating it is no error.
    pub async fn unsubscribe(&self, principal: &Principal, params: &Value) -> Result<Value, Refusal> {
        let wanted = parse(params)?;
        let id = subscription_id(principal, &wanted);
        let _one = self.changes.lock().await;
        let (found, rest) = {
            let mut active = self.lock();
            let before = active.len();
            active.retain(|s| s.id != id);
            (active.len() < before, active.clone())
        };
        // The delivery has ended already, even if saving fails.
        self.save(&rest)?;
        (self.log)(if found { "events/unsubscribe: UNSUBSCRIBED" } else { "events/unsubscribe: there was no subscription" });
        Ok(json!({}))
    }

    /// Sends a signed single-use challenge. The address counts as verified only when it returns the challenge.
    async fn verify(&self, url: &Url, secret: &str, id: &str) -> Result<(), Refusal> {
        let now = self.now();
        {
            let mut challenges = self.challenges.lock().unwrap_or_else(PoisonError::into_inner);
            challenges.retain(|t| t + HOUR > now);
            if challenges.len() >= MAX_CHALLENGES {
                return Err(Refusal { code: -32025, message: "ResourceExhausted", reason: "verifications" });
            }
            challenges.push(now);
        }
        let random = || random_hex::<32>().map_err(|_| Refusal { code: -32603, message: "internal error", reason: "random" });
        let challenge = random()?;
        let body = json!({ "type": "verification", "challenge": challenge }).to_string().into_bytes();
        let mut request = self
            .signed(url.clone(), &[secret], id, &format!("msg_verification_{}", &random()?[..32]), body)
            .ok_or(invalid("secret"))?;
        request.read_answer = true;
        let result = match self.transport.post(request).await {
            Err(failure) => Err(failure.reason()),
            Ok(a) if !(200..300).contains(&a.status) => Err("http_error"),
            Ok(a) => {
                let echo = serde_json::from_slice::<Value>(&a.body).ok();
                let echo = echo.as_ref().and_then(|v| v["challenge"].as_str()).unwrap_or_default();
                if bool::from(echo.as_bytes().ct_eq(challenge.as_bytes())) { Ok(()) } else { Err("challenge_failed") }
            }
        };
        let openai = if belongs_to_openai(url) { "yes" } else { "no" };
        match result {
            Ok(()) => (self.log)(&format!("callback: verified (address of OpenAI: {openai})")),
            Err(reason) => (self.log)(&format!("callback: NOT verified, {reason} (address of OpenAI: {openai})")),
        }
        result.map_err(callback_error)
    }

    fn signed(&self, url: Url, secrets: &[&str], subscription: &str, message: &str, body: Vec<u8>) -> Option<Request> {
        let timestamp = self.now();
        let headers = vec![
            ("content-type", "application/json".to_owned()),
            ("webhook-id", message.to_owned()),
            ("webhook-timestamp", timestamp.to_string()),
            ("webhook-signature", signing::sign(secrets, message, timestamp, &body)?),
            ("x-mcp-subscription-id", subscription.to_owned()),
        ];
        Some(Request { url, headers, body, read_answer: false })
    }

    /// Delivers the event to every matching subscription of its owner. Nothing is sent when there is none.
    pub async fn publish(&self, event: &Event) -> Vec<Outcome> {
        let matching: Vec<String> = {
            let active = self.lock();
            let matches = |s: &&Subscription| s.principal == event.owner.0 && s.profile_id == event.profile_id;
            active.iter().filter(matches).map(|s| s.id.clone()).collect()
        };
        if matching.is_empty() {
            (self.log)("event: no subscription for this profile, nothing sent");
        }
        // At the same time, so that a dead receiver does not delay the others.
        join_all(matching.iter().map(|id| self.deliver(id, event))).await
    }

    async fn deliver(&self, id: &str, event: &Event) -> Outcome {
        let body = event.body();
        for attempt in 0..=PAUSES.len() {
            if attempt > 0 {
                tokio::time::sleep(PAUSES[attempt - 1]).await;
            }
            // Read again for every attempt: the subscription may have ended or got a new secret.
            let Some(request) = self.request_for(id, &event.id, &body) else {
                (self.log)("event: the subscription has ended, nothing more is sent");
                return Outcome::Stopped;
            };
            let problem = match self.transport.post(request).await {
                Ok(a) if (200..300).contains(&a.status) => {
                    (self.log)(&format!("event: ACCEPTED by the receiver (HTTP {})", a.status));
                    return Outcome::Accepted;
                }
                Ok(a) if matches!(a.status, 410 | 413) => {
                    (self.log)(&format!("event: rejected for good (HTTP {})", a.status));
                    return Outcome::Rejected;
                }
                Ok(a) => format!("HTTP {}", a.status),
                Err(failure) => failure.reason().to_owned(),
            };
            (self.log)(&format!("event: attempt {} of {} failed, {problem}", attempt + 1, PAUSES.len() + 1));
        }
        (self.log)("event: given up");
        Outcome::GaveUp
    }

    fn request_for(&self, id: &str, event: &str, body: &[u8]) -> Option<Request> {
        let now = self.now();
        let found = self.lock().iter().find(|s| s.id == id).cloned()?;
        let mut secrets = vec![found.secret.as_str()];
        if let Some((old, until)) = &found.previous
            && *until > now
        {
            secrets.push(old);
        }
        self.signed(parse_url(&found.url)?, &secrets, id, event, body.to_vec())
    }
}

fn seconds(time: SystemTime) -> u64 {
    time.duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs())
}

/// ISO 8601 in UTC, in whole seconds.
fn iso(seconds: u64) -> String {
    i64::try_from(seconds).ok().and_then(|s| jiff::Timestamp::from_second(s).ok()).unwrap_or_default().to_string()
}

/// Everything that identifies a subscription, besides the caller. Unknown members of the request are ignored.
fn parse(params: &Value) -> Result<Wanted, Refusal> {
    if params["name"] != EVENT {
        return Err(invalid("name"));
    }
    if params["delivery"]["mode"] != "webhook" {
        return Err(invalid("delivery.mode"));
    }
    let arguments = params["arguments"].as_object().filter(|a| a.len() == 1).ok_or(invalid("arguments"))?;
    let profile_id = arguments.get("profile_id").and_then(Value::as_str).filter(|p| (1..=64).contains(&p.len()));
    Ok(Wanted {
        url: params["delivery"]["url"].as_str().and_then(parse_url).ok_or(invalid("delivery.url"))?,
        profile_id: profile_id.ok_or(invalid("arguments"))?.to_owned(),
    })
}

/// The same for the same caller, address, event and filter, also after a restart.
fn subscription_id(principal: &Principal, wanted: &Wanted) -> String {
    // A JSON array keeps the parts apart whatever they contain.
    let identity = json!([principal.0, wanted.url.as_str(), EVENT, { "profile_id": wanted.profile_id }]).to_string();
    let hash = Sha256::digest(identity.as_bytes());
    format!("sub_{}", hash[..16].iter().map(|b| format!("{b:02x}")).collect::<String>())
}
