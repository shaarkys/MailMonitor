//! Hands messages over to ChatGPT Dots (ADR 0023, ADR 0024).
//!
//! A Dot watches one target: ChatGPT subscribes to the event of the target at the local MCP endpoint, which the user connects
//! with the tunnel of OpenAI. When a rule matches, the Dot is notified with random identifiers only and then fetches sender,
//! subject and time with a read-only tool. Nothing listens or is sent unless the main switch is on and a Dot is set up.
#![deny(unsafe_code)]

mod callback;
mod endpoint;
mod mcp;
mod signing;
mod subscriptions;
#[cfg(test)]
mod tests;
mod tunnel;

use crate::{
    callback::{HttpsTransport, Transport},
    endpoint::{Access, Endpoint},
    mcp::Mcp,
    subscriptions::{NOTHING, Subscriptions},
    tunnel::{Shown, Tunnel},
};
use async_trait::async_trait;
use mailmonitor_core::{
    agents::*,
    clock::Clock,
    secrets::{SecretReference, SecretStore, SecretStoreError},
};
use std::{
    collections::HashSet,
    path::PathBuf,
    sync::{Arc, Mutex, MutexGuard, OnceLock, PoisonError, Weak},
};
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;
use zeroize::Zeroizing;

/// Kind of the targets of this crate. Every target is one profile that a Dot can watch.
pub const KIND: &str = "chatgpt-dot";
/// The event and the tool, as the instructions for a Dot name them.
pub use mcp::{ATTACHMENT_TOOL, EVENT, TOOL};
pub use tunnel::{TunnelState, is_key, is_tunnel_id, is_tunnel_program};

const FIRST_PORT: u16 = 8791;
const PORTS: u16 = 20;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum DotState {
    /// Turned off or no Dot is set up: nothing listens.
    #[default]
    Off,
    Ready,
    /// Another program uses the port.
    PortInUse,
    /// The password or the saved subscriptions cannot be read; a new connection is necessary.
    NoSecrets,
}

/// Address of the endpoint, for the configuration of the tunnel.
pub fn endpoint_url(connection: &AgentConnection) -> String {
    format!("http://127.0.0.1:{}/mcp", connection.port)
}

/// Creates a password and chooses a free port. The caller stores the result in the settings.
pub async fn create_connection(secrets: &dyn SecretStore) -> Result<AgentConnection, SecretStoreError> {
    let port = endpoint::free_port(FIRST_PORT, PORTS).await.unwrap_or(FIRST_PORT);
    let password = Zeroizing::new(random_hex::<32>().map_err(SecretStoreError)?);
    let password = secrets.create(password.as_bytes()).await?;
    match secrets.create(NOTHING).await {
        Ok(subscriptions) => Ok(AgentConnection { port, password, subscriptions, tunnel: None }),
        Err(error) => {
            let _ = secrets.delete(&password).await;
            Err(error)
        }
    }
}

/// Deletes the secrets of a connection that is no longer in the settings, except those that `current` uses too.
pub async fn delete_connection(secrets: &dyn SecretStore, old: &AgentConnection, current: Option<&AgentConnection>) {
    fn all(c: &AgentConnection) -> impl Iterator<Item = &SecretReference> {
        [&c.password, &c.subscriptions].into_iter().chain(c.tunnel.as_ref().map(|t| &t.key))
    }
    let used = |reference: &SecretReference| current.is_some_and(|c| all(c).any(|r| r == reference));
    for reference in all(old).filter(|r| !used(r)) {
        if let Err(error) = secrets.delete(reference).await {
            tracing::warn!(%error, "a secret of the connection for agents could not be deleted");
        }
    }
}

struct Running {
    connection: AgentConnection,
    /// [`AgentSettings::enabled_id`]
    session: Uuid,
    subscriptions: Arc<Subscriptions>,
    endpoint: Endpoint,
    tunnel: Option<Tunnel>,
}

impl Running {
    async fn stop_tunnel(&mut self) {
        if let Some(tunnel) = self.tunnel.take() {
            tunnel.stop().await;
        }
    }
}

/// The endpoint is the same, whatever the tunnel is.
fn same_endpoint(a: &AgentConnection, b: &AgentConnection) -> bool {
    (a.port, &a.password, &a.subscriptions) == (b.port, &b.password, &b.subscriptions)
}

