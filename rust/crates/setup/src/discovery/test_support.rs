//! Fakes without network access and with synthetic data.
use super::{
    AccountDiscovery, EmbeddedPresetCatalog,
    dns::{DnsError, MxHost, MxResolver},
    http::{HttpBody, HttpError, HttpResponse, HttpTransport},
};
use async_trait::async_trait;
use bytes::Bytes;
use mailmonitor_core::{
    accounts::MailProtocol,
    authentication::{OAuthClientKind, OAuthProviderRegistration, OAuthProviderRegistry, OAuthResource, OAuthScopeSets},
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
};
use url::Url;

pub fn document(incoming_servers: &[String]) -> String {
    format!(
        r#"<?xml version="1.0" encoding="UTF-8"?>
<clientConfig version="1.1">
  <emailProvider id="example.com">
    <domain>example.com</domain>
    <displayName>Example</displayName>
    {}
  </emailProvider>
</clientConfig>"#,
        incoming_servers.join("\n")
    )
}
pub fn server(kind: &str, host: &str, port: i32, socket_type: &str) -> String {
    server_with(kind, host, port, socket_type, "password-cleartext", "%EMAILADDRESS%")
}
pub fn server_with(kind: &str, host: &str, port: i32, socket_type: &str, auth: &str, user: &str) -> String {
    format!(
        r#"<incomingServer type="{kind}">
  <hostname>{host}</hostname>
  <port>{port}</port>
  <socketType>{socket_type}</socketType>
  <authentication>{auth}</authentication>
  <username>{user}</username>
</incomingServer>"#
    )
}

#[derive(Clone)]
pub enum Answer {
    Respond { status: u16, location: Option<String>, content_type: Option<String>, body: Vec<u8> },
    Fail,
    Hang,
}

/// Routes by URL without query; unknown URLs answer 404.
#[derive(Default)]
pub struct FakeHttp {
    routes: Mutex<HashMap<String, Answer>>,
    requests: Mutex<Vec<Url>>,
}
impl FakeHttp {
    pub fn route(&self, url: &str, answer: Answer) {
        self.routes.lock().unwrap().insert(url.to_owned(), answer);
    }
    pub fn body(&self, url: &str, content_type: &str, body: impl Into<Vec<u8>>) {
        let content_type = Some(content_type.to_owned());
        self.route(url, Answer::Respond { status: 200, location: None, content_type, body: body.into() });
    }
    pub fn xml(&self, url: &str, incoming_servers: &[String]) {
        self.body(url, "text/xml", document(incoming_servers));
    }
    pub fn status(&self, url: &str, status: u16) {
        self.route(url, Answer::Respond { status, location: None, content_type: None, body: vec![] });
    }
    pub fn redirect(&self, url: &str, location: &str, status: u16) {
        self.route(url, Answer::Respond { status, location: Some(location.to_owned()), content_type: None, body: vec![] });
    }
    pub fn requests(&self) -> Vec<Url> {
        self.requests.lock().unwrap().clone()
    }
    pub fn hosts(&self) -> Vec<String> {
        self.requests().iter().map(|u| u.host_str().unwrap().to_owned()).collect()
    }
}

/// Without a content length, in small parts.
struct FakeBody(Vec<Bytes>);
#[async_trait]
impl HttpBody for FakeBody {
    async fn chunk(&mut self) -> Result<Option<Bytes>, HttpError> {
        Ok(self.0.pop())
    }
}

#[async_trait]
impl HttpTransport for FakeHttp {
    async fn get(&self, url: &Url) -> Result<HttpResponse, HttpError> {
        self.requests.lock().unwrap().push(url.clone());
        let mut key = url.clone();
        key.set_query(None);
        let answer = self.routes.lock().unwrap().get(key.as_str()).cloned();
        match answer {
            Some(Answer::Respond { status, location, content_type, body }) => {
                let parts = body.chunks(1000).rev().map(Bytes::copy_from_slice).collect();
                Ok(HttpResponse { status, location, content_type, content_length: None, body: Box::new(FakeBody(parts)) })
            }
            Some(Answer::Fail) => Err(HttpError("tls")),
            Some(Answer::Hang) => std::future::pending().await,
            None => Ok(HttpResponse {
                status: 404,
                location: None,
                content_type: None,
                content_length: None,
                body: Box::new(FakeBody(vec![])),
            }),
        }
    }
}

