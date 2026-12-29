//! Runs blocking work off the async threads.
use tracing::dispatcher;

/// Runs `work` on the blocking pool with the caller's log subscriber. Dropping the future does not interrupt started work,
/// so a file or transaction is always completed. A panic is passed on to the caller.
pub(crate) async fn blocking<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static) -> T {
    let log = dispatcher::get_default(Clone::clone);
    match tokio::task::spawn_blocking(move || dispatcher::with_default(&log, work)).await {
        Ok(value) => value,
        Err(error) if error.is_panic() => std::panic::resume_unwind(error.into_panic()),
        // The runtime is shutting down: nobody is left to use a result.
        Err(_) => std::future::pending().await,
    }
}
