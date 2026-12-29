//! Collects the log of the whole test process. A scoped subscriber would miss worker threads and callsites that another
//! test registered first.
use std::{
    io::Write,
    sync::{Mutex, Once},
};

static LOG: Mutex<Vec<u8>> = Mutex::new(vec![]);

struct Writer;
impl Write for Writer {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        LOG.lock().unwrap().extend_from_slice(bytes);
        Ok(bytes.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

pub fn start() {
    static START: Once = Once::new();
    START.call_once(|| {
        let subscriber = tracing_subscriber::fmt().with_max_level(tracing::Level::TRACE).with_ansi(false).with_writer(|| Writer);
        tracing::subscriber::set_global_default(subscriber.finish()).unwrap();
        tracing::callsite::rebuild_interest_cache();
    });
}

/// Everything logged so far by a module and its children, from all tests.
pub fn lines_of(module: &str) -> String {
    let log = String::from_utf8_lossy(&LOG.lock().unwrap()).into_owned();
    log.lines().filter(|l| l.contains(module)).collect::<Vec<_>>().join("\n")
}
