//! Runs the tunnel program of OpenAI next to the endpoint (ADR 0024): starts it, watches it and starts it again.
//!
//! The key and the password reach it only through its environment. Its output is not read, because it is not under our control.

use crate::{endpoint_url, random_hex};
use http_body_util::{BodyExt, Empty, Limited};
use hyper::{Request, body::Bytes, header::HOST};
use hyper_util::rt::TokioIo;
use mailmonitor_core::{agents::*, secrets::SecretReference, secrets::SecretStore};
use serde_json::Value;
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex, PoisonError},
    time::Duration,
};
use tokio::{
    net::TcpStream,
    sync::{Notify, broadcast},
    task::spawn_blocking,
    time::{Instant, sleep, timeout},
};
use tokio_util::{sync::CancellationToken, task::TaskTracker};
use url::Url;
use zeroize::Zeroizing;

/// Pauses before the program is started again; the last one repeats.
const RESTART_PAUSES: [u64; 4] = [5, 30, 120, 600];
/// After running this long the pauses start from the beginning.
const STABLE_AFTER: Duration = Duration::from_secs(600);
const QUERY_LIMIT: Duration = Duration::from_secs(3);
/// A single question without an answer is no news, so many in a row are.
const MISSES: u32 = 3;
const MAX_HEALTH: usize = 256 * 1024;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum TunnelState {
    /// Not set up, or the endpoint is closed.
    #[default]
    Off,
    Starting,
    Connected,
    /// OpenAI refuses the key.
    KeyRefused,
    /// OpenAI does not know the tunnel, or the key may not use it.
    TunnelUnknown,
    /// OpenAI cannot be reached at the moment.
    NoContact,
    /// The program ended by itself and is started again later.
    Ended,
    ProgramMissing,
    /// The file is not the one the user chose.
    ProgramChanged,
    ProgramFailed,
    /// The saved key cannot be read.
    NoKey,
}

/// `tunnel_` and letters or digits, as OpenAI shows it.
pub fn is_tunnel_id(text: &str) -> bool {
    text.strip_prefix("tunnel_").is_some_and(|id| (8..=100).contains(&id.len()) && id.bytes().all(|b| b.is_ascii_alphanumeric()))
}

/// Only what can be a key at all; whether it is right shows the connection.
pub fn is_key(text: &str) -> bool {
    (20..=500).contains(&text.len()) && text.bytes().all(|b| b.is_ascii_graphic())
}

/// One of the programs OpenAI offers, not the `cloudflared` next to it.
pub fn is_tunnel_program(path: &Path) -> bool {
    path.file_stem().and_then(|n| n.to_str()).is_some_and(|n| n.to_ascii_lowercase().starts_with("tunnel-client"))
}

#[derive(Clone)]
pub(crate) struct Shown {
    pub state: Arc<Mutex<TunnelState>>,
    pub changed: broadcast::Sender<()>,
}

impl Shown {
    pub fn get(&self) -> TunnelState {
        *self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn set(&self, state: TunnelState) {
        let before = std::mem::replace(&mut *self.state.lock().unwrap_or_else(PoisonError::into_inner), state);
        if before != state {
            tracing::info!(?state, "the tunnel for agents changed");
            let _ = self.changed.send(());
        }
    }
}

pub(crate) struct Tunnel {
    pub settings: AgentTunnel,
    shown: Shown,
    end: CancellationToken,
    again: Arc<Notify>,
    task: TaskTracker,
}

struct Job {
    settings: AgentTunnel,
    url: String,
    password: SecretReference,
    secrets: Arc<dyn SecretStore>,
    runner: Arc<dyn ProgramRunner>,
    shown: Shown,
    end: CancellationToken,
    again: Arc<Notify>,
}

/// Deleted when the program has ended.
struct AddressFile(PathBuf);
impl Drop for AddressFile {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

impl Tunnel {
    pub fn start(
        settings: AgentTunnel,
        connection: &AgentConnection,
        secrets: Arc<dyn SecretStore>,
        runner: Arc<dyn ProgramRunner>,
        shown: Shown,
    ) -> Self {
        let (end, again, task) = (CancellationToken::new(), Arc::new(Notify::new()), TaskTracker::new());
        let job = Job {
            settings: settings.clone(),
            url: endpoint_url(connection),
            password: connection.password.clone(),
            secrets,
            runner,
            shown: shown.clone(),
            end: end.clone(),
            again: again.clone(),
        };
        shown.set(TunnelState::Starting);
        task.spawn(async move { job.work().await });
        task.close();
        Self { settings, shown, end, again, task }
    }

