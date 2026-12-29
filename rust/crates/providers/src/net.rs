//! Byte transport with strict limits: every wait has a time limit and can be cancelled, every line has a length limit.
//!
//! Credentials pass through the write path, therefore nothing here is logged. The caller must drop the transport after any
//! error other than [`WireError::Refused`]; a partly written command or partly read answer cannot be continued.
use crate::errors::{WireError, WireResult};
use mailmonitor_core::CancellationToken;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio_rustls::client::TlsStream;

const READ_CHUNK: usize = 16 * 1024;

pub enum Stream {
    Plain(TcpStream),
    Tls(Box<TlsStream<TcpStream>>),
}

pub struct Transport {
    stream: Stream,
    buffer: Vec<u8>,
    start: usize,
    received: u64,
    pub timeout: Duration,
}

impl Transport {
    pub fn new(stream: Stream, timeout: Duration) -> Self {
        Self { stream, buffer: Vec::new(), start: 0, received: 0, timeout }
    }

    /// TLS 1.2 or 1.3 is active. The client configuration allows no other version.
    pub fn is_tls(&self) -> bool {
        matches!(self.stream, Stream::Tls(_))
    }

    /// Gives back the plain connection for the TLS handshake. `None` when the server already sent something: whatever arrives
    /// between the answer to STARTTLS and the handshake was not protected and may come from an attacker.
    pub fn into_plain(self) -> Option<TcpStream> {
        match self.stream {
            Stream::Plain(stream) if self.start == self.buffer.len() => Some(stream),
            _ => None,
        }
    }

    pub fn buffered(&self) -> &[u8] {
        &self.buffer[self.start..]
    }

    /// Total number of bytes received.
    pub fn received(&self) -> u64 {
        self.received
    }

    pub fn consume(&mut self, count: usize) {
        self.start += count;
        debug_assert!(self.start <= self.buffer.len());
        if self.start == self.buffer.len() {
            self.start = 0;
            self.buffer.clear();
            self.buffer.shrink_to(4 * READ_CHUNK);
        }
    }

    /// Waits for at least one more byte, at most for the operation timeout. Can be dropped at any time without losing data.
    pub async fn fill(&mut self, cancel: &CancellationToken) -> WireResult<()> {
        let timeout = self.timeout;
        tokio::select! {
            biased;
            _ = cancel.cancelled() => Err(WireError::Cancelled),
            result = self.fill_unbounded() => result,
            _ = tokio::time::sleep(timeout) => Err(WireError::Timeout),
        }
    }

    /// Like [`Self::fill`] without time limit and cancellation; only for IDLE, whose caller has its own watchdog.
    pub async fn fill_unbounded(&mut self) -> WireResult<()> {
        if self.start > 0 {
            self.buffer.drain(..self.start);
            self.start = 0;
        }
        self.buffer.reserve(READ_CHUNK);
        let count = match &mut self.stream {
            Stream::Plain(stream) => stream.read_buf(&mut self.buffer).await?,
            Stream::Tls(stream) => stream.read_buf(&mut self.buffer).await?,
        };
        self.received += count as u64;
        if count == 0 { Err(WireError::Closed) } else { Ok(()) }
    }

    pub async fn write(&mut self, data: &[u8], cancel: &CancellationToken) -> WireResult<()> {
        let timeout = self.timeout;
        let write = async {
            match &mut self.stream {
                Stream::Plain(stream) => {
                    stream.write_all(data).await?;
                    stream.flush().await
                }
                Stream::Tls(stream) => {
                    stream.write_all(data).await?;
                    stream.flush().await
                }
            }
        };
        tokio::select! {
            biased;
            _ = cancel.cancelled() => Err(WireError::Cancelled),
            result = write => Ok(result?),
            _ = tokio::time::sleep(timeout) => Err(WireError::Timeout),
        }
    }

    /// One line without its line end (CR LF, or LF alone). `TooLarge` when it is longer than `max` bytes.
    pub async fn read_line(&mut self, max: usize, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
        let mut line = self.read_raw_line(max, cancel).await?;
        line.pop();
        if line.last() == Some(&b'\r') {
            line.pop();
        }
        Ok(line)
    }

    /// One line with its line end, which does not count towards `max`.
    pub async fn read_raw_line(&mut self, max: usize, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
        let max = max.saturating_add(2);
        let mut searched = 0;
        loop {
            let data = self.buffered();
            if let Some(position) = data[searched..].iter().position(|b| *b == b'\n') {
                let end = searched + position + 1;
                if end > max {
                    return Err(WireError::TooLarge);
                }
                let line = data[..end].to_vec();
                self.consume(end);
                return Ok(line);
            }
            searched = data.len();
            if searched >= max {
                return Err(WireError::TooLarge);
            }
            self.fill(cancel).await?;
        }
    }

    /// Closes the connection. The TLS goodbye is best effort.
    pub async fn close(mut self) {
        let shutdown = async {
            match &mut self.stream {
                Stream::Plain(stream) => stream.shutdown().await,
                Stream::Tls(stream) => stream.shutdown().await,
            }
        };
        let _ = tokio::time::timeout(Duration::from_secs(2), shutdown).await;
    }
}
