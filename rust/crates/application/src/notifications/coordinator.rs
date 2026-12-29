use super::{
    NewMailNotification, NotificationTextFormatter,
    text::{clean_sender, clean_text},
};
use crate::{
    error::{ApplicationError, ApplicationResult},
    internal::{HandlerRegistration, catch_panic, lock},
    rules::RuleAnnotations,
    sync::{SyncCompleted, SyncCompletedHandler, SyncEvents},
};
use chrono::{DateTime, Local, NaiveTime, Utc};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, palette},
    clock::Clock,
    configuration::{ConfigurationStore, GeneralSettings, sounds},
    messages::{MessageKey, MessageSummary},
    platform::{MAX_LISTED_MESSAGES, NewMailDetails, NewMailMessage, NotificationContent, NotificationService},
    providers::{MessageOperationKind, OperationState},
    rules::RuleAnnotation,
    storage::{LocalMessageState, MailboxCache},
};
use std::{
    collections::{HashMap, HashSet},
    sync::{Arc, Mutex, Weak},
};
use tokio_util::{sync::CancellationToken, task::TaskTracker};

const MAX_NOTIFIED_MESSAGES_PER_CYCLE: usize = 500;

/// True when the local time lies in [from, until), which may wrap midnight. Never when a bound is missing or both are
/// equal.
pub fn is_do_not_disturb_active(from: Option<NaiveTime>, until: Option<NaiveTime>, local_time: NaiveTime) -> bool {
    match (from, until) {
        (Some(from), Some(until)) if from < until => local_time >= from && local_time < until,
        (Some(from), Some(until)) if from > until => local_time >= from || local_time < until,
        _ => false,
    }
}

/// True when the latest operation marked the message read or moved it out of view and the server confirmed it or will
/// confirm it later. Failed and ambiguous operations do not count.
pub fn is_handled_by_operation(local: &LocalMessageState) -> bool {
    use MessageOperationKind as K;
    matches!(local.last_operation_state, Some(OperationState::Confirmed | OperationState::Pending))
        && matches!(
            local.last_operation_kind,
            Some(K::MarkRead | K::MoveToTrash | K::MoveToFolder | K::ReportSpam | K::Archive | K::DeletePermanently)
        )
}

/// The time of day in the time zone of the operating system.
pub fn system_local_time(now: DateTime<Utc>) -> NaiveTime {
    now.with_timezone(&Local).time()
}

/// Constructor arguments of [`NotificationCoordinator`].
pub struct NotificationDependencies {
    pub events: Arc<SyncEvents>,
    pub configuration_store: Arc<dyn ConfigurationStore>,
    pub cache: Arc<dyn MailboxCache>,
    pub formatter: Arc<dyn NotificationTextFormatter>,
    /// `None` when the platform has no notifications.
    pub notification_service: Option<Arc<dyn NotificationService>>,
    pub clock: Arc<dyn Clock>,
    /// For the do-not-disturb window; [`system_local_time`] in the application.
    pub local_time: fn(DateTime<Utc>) -> NaiveTime,
    /// `None` = no suppression and no sounds by rules.
    pub rules: Option<Arc<dyn RuleAnnotations>>,
}

/// Turns newly discovered messages into at most one notification per account and cycle.
///
/// The persistent notification ledger guarantees that a message is never announced twice, also across restarts. Delivery
/// is at most once: messages are marked before the notification is shown, preferring a missed notification over a
/// duplicate. Messages that a rule suppressed or that an operation already marked read or moved away are recorded in the
/// ledger but not announced. Rules run before this handler; messages without a current rule result are evaluated first.
pub struct NotificationCoordinator {
    me: Weak<Self>,
    deps: NotificationDependencies,
    registration: Mutex<Option<HandlerRegistration>>,
    tasks: TaskTracker,
}

impl NotificationCoordinator {
    /// Creates the coordinator; it does nothing before [`Self::start`].
    pub fn new(deps: NotificationDependencies) -> Arc<Self> {
        let tasks = TaskTracker::new();
        tasks.close();
        Arc::new_cyclic(|me| Self { me: me.clone(), deps, registration: Mutex::new(None), tasks })
    }

