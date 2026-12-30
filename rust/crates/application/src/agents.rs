//! Hands selected new messages over to agents (ADR 0023): the queue between the rules and the targets.
use crate::{
    error::ApplicationResult,
    internal::{catch_panic, lock, or_cancelled},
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
    rules::{MailRule, RuleExecutionMode},
    storage::StorageResult,
};
use std::{
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::{Notify, broadcast};
use tokio_util::{sync::CancellationToken, task::TaskTracker};
use uuid::Uuid;

/// Time one target gets for one message; afterwards the result is unknown.
pub(crate) const DELIVERY_TIMEOUT: Duration = Duration::from_secs(30);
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

    fn check<'a>(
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
        if self.deps.store.seen_before(&message.key).await? {
            tracing::debug!(account = %account.id, rule = %rule.id, "a moved message is not new and is not handed over");
            return Ok(());
        }
        let now = self.deps.clock.now_utc();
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
        let case = HandoffCase {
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
        };
        if self.deps.store.add(case, message.key.clone(), content_identity(message)).await? {
            tracing::info!(account = %account.id, rule = %rule.id, ?state, reason, "message for an agent");
            self.wake.notify_one();
            let _ = self.changed.send(());
        }
        Ok(())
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
                Ok(Some(report)) => return Some(report),
                Ok(None) => {}
                Err(reason) => {
                    tracing::info!(%case, reason, "an agent could not read a message");
                    return None;
                }
            }
        }
        None
    }
}

impl AgentHandoffService {
    /// Every condition is checked again. `Ok(None)` when the case changed at the same moment.
    async fn read_once(&self, kind: &str, id: Uuid) -> Result<Option<HandoffReport>, &'static str> {
        let failed = |error: &dyn std::fmt::Display| {
            tracing::error!(%error, "the queue for agents could not be read");
            "Error"
        };
        let cases = self.deps.store.open_cases().await.map_err(|e| failed(&e))?;
        let mut case = cases.into_iter().find(|c| c.id == id).ok_or("Unknown")?;
        let state = case.state;
        let configuration = self.deps.configuration_store.load().await.map_err(|e| failed(&e))?;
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
        let report = HandoffReport { target_id: target.id, content: case.content.clone().ok_or("Unknown")? };
        if state != HandoffState::Read {
            // Stored first: what an agent got is never shown as unread.
            (case.state, case.reason, case.next_attempt_utc) = (HandoffState::Read, None, now);
            if !self.deps.store.update(case, state).await.map_err(|e| failed(&e))? {
                return Ok(None);
            }
            tracing::info!(case = %id, "an agent read a message");
            self.wake.notify_one();
            let _ = self.changed.send(());
        }
        Ok(Some(report))
    }
}

/// The only data that leaves the application.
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
