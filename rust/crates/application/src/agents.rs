//! Hands selected new messages over to agents (ADR 0023): the queue between the rules and the targets.
use crate::{
    error::ApplicationResult,
    internal::{catch_panic, lock, or_cancelled},
    providers::MailProviderRegistry,
    rules::content_identity,
};
use async_trait::async_trait;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    accounts::AccountSettings,
    agents::{self, *},
    authentication::OAuthProviderRegistry,
    clock::Clock,
    configuration::{AppConfiguration, ConfigurationStore},
    messages::MessageSummary,
    providers::{ProviderCapabilities, ProviderErrorCategory},
    rules::{MailRule, RuleExecutionMode},
    storage::StorageResult,
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::{Notify, broadcast};
use tokio_util::{sync::CancellationToken, task::TaskTracker};
use uuid::Uuid;

/// Time one target gets for one message; afterwards the result is unknown.
pub(crate) const DELIVERY_TIMEOUT: Duration = Duration::from_secs(30);
/// Time for fetching a message from the mail server while an agent waits for it.
pub(crate) const FETCH_TIMEOUT: Duration = Duration::from_secs(45);
/// Pauses after a target certainly did not receive the message; the last one repeats until the case expires.
const RETRY_MINUTES: [i64; 4] = [1, 5, 30, 120];
/// Pause while nobody watches a target.
const WATCH_PAUSE: TimeDelta = TimeDelta::minutes(5);
/// Pause when the hourly limit of a target is reached.
const LIMIT_PAUSE: TimeDelta = TimeDelta::minutes(5);
/// Pause after the queue or the settings could not be read.
const FAILURE_PAUSE: Duration = Duration::from_secs(300);

pub struct AgentHandoffDependencies {
    pub configuration_store: Arc<dyn ConfigurationStore>,
    pub store: Arc<dyn HandoffStore>,
    pub registry: Arc<dyn OAuthProviderRegistry>,
    pub adapters: Vec<Arc<dyn HandoffTargetAdapter>>,
    /// For the text and the attachments, which are fetched from the mail server when an agent reads the message.
    pub providers: Arc<MailProviderRegistry>,
    pub parser: Arc<dyn HandoffMessageParser>,
    pub clock: Arc<dyn Clock>,
}

/// Every condition is checked when a message is offered and again before it is sent. "Sending" is stored before the target
/// is contacted: after a crash or a time limit a message is reported as unconfirmed and never sent twice.
pub struct AgentHandoffService {
    deps: AgentHandoffDependencies,
    wake: Notify,
    /// For the task that passes the settings on to the targets.
    settings: Notify,
    /// Loading and applying the settings is one step, so that older settings never replace newer ones.
    applying: tokio::sync::Mutex<()>,
    /// Messages are fetched one after the other. Counts them for every open case.
    fetching: tokio::sync::Mutex<HashMap<Uuid, u32>>,
    changed: broadcast::Sender<()>,
    lifetime: CancellationToken,
    worker: Mutex<Option<TaskTracker>>,
}

impl AgentHandoffService {
    pub fn new(deps: AgentHandoffDependencies) -> Arc<Self> {
        Arc::new(Self {
            deps,
            wake: Notify::new(),
            settings: Notify::new(),
            applying: Default::default(),
            fetching: Default::default(),
            changed: broadcast::channel(16).0,
            lifetime: CancellationToken::new(),
            worker: Mutex::default(),
        })
    }

    /// Starts sending. The worker sleeps without a timer while nothing waits.
    pub fn start(self: &Arc<Self>) {
        let mut worker = lock(&self.worker);
        if worker.is_some() || self.lifetime.is_cancelled() {
            return;
        }
        let tracker = TaskTracker::new();
        let me = self.clone();
        tracker.spawn(async move { me.work().await });
        let me = self.clone();
        tracker.spawn(async move { me.follow_settings().await });
        tracker.close();
        *worker = Some(tracker);
    }