#[derive(Clone)]
pub enum MxAnswer {
    Hosts(Vec<&'static str>),
    Fail,
    Hang,
}
pub struct FakeMx {
    pub answer: Mutex<MxAnswer>,
    pub queries: Mutex<Vec<String>>,
}
#[async_trait]
impl MxResolver for FakeMx {
    async fn resolve_mx(&self, ascii_domain: &str) -> Result<Vec<MxHost>, DnsError> {
        self.queries.lock().unwrap().push(ascii_domain.to_owned());
        let answer = self.answer.lock().unwrap().clone();
        match answer {
            MxAnswer::Hosts(hosts) => {
                Ok(hosts.iter().enumerate().map(|(i, h)| MxHost { host: (*h).into(), preference: i as u16 * 10 }).collect())
            }
            MxAnswer::Fail => Err(DnsError(9002)),
            MxAnswer::Hang => std::future::pending().await,
        }
    }
}

pub struct FakeRegistry(pub Vec<Arc<OAuthProviderRegistration>>);
impl FakeRegistry {
    pub fn new(registrations: impl IntoIterator<Item = OAuthProviderRegistration>) -> Self {
        Self(registrations.into_iter().map(Arc::new).collect())
    }
}
impl OAuthProviderRegistry for FakeRegistry {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
        self.0.clone()
    }
    fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
        self.0.iter().find(|r| r.id.eq_ignore_ascii_case(id)).cloned()
    }
    fn find_by_email_domain(&self, email: &str) -> Option<Arc<OAuthProviderRegistration>> {
        let domain = email.rsplit_once('@')?.1.to_lowercase();
        self.0.iter().find(|r| r.email_domains.contains(&domain)).cloned()
    }
}

fn resource(id: &str, protocols: &[MailProtocol], hosts: &[&str], broad: bool) -> OAuthResource {
    OAuthResource {
        id: id.into(),
        protocols: protocols.to_vec(),
        allowed_hosts: hosts.iter().map(|h| (*h).into()).collect(),
        scopes: OAuthScopeSets { read_only: vec!["read".into()], manage: vec!["manage".into()] },
        requires_broad_scope: broad,
    }
}
pub fn registration(
    id: &str,
    client_id: Option<&str>,
    domains: &[&str],
    resources: Vec<OAuthResource>,
) -> OAuthProviderRegistration {
    OAuthProviderRegistration {
        id: id.into(),
        display_name: id.into(),
        client_kind: OAuthClientKind::Msal,
        client_id: client_id.map(Into::into),
        client_secret: None,
        authority: None,
        tenant: None,
        account_types: Default::default(),
        authorization_endpoint: None,
        token_endpoint: None,
        revocation_endpoint: None,
        redirect_uris: vec![],
        resources,
        email_domains: domains.iter().map(|d| (*d).into()).collect(),
        is_built_in: true,
    }
}
pub fn microsoft(client_id: Option<&str>) -> OAuthProviderRegistration {
    registration(
        "microsoft",
        client_id,
        &["outlook.com", "hotmail.com", "live.com", "msn.com"],
        vec![
            resource("graph", &[MailProtocol::MicrosoftGraph], &["graph.microsoft.com"], false),
            resource("outlook-imap", &[MailProtocol::Imap], &["outlook.office365.com"], false),
            resource("outlook-pop", &[MailProtocol::Pop3], &["outlook.office365.com"], false),
        ],
    )
}
pub fn google(client_id: Option<&str>) -> OAuthProviderRegistration {
    registration(
        "google",
        client_id,
        &["gmail.com", "googlemail.com"],
        vec![
            resource("gmail-api", &[MailProtocol::GmailApi], &["gmail.googleapis.com"], false),
            resource("gmail-imap-pop", &[MailProtocol::Imap, MailProtocol::Pop3], &["imap.gmail.com", "pop.gmail.com"], true),
        ],
    )
}

pub struct DiscoveryHarness {
    pub http: Arc<FakeHttp>,
    pub mx: Arc<FakeMx>,
    pub service: Arc<AccountDiscovery>,
}
impl DiscoveryHarness {
    pub fn new() -> Self {
        Self::with([microsoft(None), google(None)])
    }
    pub fn with(registrations: impl IntoIterator<Item = OAuthProviderRegistration>) -> Self {
        let http = Arc::new(FakeHttp::default());
        let mx = Arc::new(FakeMx { answer: Mutex::new(MxAnswer::Hosts(vec![])), queries: Mutex::default() });
        let presets = Arc::new(EmbeddedPresetCatalog::new().unwrap());
        let registry = Arc::new(FakeRegistry::new(registrations));
        let service = Arc::new(AccountDiscovery::new(http.clone(), mx.clone(), presets, registry));
        Self { http, mx, service }
    }
    pub fn mx_answers(&self, answer: MxAnswer) {
        *self.mx.answer.lock().unwrap() = answer;
    }
}