    /// Ends the pause before the next start: the user did something about the problem.
    pub fn retry(&self) {
        self.again.notify_waiters();
    }

    /// The program has ended when this returns.
    pub async fn stop(self) {
        self.end.cancel();
        self.task.wait().await;
        self.shown.set(TunnelState::Off);
    }
}

impl Job {
    async fn work(&self) {
        let mut attempt = 0;
        loop {
            let begin = Instant::now();
            // Not cancelled in between: a program that is just being started must not outlive `stop`.
            let state = match self.launch().await {
                Ok((running, address)) => {
                    tokio::select! {
                        _ = self.end.cancelled() => return,
                        _ = self.watch(running, &address) => TunnelState::Ended,
                    }
                }
                Err(state) => state,
            };
            if self.end.is_cancelled() {
                return;
            }
            // Before the state is shown, so that no answer of the user to it is missed.
            let again = self.again.notified();
            tokio::pin!(again);
            again.as_mut().enable();
            self.shown.set(state);
            if begin.elapsed() >= STABLE_AFTER {
                attempt = 0;
            }
            tokio::select! {
                _ = self.end.cancelled() => return,
                _ = again => attempt = 0,
                _ = sleep(Duration::from_secs(RESTART_PAUSES[attempt])) => attempt = (attempt + 1).min(RESTART_PAUSES.len() - 1),
            }
        }
    }

    async fn secret(&self, reference: &SecretReference) -> Result<Zeroizing<String>, TunnelState> {
        let secret = self.secrets.read(reference).await.ok().flatten().ok_or(TunnelState::NoKey)?;
        String::from_utf8(secret).map(Zeroizing::new).map_err(|_| TunnelState::NoKey)
    }

    async fn launch(&self) -> Result<(Box<dyn RunningProgram>, AddressFile), TunnelState> {
        let (key, password) = (self.secret(&self.settings.key).await?, self.secret(&self.password).await?);
        let authorization = Zeroizing::new(format!("Bearer {}", *password));
        let name = random_hex::<16>().map_err(|_| TunnelState::ProgramFailed)?;
        let address = AddressFile(std::env::temp_dir().join(format!("mailmonitor-tunnel-{name}.txt")));
        let arguments: Vec<String> = [
            "run",
            "--control-plane.tunnel-id",
            &self.settings.tunnel_id,
            "--mcp.server-url",
            &self.url,
            "--mcp.extra-headers",
            "Authorization: env:MAILMONITOR_AUTHORIZATION",
            "--mcp.oauth-discovery=disabled",
            "--health.listen-addr",
            "127.0.0.1:0",
            "--health.url-file",
            &address.0.to_string_lossy(),
        ]
        .map(str::to_owned)
        .into();
        let (runner, settings) = (self.runner.clone(), self.settings.clone());
        if self.end.is_cancelled() {
            return Err(TunnelState::Off);
        }
        // Reads the whole program first.
        let started = spawn_blocking(move || {
            let variables = [("CONTROL_PLANE_API_KEY", key.as_str()), ("MAILMONITOR_AUTHORIZATION", authorization.as_str())];
            runner.start(Path::new(&settings.program), &settings.fingerprint, &arguments, &variables)
        });
        match started.await {
            Ok(Ok(running)) => Ok((running, address)),
            Ok(Err(ProgramError::Missing)) => Err(TunnelState::ProgramMissing),
            Ok(Err(ProgramError::Changed)) => Err(TunnelState::ProgramChanged),
            Ok(Err(ProgramError::Failed)) | Err(_) => Err(TunnelState::ProgramFailed),
        }
    }