    /// Cancels a running delivery (its result is then unknown) and waits for the worker.
    pub async fn stop(&self) {
        self.lifetime.cancel();
        let worker = lock(&self.worker).take();
        if let Some(worker) = worker {
            worker.wait().await;
        }
        for adapter in &self.deps.adapters {
            adapter.stop().await;
        }
    }

    /// Call after the settings, rules or accounts changed: messages that are no longer allowed are cancelled.
    pub fn refresh(&self) {
        self.settings.notify_one();
        self.wake.notify_one();
    }

    /// The queue or the history changed.
    pub fn subscribe(&self) -> broadcast::Receiver<()> {
        self.changed.subscribe()
    }

    /// Whether this build can send to targets of the kind.
    pub fn is_available(&self, kind: &str) -> bool {
        self.adapter(kind).is_some()
    }

    pub fn supports_account(&self, account: &AccountSettings) -> bool {
        agents::supports_account(account, &*self.deps.registry)
    }

    /// Newest first.
    pub async fn history(&self, limit: usize) -> StorageResult<Vec<HandoffCase>> {
        self.deps.store.history(limit).await
    }

    /// Notifies the agent once more of a message it did not read; `false` when the message no longer waits for that.
    pub async fn notify_again(&self, case: Uuid) -> StorageResult<bool> {
        let Some(mut case) = self.deps.store.open_cases().await?.into_iter().find(|c| c.id == case) else { return Ok(false) };
        (case.state, case.reason, case.next_attempt_utc) = (HandoffState::Waiting, None, self.deps.clock.now_utc());
        case.announcement += 1;
        let queued = self.deps.store.update(case, HandoffState::Notified).await?;
        self.wake.notify_one();
        let _ = self.changed.send(());
        Ok(queued)
    }

    fn adapter(&self, kind: &str) -> Option<&Arc<dyn HandoffTargetAdapter>> {
        self.deps.adapters.iter().find(|a| a.kind() == kind)
    }