    /// Announces the messages of every cycle from now on.
    pub fn start(&self) {
        let mut registration = lock(&self.registration);
        if registration.is_none() {
            let me: Weak<dyn SyncCompletedHandler> = self.me.clone();
            *registration = Some(self.deps.events.add_completed_handler(me));
        }
        if self.service().is_none() {
            tracing::info!("native notifications are not available; new-mail notifications are disabled");
        }
    }

    /// Stops listening and waits for the notifications in progress.
    pub async fn stop(&self) {
        *lock(&self.registration) = None;
        self.tasks.wait().await;
    }

    fn service(&self) -> Option<&Arc<dyn NotificationService>> {
        self.deps.notification_service.as_ref().filter(|s| s.is_supported())
    }

    /// Processes one completed cycle.
    pub(crate) async fn handle_sync_completed(&self, event: &SyncCompleted) -> ApplicationResult<()> {
        if event.newly_discovered.is_empty() {
            return Ok(());
        }
        let Some(service) = self.service() else { return Ok(()) };
        let configuration = self.deps.configuration_store.load().await?;
        let general = &configuration.general;
        let account_id = event.account_id;
        let Some(account) = configuration.accounts.iter().find(|a| a.id == account_id) else { return Ok(()) };
        if !self.should_notify(general, account) {
            return Ok(());
        }

        let announceable = announceable_keys(event, general);
        let (mut candidates, handled) = self.load_unread_candidates(account_id, &announceable).await?;
        if !handled.is_empty() {
            // A message a rule trashed or marked read in this cycle is still cached as unread until the next sync, but it
            // must not be announced (now or later).
            self.deps.cache.mark_notified(&handled).await?;
        }
        if candidates.is_empty() {
            return Ok(());
        }
        // Unknown receive times last, as the oldest.
        candidates.sort_by_key(|c| std::cmp::Reverse(c.received_utc));

        // Suppressed messages are recorded in the ledger before anything is shown and never announced later.
        let annotations = self.annotations(account_id, &candidates).await;
        let (suppressed, mut candidates): (Vec<_>, Vec<_>) =
            candidates.into_iter().partition(|c| annotations.get(&c.key).is_some_and(|a| a.suppress_notification));
        if !suppressed.is_empty() {
            self.deps.cache.mark_notified(&keys_of(&suppressed)).await?;
            tracing::debug!(account = %account_id, count = suppressed.len(), "messages not announced because of rules");
            if candidates.is_empty() {
                return Ok(());
            }
        }
        let sound_requests: Vec<&RuleAnnotation> =
            candidates.iter().filter_map(|c| annotations.get(&c.key)).filter(|a| a.sound_requested).collect();
        let rule_sound = sound_requests.iter().find_map(|a| a.sound_name.as_deref());

        let fresh: HashSet<MessageKey> = self.deps.cache.mark_notified(&keys_of(&candidates)).await?.into_iter().collect();
        candidates.retain(|c| fresh.contains(&c.key));
        if candidates.is_empty() {
            return Ok(());
        }

        let hide_details = general.hide_notification_details;
        let new_mail = create_details(account, &candidates, &configuration.accounts, hide_details);
        let count = candidates.len();
        let text = self.deps.formatter.format(&NewMailNotification {
            account_id,
            account_display_name: account.display_name.clone(),
            messages: candidates,
            hide_details,
        });
        let sound = sounds::choose(
            !sound_requests.is_empty(),
            rule_sound,
            account.notifications.sound_name.as_deref(),
            general.default_sound_name.as_deref(),
        );
        let content = NotificationContent {
            title: text.title,
            body: text.body,
            sound_name: Some(sound.to_owned()),
            contains_sensitive_content: !hide_details,
            new_mail: Some(new_mail),
        };
        let service = service.clone();
        match tokio::task::spawn_blocking(move || service.show(content)).await {
            Ok(Ok(())) => tracing::info!(account = %account_id, count, "notification shown"),
            Ok(Err(error)) => tracing::error!(account = %account_id, %error, "showing the notification failed"),
            Err(_) => return Err(ApplicationError::Unexpected),
        }
        Ok(())
    }