    /// Returns when the program has ended.
    async fn watch(&self, mut running: Box<dyn RunningProgram>, address: &AddressFile) {
        self.shown.set(TunnelState::Starting);
        let (mut port, mut misses) = (None, 0);
        while running.is_running() {
            // The file may be cleaned away later.
            port = port.or_else(|| health_port(&address.0));
            let state = match port {
                Some(port) => health(port).await.map_or(TunnelState::Starting, |h| state_of(&h)),
                None => TunnelState::Starting,
            };
            misses = if state == TunnelState::Starting { misses + 1 } else { 0 };
            if misses == 0 || misses >= MISSES {
                self.shown.set(state);
            }
            sleep(Duration::from_secs(if self.shown.get() == TunnelState::Connected { 10 } else { 1 })).await;
        }
        tracing::warn!("the tunnel program ended by itself");
    }
}

/// The program writes its address into the file when it is ready.
fn health_port(address: &Path) -> Option<u16> {
    let url = Url::parse(std::fs::read_to_string(address).ok()?.trim()).ok()?;
    url.port().filter(|_| url.scheme() == "http" && url.host_str() == Some("127.0.0.1"))
}

/// What the program tells about itself on this computer.
async fn health(port: u16) -> Option<Value> {
    let question = async {
        let stream = TcpStream::connect(("127.0.0.1", port)).await.ok()?;
        let (mut sender, connection) = hyper::client::conn::http1::handshake(TokioIo::new(stream)).await.ok()?;
        let request = Request::get("/health?details=true").header(HOST, format!("127.0.0.1:{port}"));
        let request = request.body(Empty::<Bytes>::new()).ok()?;
        let answer = async {
            let body = sender.send_request(request).await.ok()?.into_body();
            Some(Limited::new(body, MAX_HEALTH).collect().await.ok()?.to_bytes())
        };
        tokio::pin!(connection);
        tokio::select! {
            answer = answer => answer,
            // The rest of an answer may still be there; without one there is nothing to wait for.
            _ = &mut connection => None,
        }
    };
    serde_json::from_slice(&timeout(QUERY_LIMIT, question).await.ok()??).ok()
}

fn state_of(health: &Value) -> TunnelState {
    let openai = &health["components"]["control-plane"];
    match (openai["status"].as_str(), openai["details"]["http_status"].as_u64()) {
        (Some("ok"), _) => TunnelState::Connected,
        (Some("degraded"), Some(401)) => TunnelState::KeyRefused,
        (Some("degraded"), Some(400 | 403 | 404)) => TunnelState::TunnelUnknown,
        (Some("degraded"), _) => TunnelState::NoContact,
        _ => TunnelState::Starting,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn the_state_comes_from_the_connection_to_openai() {
        let state = |status: &str, http: Value| {
            state_of(&json!({ "live": true, "ready": true, "components": {
                "control-plane": { "status": status, "details": { "http_status": http } }, "mcp": { "status": "unknown" } } }))
        };
        assert_eq!(state("ok", Value::Null), TunnelState::Connected);
        assert_eq!(state("unknown", Value::Null), TunnelState::Starting);
        assert_eq!(state("degraded", json!(401)), TunnelState::KeyRefused);
        assert_eq!(state("degraded", json!(400)), TunnelState::TunnelUnknown);
        assert_eq!(state("degraded", json!(503)), TunnelState::NoContact);
        assert_eq!(state("degraded", Value::Null), TunnelState::NoContact);
        assert_eq!(state_of(&json!([])), TunnelState::Starting);
    }

    #[test]
    fn wrong_entries_are_recognized() {
        assert!(is_tunnel_id("tunnel_0123456789abcdef"));
        for wrong in ["", "tunnel_", "0123456789abcdef", "tunnel_0123 456789", "tunnel_01234567\n", "tunnel_--mcp.server-url"] {
            assert!(!is_tunnel_id(wrong), "{wrong}");
        }
        assert!(is_key("sk-proj-0123456789_abc-DEF") && !is_key("short") && !is_key("sk-proj-0123456789 abcdefg"));
        assert!(
            is_tunnel_program(Path::new("tunnel-client-runtime-cloudflared.exe"))
                && is_tunnel_program(Path::new("x/Tunnel-Client.exe"))
        );
        assert!(!is_tunnel_program(Path::new("cloudflared.exe")));
    }
}
