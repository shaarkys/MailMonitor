//! What both servers share: a listener on 127.0.0.1, TLS (also in the middle of a connection) and a record of all commands.
use super::{HOST, LOOPBACK, TestCertificate};
use std::io;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio_rustls::{TlsAcceptor, server::TlsStream};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TlsMode {
    Implicit,
    StartTls,
    /// Plain greeting without an offer to upgrade, like after an attacker removed it.
    StartTlsNotOffered,
}

#[derive(Clone, Debug)]
pub struct Received {
    pub command: String,
    pub over_tls: bool,
}

impl Received {
    pub fn is(&self, prefix: &str) -> bool {
        self.command.get(..prefix.len()).is_some_and(|c| c.eq_ignore_ascii_case(prefix))
    }
    pub fn is_credential(&self) -> bool {
        ["LOGIN", "AUTH", "USER", "PASS"].iter().any(|c| self.is(c))
    }
}

pub type Handler = std::pin::Pin<Box<dyn Future<Output = io::Result<()>> + Send>>;

pub struct Core {
    pub mode: TlsMode,
    pub port: u16,
    transcript: Mutex<Vec<Received>>,
    connections: AtomicUsize,
    acceptor: TlsAcceptor,
}

impl Core {
    /// Every connection is handled by `handle` until it returns or fails.
    pub async fn start(
        mode: TlsMode,
        certificate: Option<&TestCertificate>,
        handle: impl Fn(Connection) -> Handler + Send + Sync + 'static,
    ) -> Arc<Self> {
        let certificate = certificate.unwrap_or(&LOOPBACK);
        #[allow(deprecated)]
        let crypto = Arc::new(rustls::crypto::ring::default_provider());
        let config = rustls::ServerConfig::builder_with_provider(crypto)
            .with_safe_default_protocol_versions()
            .unwrap()
            .with_no_client_auth()
            .with_single_cert(vec![certificate.der.clone()], certificate.key.clone_key())
            .unwrap();
        let listener = TcpListener::bind((HOST, 0)).await.unwrap();
        let core = Arc::new(Self {
            mode,
            port: listener.local_addr().unwrap().port(),
            transcript: Mutex::default(),
            connections: AtomicUsize::new(0),
            acceptor: TlsAcceptor::from(Arc::new(config)),
        });
        let (shared, handle) = (core.clone(), Arc::new(handle));
        tokio::spawn(async move {
            while let Ok((stream, _)) = listener.accept().await {
                shared.connections.fetch_add(1, Ordering::SeqCst);
                let (core, handle) = (shared.clone(), handle.clone());
                // Errors are expected: the client goes away, the handshake fails or the test wants the connection dropped.
                tokio::spawn(async move {
                    let mut connection = Connection { stream: Some(Stream::Plain(stream)), pending: vec![], core };
                    if connection.core.mode == TlsMode::Implicit && connection.upgrade().await.is_err() {
                        return;
                    }
                    let _ = handle(connection).await;
                });
            }
        });
        core
    }

    pub fn transcript(&self) -> Vec<Received> {
        self.transcript.lock().unwrap().clone()
    }
    pub fn count(&self, prefix: &str) -> usize {
        self.transcript().iter().filter(|r| r.is(prefix)).count()
    }
    pub fn received(&self, prefix: &str) -> bool {
        self.count(prefix) > 0
    }
    pub fn connections(&self) -> usize {
        self.connections.load(Ordering::SeqCst)
    }
    pub fn got_credentials(&self) -> bool {
        self.transcript().iter().any(Received::is_credential)
    }
}

enum Stream {
    Plain(TcpStream),
    Tls(Box<TlsStream<TcpStream>>),
}

pub struct Connection {
    stream: Option<Stream>,
    pending: Vec<u8>,
    core: Arc<Core>,
}

pub fn dropped<T>() -> io::Result<T> {
    Err(io::Error::other("the test drops the connection"))
}

impl Connection {
    pub fn is_tls(&self) -> bool {
        matches!(self.stream, Some(Stream::Tls(_)))
    }
    pub fn mode(&self) -> TlsMode {
        self.core.mode
    }
    pub fn record(&self, command: &str) {
        self.core.transcript.lock().unwrap().push(Received { command: command.to_owned(), over_tls: self.is_tls() });
    }

    pub async fn upgrade(&mut self) -> io::Result<()> {
        if let Some(Stream::Plain(stream)) = self.stream.take() {
            self.stream = Some(Stream::Tls(Box::new(self.core.acceptor.accept(stream).await?)));
        }
        Ok(())
    }

    async fn read_byte(&mut self) -> io::Result<u8> {
        match &mut self.stream {
            Some(Stream::Plain(stream)) => stream.read_u8().await,
            Some(Stream::Tls(stream)) => stream.read_u8().await,
            None => dropped(),
        }
    }

    /// Without its line end. May be dropped and called again; reads byte by byte, so nothing of a TLS handshake is swallowed.
    pub async fn line(&mut self) -> io::Result<String> {
        loop {
            match self.read_byte().await? {
                b'\n' => {
                    let line = std::mem::take(&mut self.pending);
                    return Ok(String::from_utf8_lossy(line.strip_suffix(b"\r").unwrap_or(&line)).into_owned());
                }
                byte => self.pending.push(byte),
            }
        }
    }

    pub async fn exactly(&mut self, count: usize) -> io::Result<Vec<u8>> {
        let mut data = vec![];
        while data.len() < count {
            data.push(self.read_byte().await?);
        }
        Ok(data)
    }

    pub async fn send(&mut self, data: &[u8]) -> io::Result<()> {
        match &mut self.stream {
            Some(Stream::Plain(stream)) => stream.write_all(data).await,
            Some(Stream::Tls(stream)) => {
                stream.write_all(data).await?;
                stream.flush().await
            }
            None => dropped(),
        }
    }
    pub async fn say(&mut self, line: &str) -> io::Result<()> {
        self.send(format!("{line}\r\n").as_bytes()).await
    }
}

/// `\0user\0password`, base64.
pub fn check_plain(response: &str) -> bool {
    use base64::Engine;
    let wanted = format!("\0{}\0{}", super::USER, super::PASSWORD);
    base64::engine::general_purpose::STANDARD.decode(response).is_ok_and(|r| r == wanted.as_bytes())
}

pub fn check_xoauth2(response: &str) -> bool {
    use base64::Engine;
    let wanted = format!("user={}\x01auth=Bearer {}\x01\x01", super::USER, super::TOKEN);
    base64::engine::general_purpose::STANDARD.decode(response).is_ok_and(|r| r == wanted.as_bytes())
}

/// The header block with its empty line.
pub fn header_block(raw: &str) -> &str {
    raw.find("\r\n\r\n").map_or(raw, |end| &raw[..end + 4])
}