pub struct DotAdapter {
    secrets: Arc<dyn SecretStore>,
    clock: Arc<dyn Clock>,
    transport: Arc<dyn Transport>,
    runner: Arc<dyn ProgramRunner>,
    tunnel: Shown,
    reader: OnceLock<Weak<dyn HandoffReader>>,
    running: tokio::sync::Mutex<Option<Running>>,
    /// The same as in `running`, for reading without waiting.
    shown: Mutex<(DotState, Option<Arc<Subscriptions>>)>,
    changed: broadcast::Sender<()>,
}

impl DotAdapter {
    pub fn new(
        secrets: Arc<dyn SecretStore>,
        clock: Arc<dyn Clock>,
        runner: Arc<dyn ProgramRunner>,
    ) -> Result<Arc<Self>, String> {
        Ok(Self::with_transport(secrets, clock, runner, Arc::new(HttpsTransport::new()?)))
    }

    fn with_transport(
        secrets: Arc<dyn SecretStore>,
        clock: Arc<dyn Clock>,
        runner: Arc<dyn ProgramRunner>,
        transport: Arc<dyn Transport>,
    ) -> Arc<Self> {
        let changed = broadcast::channel(16).0;
        Arc::new(Self {
            runner,
            tunnel: Shown { state: Default::default(), changed: changed.clone() },
            secrets,
            clock,
            transport,
            reader: OnceLock::new(),
            running: Default::default(),
            shown: Default::default(),
            changed,
        })
    }

    /// Where Dots read messages from. Without it every read is refused. Only the first call counts.
    pub fn set_reader(&self, reader: Weak<dyn HandoffReader>) {
        let _ = self.reader.set(reader);
    }

    fn shown(&self) -> MutexGuard<'_, (DotState, Option<Arc<Subscriptions>>)> {
        self.shown.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn state(&self) -> DotState {
        self.shown().0
    }

    pub fn tunnel_state(&self) -> TunnelState {
        self.tunnel.get()
    }

    /// What the settings need to know about a program the user chose. Reads the whole file.
    pub async fn fingerprint(&self, program: PathBuf) -> Result<String, ProgramError> {
        let runner = self.runner.clone();
        tokio::task::spawn_blocking(move || runner.fingerprint(&program)).await.unwrap_or(Err(ProgramError::Failed))
    }

    /// Starts a tunnel that waits after a problem at once.
    pub async fn retry_tunnel(&self) {
        if let Some(tunnel) = self.running.lock().await.as_ref().and_then(|r| r.tunnel.as_ref()) {
            tunnel.retry();
        }
    }

    /// Whether ChatGPT is subscribed to the target at the moment.
    pub fn is_watched(&self, target: Uuid) -> bool {
        let subscriptions = self.shown().1.clone();
        subscriptions.is_some_and(|s| s.is_watched(target))
    }

    /// The state or a subscription changed.
    pub fn subscribe(&self) -> broadcast::Receiver<()> {
        self.changed.subscribe()
    }

    fn show(&self, state: DotState, subscriptions: Option<Arc<Subscriptions>>) {
        let before = std::mem::replace(&mut *self.shown(), (state, subscriptions));
        if before.0 != state {
            tracing::info!(?state, "the endpoint for agents changed");
            let _ = self.changed.send(());
        }
    }

    async fn start(&self, connection: &AgentConnection, session: Uuid, targets: HashSet<Uuid>) -> Result<Running, DotState> {
        let read = |reference| async move {
            let secret = self.secrets.read(reference).await.map_err(|error| {
                tracing::warn!(%error, "a secret of the connection for agents could not be read");
                DotState::NoSecrets
            })?;
            secret.map(Zeroizing::new).ok_or(DotState::NoSecrets)
        };
        let access = Access::new(&read(&connection.password).await?).ok_or(DotState::NoSecrets)?;
        let saved = read(&connection.subscriptions).await?;
        let subscriptions = Subscriptions::open(
            self.clock.clone(),
            self.transport.clone(),
            (self.secrets.clone(), connection.subscriptions.clone()),
            &saved,
            session,
            self.changed.clone(),
        );
        let subscriptions = Arc::new(subscriptions.ok_or(DotState::NoSecrets)?);
        if *saved != *NOTHING && subscriptions.is_empty() {
            // Expired, or from before the handover was turned off.
            self.forget_subscriptions(connection).await;
        }
        subscriptions.allow(targets).await;
        let mcp = Mcp { reader: self.reader.get().cloned(), subscriptions: subscriptions.clone() };
        let endpoint = Endpoint::start(connection.port, mcp, access).await.map_err(|error| {
            tracing::warn!(%error, port = connection.port, "the endpoint for agents could not be opened");
            DotState::PortInUse
        })?;
        tokio::spawn(Subscriptions::report_expired(Arc::downgrade(&subscriptions)));
        Ok(Running { connection: connection.clone(), session, subscriptions, endpoint, tunnel: None })
    }

