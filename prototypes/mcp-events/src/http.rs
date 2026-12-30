//! The HTTP side: loopback only, every request needs the bearer token.

use std::net::{Ipv4Addr, SocketAddr};
use std::sync::Arc;

use axum::Router;
use axum::extract::{Request, State};
use axum::http::{StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use rmcp::transport::streamable_http_server::session::local::LocalSessionManager;
use rmcp::transport::streamable_http_server::{StreamableHttpServerConfig, StreamableHttpService};
use sha2::{Digest, Sha256};
use subtle::ConstantTimeEq;
use tokio::net::TcpListener;

use crate::cases::Principal;
use crate::server::Server;

const MIN_TOKEN: usize = 32;

/// The accepted tokens, kept only as hashes.
pub struct Tokens(Vec<([u8; 32], Principal)>);

impl Tokens {
    pub fn new(tokens: &[(&str, Principal)]) -> Result<Self, String> {
        if tokens.is_empty() || tokens.iter().any(|(t, _)| t.len() < MIN_TOKEN || !t.chars().all(|c| c.is_ascii_graphic())) {
            return Err(format!("a token needs at least {MIN_TOKEN} printable ASCII characters without spaces"));
        }
        Ok(Self(tokens.iter().map(|(t, p)| (Sha256::digest(t.as_bytes()).into(), p.clone())).collect()))
    }

    fn check(&self, header: Option<&str>) -> Option<Principal> {
        let hash: [u8; 32] = Sha256::digest(header?.strip_prefix("Bearer ")?.as_bytes()).into();
        self.0.iter().find(|(known, _)| bool::from(known.ct_eq(&hash))).map(|(_, p)| p.clone())
    }
}

async fn authenticate(State((tokens, server)): State<(Arc<Tokens>, Server)>, mut request: Request, next: Next) -> Response {
    let mut values = request.headers().get_all(header::AUTHORIZATION).iter();
    let (first, second) = (values.next(), values.next());
    let known = if second.is_some() { None } else { tokens.check(first.and_then(|v| v.to_str().ok())) };
    let Some(principal) = known else {
        (server.log)("refused: missing or wrong token (HTTP 401)");
        return (StatusCode::UNAUTHORIZED, [(header::WWW_AUTHENTICATE, "Bearer")]).into_response();
    };
    request.extensions_mut().insert(principal);
    next.run(request).await
}

pub async fn bind(port: u16) -> std::io::Result<TcpListener> {
    TcpListener::bind(SocketAddr::from((Ipv4Addr::LOCALHOST, port))).await
}

/// Only `/mcp` exists. The library checks the `Host` header (loopback names only); any `Origin`, i.e. any browser page, is refused.
pub fn router(server: Server, tokens: Tokens) -> Router {
    let handler = server.clone();
    let config = StreamableHttpServerConfig::default().enforce_origin_validation().with_max_request_body_bytes(64 * 1024);
    let service = StreamableHttpService::new(move || Ok(handler.clone()), Arc::new(LocalSessionManager::default()), config);
    Router::new().route_service("/mcp", service).layer(middleware::from_fn_with_state((Arc::new(tokens), server), authenticate))
}