    /// Whether a message of the account may be handed over with the rule, and to whom.
    pub fn check<'a>(
        &self,
        configuration: &'a AppConfiguration,
        account: &AccountSettings,
        rule: &MailRule,
    ) -> Result<&'a AgentTarget, HandoffBlock> {
        agents::check(&configuration.agents, account, rule, |a| self.supports_account(a), |kind| self.is_available(kind))
    }

    /// Takes over a new message that matched a rule. A failure is logged only: it must not disturb the other rules.
    pub async fn offer(
        &self,
        configuration: &AppConfiguration,
        account: &AccountSettings,
        rule: &MailRule,
        message: &MessageSummary,
    ) {
        let Some(handoff) = rule.agent_handoff.as_ref().filter(|_| configuration.agents.enabled) else { return };
        if let Err(error) = self.offer_core(configuration, account, rule, handoff.target_id, message).await {
            tracing::error!(account = %account.id, rule = %rule.id, %error, "a message could not be queued for an agent");
        }
    }

    async fn offer_core(
        &self,
        configuration: &AppConfiguration,
        account: &AccountSettings,
        rule: &MailRule,
        target_id: Uuid,
        message: &MessageSummary,
    ) -> ApplicationResult<()> {
        let now = self.deps.clock.now_utc();
        if self.deps.store.seen_before(&message.key).await? {
            tracing::debug!(account = %account.id, rule = %rule.id, "a moved message is not new and is not handed over");
            return Ok(());
        }
        let too_old = message.received_utc.is_some_and(|received| now - received > MAX_MESSAGE_AGE);
        let (state, reason) = if rule.mode == RuleExecutionMode::Simulation {
            (HandoffState::Simulated, None)
        } else if let Err(block) = self.check(configuration, account, rule) {
            (HandoffState::Skipped, Some(block.code()))
        } else if too_old {
            (HandoffState::Skipped, Some(reasons::TOO_OLD))
        } else if self.deps.store.open_cases().await?.len() >= MAX_WAITING {
            (HandoffState::Skipped, Some(reasons::QUEUE_FULL))
        } else {
            (HandoffState::Waiting, None)
        };
        let case = self.case(configuration, account, rule, target_id, message, state, reason);
        if self.deps.store.add(case, message.key.clone(), content_identity(message)).await? {
            tracing::info!(account = %account.id, rule = %rule.id, ?state, reason, "message for an agent");
            self.wake.notify_one();
            let _ = self.changed.send(());
        }
        Ok(())
    }

    /// Hands over a message that the user selected and confirmed for this rule. It need not be new, and it may have been
    /// handed over before. Everything else is checked as for a new message. `false` when it was not queued.
    pub async fn offer_selected(
        &self,
        configuration: &AppConfiguration,
        account: &AccountSettings,
        rule: &MailRule,
        message: &MessageSummary,
    ) -> bool {
        let queued = async {
            let Ok(target) = self.check(configuration, account, rule) else { return Ok(false) };
            if self.deps.store.open_cases().await?.len() >= MAX_WAITING {
                return Ok(false);
            }
            let case = self.case(configuration, account, rule, target.id, message, HandoffState::Waiting, None);
            self.deps.store.add_again(case, message.key.clone(), content_identity(message)).await
        };
        match queued.await {
            Ok(true) => {
                tracing::info!(account = %account.id, rule = %rule.id, "message for an agent, selected by the user");
                self.wake.notify_one();
                let _ = self.changed.send(());
                true
            }
            Ok(false) => false,
            Err(error) => {
                tracing::error!(account = %account.id, rule = %rule.id, %error, "a message could not be queued for an agent");
                false
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn case(
        &self,
        configuration: &AppConfiguration,
        account: &AccountSettings,
        rule: &MailRule,
        target_id: Uuid,
        message: &MessageSummary,
        state: HandoffState,
        reason: Option<&str>,
    ) -> HandoffCase {
        let now = self.deps.clock.now_utc();
        HandoffCase {
            id: Uuid::new_v4(),
            rule_id: rule.id,
            rule_name: rule.name.clone(),
            account_id: account.id,
            target_id,
            target_name: configuration.agents.target(target_id).map(|t| t.name.clone()).unwrap_or_default(),
            created_utc: now,
            state,
            reason: reason.map(str::to_owned),
            attempts: 0,
            announcement: 1,
            next_attempt_utc: now,
            consent: configuration.agents.consent(account, rule).filter(|_| state == HandoffState::Waiting).unwrap_or_default(),
            content: (state == HandoffState::Waiting).then(|| content(message)),
        }
    }

    async fn work(&self) {
        while !self.lifetime.is_cancelled() {
            let pause = match catch_panic(self.process()).await {
                Some(Ok(next)) => next.map(|at| (at - self.deps.clock.now_utc()).to_std().unwrap_or_default()),
                failure => {
                    let error = failure.and_then(Result::err).map(|e| e.to_string()).unwrap_or_else(|| "panic".to_owned());
                    tracing::error!(error, "the queue for agents could not be processed");
                    Some(FAILURE_PAUSE)
                }
            };
            let sleep = async {
                match pause {
                    Some(pause) => tokio::time::sleep(pause).await,
                    None => std::future::pending().await,
                }
            };
            tokio::select! {
                _ = self.lifetime.cancelled() => {}
                _ = self.wake.notified() => {}
                _ = sleep => {}
            }
        }
    }

    async fn apply_settings(&self) -> ApplicationResult<()> {
        let _one = self.applying.lock().await;
        let configuration = self.deps.configuration_store.load().await?;
        for adapter in &self.deps.adapters {
            adapter.configure(&configuration.agents).await;
        }
        Ok(())
    }

    /// Changed settings apply at once, also while the worker is sending.
    async fn follow_settings(&self) {
        while or_cancelled(&self.lifetime, self.settings.notified()).await.is_ok() {
            // The worker reports a failure and tries again.
            let _ = catch_panic(self.apply_settings()).await;
        }
    }

    /// Handles every open case once; the time when the next one is due.
    async fn process(&self) -> ApplicationResult<Option<DateTime<Utc>>> {
        self.apply_settings().await?;
        let mut next: Option<DateTime<Utc>> = None;
        for case in self.deps.store.open_cases().await? {
            if self.lifetime.is_cancelled() {
                break;
            }
            if let Some(due) = self.process_case(case).await? {
                next = Some(next.map_or(due, |n| n.min(due)));
            }
        }
        Ok(next)
    }

    /// The target of a case while everything still allows it, otherwise the reason code.
    fn allowed<'a>(&self, configuration: &'a AppConfiguration, case: &HandoffCase) -> Result<&'a AgentTarget, &'static str> {
        let account = configuration.accounts.iter().find(|a| a.id == case.account_id).ok_or(reasons::ACCOUNT_NOT_ALLOWED)?;
        let rule = configuration.rules.iter().find(|r| r.id == case.rule_id).ok_or(reasons::RULE_INACTIVE)?;
        let target = self.check(configuration, account, rule).map_err(HandoffBlock::code)?;
        // Given again in the meantime, perhaps for a changed rule: not for this message.
        if configuration.agents.consent(account, rule).as_ref() != Some(&case.consent) {
            return Err(reasons::CONSENT_CHANGED);
        }
        if target.id == case.target_id { Ok(target) } else { Err(reasons::TARGET_MISSING) }
    }

    /// The time when the case must be looked at again; `None` when it is closed.
    async fn process_case(&self, mut case: HandoffCase) -> ApplicationResult<Option<DateTime<Utc>>> {
        use HandoffState::*;
        if case.state == Sending {
            // Only this worker sends, so the application ended while sending.
            return self.close(case, Sending, Unconfirmed, Some(reasons::UNCONFIRMED)).await;
        }
        let state = case.state;
        // Read for every case: a consent may have been withdrawn while an earlier one was sent.
        let configuration = self.deps.configuration_store.load().await?;
        let now = self.deps.clock.now_utc();
        let expires = case.expires_utc();
        if state == Read {
            // The agent has it already; only repeating is still possible.
            let until = (case.next_attempt_utc + READ_AGAIN_FOR).min(expires);
            let allowed = now < until && self.allowed(&configuration, &case).is_ok();
            return if allowed { Ok(Some(until)) } else { self.close(case, state, Delivered, None).await };
        }
        let target = match self.allowed(&configuration, &case) {
            Ok(target) => target,
            Err(reason) => return self.close(case, state, Cancelled, Some(reason)).await,
        };
        if state == Notified {
            if now < expires {
                return Ok(Some(expires));
            }
            return self.close(case, state, Failed, Some(reasons::NOT_READ)).await;
        }
        if now >= expires {
            return self.close(case, Waiting, Cancelled, Some(reasons::EXPIRED)).await;
        }
        let (Some(content), Some(adapter)) = (case.content.clone(), self.adapter(&target.kind)) else {
            return self.close(case, Waiting, Failed, Some(reasons::TARGET_UNAVAILABLE)).await;
        };
        if case.next_attempt_utc > now {
            return Ok(Some(case.next_attempt_utc.min(expires)));
        }
        if self.deps.store.sent_since(target.id, now - TimeDelta::hours(1)).await? >= MAX_PER_TARGET_AND_HOUR {
            return Ok(Some((now + LIMIT_PAUSE).min(expires)));
        }

        (case.state, case.attempts, case.next_attempt_utc) = (Sending, case.attempts + 1, now);
        if !self.deps.store.update(case.clone(), Waiting).await? {
            return Ok(None);
        }
        match self.deliver(adapter, target, &case, &content).await {
            Ok(Handover::Complete) => self.close(case, Sending, Delivered, None).await,
            Ok(Handover::Notified) => {
                (case.state, case.reason) = (Notified, None);
                tracing::info!(case = %case.id, "an agent was notified of a message");
                // Without effect when the agent was so quick that it has read the message already.
                self.deps.store.update(case, Sending).await?;
                let _ = self.changed.send(());
                Ok(Some(expires))
            }
            Err(HandoffError::Refused) => self.close(case, Sending, Failed, Some(reasons::REFUSED)).await,
            Err(HandoffError::Unconfirmed) => self.close(case, Sending, Unconfirmed, Some(reasons::UNCONFIRMED)).await,
            Err(error @ (HandoffError::NotSent | HandoffError::NotWatched)) => {
                let index = (case.attempts as usize - 1).min(RETRY_MINUTES.len() - 1);
                let (pause, reason) = match error {
                    HandoffError::NotWatched => {
                        // Nobody was contacted.
                        case.attempts -= 1;
                        (WATCH_PAUSE, reasons::NOT_WATCHED)
                    }
                    _ => (TimeDelta::minutes(RETRY_MINUTES[index]), reasons::RETRY),
                };
                let due = self.deps.clock.now_utc() + pause;
                (case.state, case.reason, case.next_attempt_utc) = (Waiting, Some(reason.to_owned()), due);
                tracing::info!(case = %case.id, attempts = case.attempts, "an agent could not be reached; retried later");
                let stored = self.deps.store.update(case, Sending).await?;
                let _ = self.changed.send(());
                Ok(stored.then_some(due.min(expires)))
            }
        }
    }

    async fn deliver(
        &self,
        adapter: &Arc<dyn HandoffTargetAdapter>,
        target: &AgentTarget,
        case: &HandoffCase,
        content: &HandoffContent,
    ) -> Result<Handover, HandoffError> {
        let cancel = self.lifetime.child_token();
        let delivery =
            tokio::time::timeout(DELIVERY_TIMEOUT, adapter.deliver(target, case.id, case.announcement, content, &cancel));
        match catch_panic(or_cancelled(&self.lifetime, delivery)).await {
            Some(Ok(Ok(result))) => result,
            // Stopped, too slow or crashed: the target may have received the message.
            _ => Err(HandoffError::Unconfirmed),
        }
    }

    async fn close(
        &self,
        mut case: HandoffCase,
        from: HandoffState,
        state: HandoffState,
        reason: Option<&str>,
    ) -> ApplicationResult<Option<DateTime<Utc>>> {
        (case.state, case.reason) = (state, reason.map(str::to_owned));
        tracing::info!(case = %case.id, account = %case.account_id, rule = %case.rule_id, ?state, reason, "message for an agent");
        self.deps.store.update(case, from).await?;
        let _ = self.changed.send(());
        Ok(None)
    }
}

#[async_trait]
impl HandoffReader for AgentHandoffService {
    async fn read(&self, kind: &str, case: Uuid) -> Option<HandoffReport> {
        // Again when the state changed in between: the notification may just have been confirmed.
        for _ in 0..3 {
            match self.read_once(kind, case).await {
                Ok(Some(reading)) => {
                    let details = self.details(kind, case, &reading).await;
                    // Withdrawn while the message was fetched.
                    let Ok(()) = self.still_released(kind, case, &reading).await else { return None };
                    return Some(HandoffReport { target_id: reading.target_id, content: reading.content, details });
                }
                Ok(None) => {}
                Err(reason) => {
                    tracing::info!(%case, reason, "an agent could not read a message");
                    return None;
                }
            }
        }
        None
    }

    async fn read_attachment(&self, kind: &str, case: Uuid, index: usize) -> Option<AttachmentFile> {
        let file = async {
            let (_, reading) = self.released(kind, case).await?;
            if !reading.handoff.include_attachments || !reading.was_read {
                return Err("NotReleased");
            }
            let raw = self.fetch(case, &reading.account).await.ok_or("Unavailable")?;
            let parser = self.deps.parser.clone();
            let file = tokio::task::spawn_blocking(move || parser.attachment(&raw, index)).await;
            let file = file.ok().flatten().ok_or("Unavailable")?;
            self.still_released(kind, case, &reading).await.map(|()| file)
        };
        match file.await {
            Ok(file) => {
                tracing::info!(%case, index, "an agent read an attachment");
                Some(file)
            }
            Err(reason) => {
                tracing::info!(%case, index, reason, "an agent could not read an attachment");
                None
            }
        }
    }
}

/// A message that an agent may read at this moment.
struct Reading {
    target_id: Uuid,
    content: HandoffContent,
    handoff: RuleHandoff,
    account: AccountSettings,
    was_read: bool,
}

impl AgentHandoffService {
    /// Checks every condition again.
    async fn released(&self, kind: &str, id: Uuid) -> Result<(HandoffCase, Reading), &'static str> {
        let cases = self.deps.store.open_cases().await.map_err(|e| read_failed(&e))?;
        let case = cases.into_iter().find(|c| c.id == id).ok_or("Unknown")?;
        let state = case.state;
        let configuration = self.deps.configuration_store.load().await.map_err(|e| read_failed(&e))?;
        let target = self.allowed(&configuration, &case)?;
        let now = self.deps.clock.now_utc();
        let until = if state == HandoffState::Read { case.next_attempt_utc + READ_AGAIN_FOR } else { case.expires_utc() };
        // After an attempt whose answer was lost, the agent may have been notified.
        if (state == HandoffState::Waiting && case.attempts == 0) || target.kind != kind {
            return Err("Unknown");
        }
        if now >= until.min(case.expires_utc()) {
            return Err(reasons::EXPIRED);
        }
        let account = configuration.accounts.iter().find(|a| a.id == case.account_id);
        let rule = configuration.rules.iter().find(|r| r.id == case.rule_id);
        let reading = Reading {
            target_id: target.id,
            content: case.content.clone().ok_or("Unknown")?,
            handoff: rule.and_then(|r| r.agent_handoff.clone()).ok_or("Unknown")?,
            account: account.cloned().ok_or("Unknown")?,
            was_read: state == HandoffState::Read,
        };
        Ok((case, reading))
    }

    /// After a message was fetched, which takes time: nothing leaves the application when the user has just withdrawn it.
    async fn still_released(&self, kind: &str, case: Uuid, reading: &Reading) -> Result<(), &'static str> {
        let (_, now) = self.released(kind, case).await?;
        if now.handoff == reading.handoff { Ok(()) } else { Err(reasons::CONSENT_CHANGED) }
    }

    /// `Ok(None)` when the case changed at the same moment.
    async fn read_once(&self, kind: &str, id: Uuid) -> Result<Option<Reading>, &'static str> {
        let (mut case, reading) = self.released(kind, id).await?;
        if !reading.was_read {
            let (state, now) = (case.state, self.deps.clock.now_utc());
            // Stored first: what an agent got is never shown as unread.
            (case.state, case.reason, case.next_attempt_utc) = (HandoffState::Read, None, now);
            if !self.deps.store.update(case, state).await.map_err(|e| read_failed(&e))? {
                return Ok(None);
            }
            tracing::info!(case = %id, "an agent read a message");
            self.wake.notify_one();
            let _ = self.changed.send(());
        }
        Ok(Some(reading))
    }

    /// Text and list of attachments, as far as the rule passes them.
    async fn details(&self, kind: &str, case: Uuid, reading: &Reading) -> HandoffDetails {
        let (text, attachments) = (reading.handoff.include_text, reading.handoff.include_attachments);
        if !text && !attachments {
            return HandoffDetails::NotReleased;
        }
        let Some(raw) = self.fetch(case, &reading.account).await else { return HandoffDetails::Unavailable };
        let parser = self.deps.parser.clone();
        let read = move || {
            let mut body = parser.body(&raw, text, attachments)?;
            body.text = body.text.map(|text| mask_text(&text));
            Some(body)
        };
        match tokio::task::spawn_blocking(read).await {
            Ok(Some(body)) => {
                let attachments = body.attachments.as_ref().map(Vec::len);
                tracing::info!(%case, kind, text, attachments, "an agent read the content of a message");
                HandoffDetails::Released(body)
            }
            _ => {
                tracing::warn!(%case, "a message for an agent could not be read");
                HandoffDetails::Unavailable
            }
        }
    }

    /// The raw message from the mail server, which stays unchanged there. It is not stored.
    async fn fetch(&self, case: Uuid, account: &AccountSettings) -> Option<Vec<u8>> {
        let result = tokio::time::timeout(FETCH_TIMEOUT, or_cancelled(&self.lifetime, self.fetch_core(case, account)));
        match catch_panic(result).await {
            Some(Ok(Ok(raw))) => raw,
            _ => {
                tracing::warn!(%case, account = %account.id, "a message for an agent could not be fetched in time");
                None
            }
        }
    }

    fn has_message_id(&self, raw: &[u8], expected: &str) -> bool {
        let (found, expected) = (self.deps.parser.message_id(raw), comparable_id(expected));
        // The stored one may be shortened.
        found.is_some_and(|id| comparable_id(&id).starts_with(&expected))
    }

    async fn fetch_core(&self, case: Uuid, account: &AccountSettings) -> Option<Vec<u8>> {
        let mut fetches = self.fetching.lock().await;
        let open = self.deps.store.open_cases().await.ok()?;
        fetches.retain(|id, _| open.iter().any(|c| c.id == *id));
        let count = fetches.entry(case).or_default();
        if *count >= MAX_FETCHES_PER_CASE {
            tracing::warn!(%case, "an agent fetched a message too often");
            return None;
        }
        *count += 1;
        let places = self.deps.store.message_places(case).await.ok()?;
        let lease = self.deps.providers.acquire_provider(account).ok()?;
        let provider = lease.provider();
        if !provider.capabilities().has(ProviderCapabilities::RAW_MIME) {
            return None;
        }
        let cancel = self.lifetime.child_token();
        // Stops the transfer when the time is over.
        let _stop = cancel.clone().drop_guard();
        for place in places.iter().filter(|place| place.key.account_id == account.id) {
            if !is_queued_message(place) {
                tracing::warn!(%case, "the place of a message for an agent now belongs to another message");
                continue;
            }
            match provider.download_raw_message(&place.key, MAX_MESSAGE_BYTES as u64, &cancel).await {
                Ok(raw) if raw.len() > MAX_MESSAGE_BYTES => return None,
                Ok(raw) if place.message_id.as_ref().is_some_and(|id| !self.has_message_id(&raw, id)) => {
                    // A server may give the identifier of a deleted message to another one.
                    tracing::warn!(%case, "the server returned another message than the one for the agent");
                }
                Ok(raw) => return Some(raw),
                // Perhaps moved by the rule itself.
                Err(error) if error.category == ProviderErrorCategory::NotFound => {}
                Err(error) => {
                    tracing::info!(%case, category = ?error.category, "a message for an agent could not be fetched");
                    return None;
                }
            }
        }
        tracing::info!(%case, "a message for an agent is no longer on the server");
        None
    }
}