    /// The tunnel runs only next to an open endpoint, so that nobody else can answer in its place.
    async fn set_tunnel(&self, running: &mut Running, wanted: &AgentConnection) {
        if running.tunnel.as_ref().map(|t| &t.settings) == wanted.tunnel.as_ref() {
            return;
        }
        running.stop_tunnel().await;
        // The key of a tunnel that was replaced.
        delete_connection(&*self.secrets, &running.connection, Some(wanted)).await;
        running.connection = wanted.clone();
        running.tunnel = wanted
            .tunnel
            .clone()
            .map(|settings| Tunnel::start(settings, wanted, self.secrets.clone(), self.runner.clone(), self.tunnel.clone()));
    }

    /// Deletes what is still saved from before, when nothing was running that could have done it.
    async fn forget_subscriptions(&self, connection: &AgentConnection) {
        let result = match self.secrets.read(&connection.subscriptions).await {
            Ok(Some(saved)) if saved != NOTHING => self.secrets.update(&connection.subscriptions, NOTHING).await,
            Ok(_) => Ok(()),
            Err(error) => Err(error),
        };
        if let Err(error) = result {
            tracing::warn!(%error, "the subscriptions of agents could not be deleted");
        }
    }
}

#[async_trait]
impl HandoffTargetAdapter for DotAdapter {
    fn kind(&self) -> &'static str {
        KIND
    }

    /// Notifies every Dot that watches the target. A repeated notification has the same event ID.
    async fn deliver(
        &self,
        target: &AgentTarget,
        case: Uuid,
        announcement: u32,
        _: &HandoffContent,
        cancel: &CancellationToken,
    ) -> Result<Handover, HandoffError> {
        // Without waiting for a change of the settings, which would use up the time for the delivery.
        let subscriptions = self.shown().1.clone();
        let Some(subscriptions) = subscriptions else { return Err(HandoffError::NotWatched) };
        tokio::select! {
            result = subscriptions.publish(target.id, case, announcement) => result,
            _ = subscriptions.ended.cancelled() => Err(HandoffError::NotWatched),
            _ = cancel.cancelled() => Err(HandoffError::Unconfirmed),
        }
    }

    async fn configure(&self, settings: &AgentSettings) {
        let targets: HashSet<Uuid> = settings.targets.iter().filter(|t| t.kind == KIND).map(|t| t.id).collect();
        let wanted = settings.connection.as_ref().filter(|_| settings.enabled && !targets.is_empty());
        let mut running = self.running.lock().await;
        if let (Some(current), Some(wanted)) = (&mut *running, wanted)
            && same_endpoint(&current.connection, wanted)
            && current.session == settings.enabled_id
        {
            current.subscriptions.allow(targets).await;
            self.set_tunnel(current, wanted).await;
            return;
        }
        if let Some(mut old) = running.take() {
            old.stop_tunnel().await;
            old.endpoint.stop().await;
            // Turned off or replaced: ChatGPT has to subscribe again.
            old.subscriptions.end().await;
            delete_connection(&*self.secrets, &old.connection, settings.connection.as_ref()).await;
        }
        let started = match wanted {
            Some(connection) => match self.start(connection, settings.enabled_id, targets).await {
                Ok(mut started) => {
                    self.set_tunnel(&mut started, connection).await;
                    Ok(Some(started))
                }
                Err(state) => Err(state),
            },
            None => {
                if let Some(connection) = &settings.connection {
                    self.forget_subscriptions(connection).await;
                }
                Ok(None)
            }
        };
        match started {
            Ok(started) => {
                let state = if started.is_some() { DotState::Ready } else { DotState::Off };
                self.show(state, started.as_ref().map(|r| r.subscriptions.clone()));
                *running = started;
            }
            Err(state) => self.show(state, None),
        }
    }

    /// The subscriptions stay saved for the next start.
    async fn stop(&self) {
        if let Some(mut running) = self.running.lock().await.take() {
            running.stop_tunnel().await;
            running.endpoint.stop().await;
        }
        self.show(DotState::Off, None);
    }
}

fn random_hex<const N: usize>() -> Result<String, String> {
    let mut bytes = [0u8; N];
    getrandom::fill(&mut bytes).map_err(|e| format!("no random numbers: {e}"))?;
    Ok(bytes.iter().map(|b| format!("{b:02x}")).collect())
}
