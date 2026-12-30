//! The HTTP side: loopback only, every request needs the password.

use crate::mcp::Mcp;
use axum::{
    Extension, Router,
    body::{Body, to_bytes},
    extract::{Request, State},
    http::{StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use hyper::server::conn::http1;
use hyper_util::{
    rt::{TokioIo, TokioTimer},
    service::TowerToHyperService,
};
use rmcp::transport::streamable_http_server::{
    StreamableHttpServerConfig, StreamableHttpService, session::local::LocalSessionManager,
};
use sha2::{Digest, Sha256};
use std::{
    net::{Ipv4Addr, SocketAddr},
    sync::Arc,
    time::Duration,
};
use subtle::ConstantTimeEq;
use tokio::{net::TcpListener, sync::Semaphore, time::timeout};
use tokio_util::{sync::CancellationToken, task::TaskTracker};

const MIN_PASSWORD: usize = 32;
const MAX_REQUEST: usize = 64 * 1024;
const STOP_LIMIT: Duration = Duration::from_secs(2);
/// Further connections wait, so that a local program cannot use up the resources of the application.
pub(crate) const MAX_CONNECTIONS: usize = 64;
/// For the head of a request, also between two requests: longer than the tunnel keeps an unused connection (90 seconds).
const HEAD_LIMIT: Duration = if cfg!(test) { Duration::from_secs(10) } else { Duration::from_secs(100) };
/// For the first request with the password, so that others cannot keep the connections occupied.
const FIRST_LIMIT: Duration = if cfg!(test) { Duration::from_secs(1) } else { Duration::from_secs(10) };
const BODY_LIMIT: Duration = if cfg!(test) { Duration::from_secs(1) } else { Duration::from_secs(10) };

/// The password, kept only as a hash.
#[derive(Clone)]
pub(crate) struct Access([u8; 32]);

impl Access {
    pub fn new(password: &[u8]) -> Option<Self> {
        let usable = password.len() >= MIN_PASSWORD && password.iter().all(u8::is_ascii_graphic);
        usable.then(|| Self(Sha256::digest(password).into()))
    }

    fn accepts(&self, header: Option<&str>) -> bool {
        let Some(password) = header.and_then(|h| h.strip_prefix("Bearer ")) else { return false };
        let hash: [u8; 32] = Sha256::digest(password.as_bytes()).into();
        hash.ct_eq(&self.0).into()
    }
}

/// Set when a connection has brought the password.
#[derive(Clone)]
struct Known(CancellationToken);

async fn authenticate(
    State(access): State<Access>,
    Extension(known): Extension<Known>,
    request: Request,
    next: Next,
) -> Response {
    let mut values = request.headers().get_all(header::AUTHORIZATION).iter();
    let (first, second) = (values.next(), values.next());
    if second.is_some() || !access.accepts(first.and_then(|v| v.to_str().ok())) {
        tracing::warn!("a request to the endpoint for agents had no valid password");
        let headers = [(header::WWW_AUTHENTICATE, "Bearer"), (header::CONNECTION, "close")];
        return (StatusCode::UNAUTHORIZED, headers).into_response();
    }
    known.0.cancel();
    let (head, body) = request.into_parts();
    let refused = |status: StatusCode| (status, [(header::CONNECTION, "close")]).into_response();
    match timeout(BODY_LIMIT, to_bytes(body, MAX_REQUEST)).await {
        Ok(Ok(body)) => next.run(Request::from_parts(head, Body::from(body))).await,
        Ok(Err(_)) => refused(StatusCode::PAYLOAD_TOO_LARGE),
        Err(_) => refused(StatusCode::REQUEST_TIMEOUT),
    }
}

pub(crate) struct Endpoint {
    #[cfg(test)]
    pub address: SocketAddr,
    closed: CancellationToken,
    /// The listener and every connection.
    tasks: TaskTracker,
}

impl Endpoint {
    pub async fn start(port: u16, mcp: Mcp, access: Access) -> std::io::Result<Self> {
        let listener = TcpListener::bind(SocketAddr::from((Ipv4Addr::LOCALHOST, port))).await?;
        #[cfg(test)]
        let address = listener.local_addr()?;
        let (closed, tasks) = (CancellationToken::new(), TaskTracker::new());
        // Only `/mcp` exists. The library checks the `Host` header (loopback names only); any `Origin`, i.e. any browser page,
        // is refused.
        let config = StreamableHttpServerConfig::default().enforce_origin_validation().with_max_request_body_bytes(MAX_REQUEST);
        let service = StreamableHttpService::new(move || Ok(mcp.clone()), Arc::new(LocalSessionManager::default()), config);
        let router = Router::new().route_service("/mcp", service).layer(middleware::from_fn_with_state(access, authenticate));
        let (end, connections) = (closed.clone(), tasks.clone());
        tasks.spawn(async move {
            tokio::select! {
                _ = end.cancelled() => {}
                _ = accept(listener, router, &end, &connections) => {}
            }
        });
        tasks.close();
        Ok(Self {
            #[cfg(test)]
            address,
            closed,
            tasks,
        })
    }

    /// Nothing is answered any more when this returns.
    pub async fn stop(self) {
        self.closed.cancel();
        if timeout(STOP_LIMIT, self.tasks.wait()).await.is_err() {
            tracing::error!("the endpoint for agents did not close in time");
        }
    }
}

/// Every connection is dropped at once when the endpoint is closed, whatever it is doing.
async fn accept(listener: TcpListener, router: Router, end: &CancellationToken, connections: &TaskTracker) {
    let places = Arc::new(Semaphore::new(MAX_CONNECTIONS));
    let mut http = http1::Builder::new();
    http.timer(TokioTimer::new()).header_read_timeout(HEAD_LIMIT);
    loop {
        let Ok(place) = places.clone().acquire_owned().await else { return };
        let stream = match listener.accept().await {
            Ok((stream, _)) => stream,
            Err(error) => {
                tracing::warn!(%error, "a connection to the endpoint for agents failed");
                tokio::time::sleep(Duration::from_secs(1)).await;
                continue;
            }
        };
        let known = CancellationToken::new();
        let service = router.clone().layer(Extension(Known(known.clone())));
        let connection = http.serve_connection(TokioIo::new(stream), TowerToHyperService::new(service));
        let end = end.clone();
        connections.spawn(async move {
            let _place = place;
            let unknown = async {
                if timeout(FIRST_LIMIT, known.cancelled()).await.is_ok() {
                    std::future::pending::<()>().await;
                }
            };
            tokio::select! {
                _ = end.cancelled() => {}
                _ = unknown => {}
                _ = connection => {}
            }
        });
    }
}

/// The first port nobody uses.
pub(crate) async fn free_port(first: u16, count: u16) -> Option<u16> {
    for port in first..first + count {
        if TcpListener::bind((Ipv4Addr::LOCALHOST, port)).await.is_ok() {
            return Some(port);
        }
    }
    None
}