/// A server may give the identifier of a deleted message to another one, which then replaces it in the cache.
pub(crate) fn is_queued_message(place: &MessagePlace) -> bool {
    let from =
        place.sender_address.clone().map(|address| mailmonitor_core::messages::MailAddress { display_name: None, address });
    let message = MessageSummary {
        subject: place.subject.clone(),
        from,
        internet_message_id: place.message_id.clone(),
        ..MessageSummary::new(place.key.clone())
    };
    content_identity(&message).map(|key| key.provider_message_id) == place.queued_identity
}

/// Without the brackets and characters that the mail protocols clean differently.
fn comparable_id(id: &str) -> String {
    id.chars().filter(|c| c.is_ascii_graphic() && !matches!(c, '<' | '>')).collect()
}

fn read_failed(error: &dyn std::fmt::Display) -> &'static str {
    tracing::error!(%error, "the queue for agents could not be read");
    "Error"
}

/// The data that is stored and leaves the application for every rule.
fn content(message: &MessageSummary) -> HandoffContent {
    let line = |text: &str| crate::rules::clean_line(text, 500).unwrap_or_default();
    let from = message.from.as_ref();
    HandoffContent {
        sender_name: line(from.and_then(|f| f.display_name.as_deref()).unwrap_or_default()),
        sender_address: line(from.map(|f| f.address.as_str()).unwrap_or_default()),
        subject: mask_secrets(&line(&message.subject)),
        received_utc: message.received_utc,
    }
}