    fn should_notify(&self, general: &GeneralSettings, account: &AccountSettings) -> bool {
        general.notifications_enabled
            && account.notifications.enabled
            && !is_do_not_disturb_active(
                general.do_not_disturb_from,
                general.do_not_disturb_until,
                (self.deps.local_time)(self.deps.clock.now_utc()),
            )
    }

    /// The unread messages to announce and those an operation already handled.
    async fn load_unread_candidates(
        &self,
        account_id: AccountId,
        keys: &[&MessageKey],
    ) -> ApplicationResult<(Vec<MessageSummary>, Vec<MessageKey>)> {
        let (mut candidates, mut handled) = (vec![], vec![]);
        let mut seen = HashSet::new();
        for key in keys.iter().filter(|k| seen.insert(**k)).take(MAX_NOTIFIED_MESSAGES_PER_CYCLE) {
            if key.account_id != account_id {
                continue;
            }
            // An unknown read state (POP3) counts as unread; messages already gone are skipped.
            let Some(cached) = self.deps.cache.get(key).await?.filter(|c| c.summary.is_read != Some(true)) else { continue };
            // Read in this application (a rule marked a POP3 message read locally) or already handled by an operation.
            if cached.local.local_read == Some(true) || is_handled_by_operation(&cached.local) {
                handled.push((*key).clone());
            } else {
                candidates.push(cached.summary);
            }
        }
        Ok((candidates, handled))
    }

    /// Rule results of the candidates; on failure nothing is suppressed (a notification is preferred to a silent loss).
    async fn annotations(&self, account_id: AccountId, candidates: &[MessageSummary]) -> HashMap<MessageKey, RuleAnnotation> {
        let Some(rules) = &self.deps.rules else { return HashMap::new() };
        let keys = keys_of(candidates);
        match catch_panic(rules.ensure_annotations(account_id, &keys, &CancellationToken::new())).await {
            Some(Ok(annotations)) => annotations,
            _ => {
                tracing::warn!(account = %account_id, "rule results are unavailable; no notification is suppressed");
                HashMap::new()
            }
        }
    }
}

impl SyncCompletedHandler for NotificationCoordinator {
    fn on_sync_completed(&self, event: &Arc<SyncCompleted>) {
        let (Some(me), event) = (self.me.upgrade(), event.clone()) else { return };
        self.tasks.spawn(async move {
            if let Err(error) = me.handle_sync_completed(&event).await {
                tracing::error!(account = %event.account_id, %error, "the new-mail notification failed");
            }
        });
    }
}

/// The newly discovered messages, without those of an initial listing unless the user asked to be notified about them.
/// The new listing after a change of server or user name is never announced.
fn announceable_keys<'a>(event: &'a SyncCompleted, general: &GeneralSettings) -> Vec<&'a MessageKey> {
    if general.notify_on_initial_sync && !event.is_listing_after_reset {
        return event.newly_discovered.iter().collect();
    }
    let initial: HashSet<&MessageKey> = event.discovered_by_initial_sync.iter().collect();
    event.newly_discovered.iter().filter(|k| !initial.contains(k)).collect()
}

/// The announcement in structured form; without any message data when details are hidden.
fn create_details(
    account: &AccountSettings,
    messages: &[MessageSummary],
    accounts: &[AccountSettings],
    details_hidden: bool,
) -> NewMailDetails {
    let listed = if details_hidden { 0 } else { MAX_LISTED_MESSAGES };
    NewMailDetails {
        account_id: account.id,
        account_name: clean_text(&account.display_name, 60),
        account_color: palette::resolve_accounts(accounts).remove(&account.id),
        message_count: messages.len(),
        messages: messages
            .iter()
            .take(listed)
            .map(|m| NewMailMessage {
                key: m.key.clone(),
                sender: clean_sender(m.from.as_ref(), 80),
                subject: clean_text(&m.subject, 200),
                received_utc: m.received_utc,
            })
            .collect(),
        details_hidden,
    }
}

fn keys_of(messages: &[MessageSummary]) -> Vec<MessageKey> {
    messages.iter().map(|m| m.key.clone()).collect()
}
