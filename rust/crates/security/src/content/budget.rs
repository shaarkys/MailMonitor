use mailmonitor_core::CancellationToken;
use std::time::{Duration, Instant};

/// Why processing stopped early.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Stop {
    Cancelled,
    TimedOut,
    /// A size or depth limit of the current step.
    Limit,
}

/// Time and cancellation of one message.
#[derive(Clone, Copy)]
pub(crate) struct Budget<'a> {
    cancel: &'a CancellationToken,
    deadline: Option<Instant>,
}

impl<'a> Budget<'a> {
    pub fn new(cancel: &'a CancellationToken, timeout: Option<Duration>) -> Self {
        Self { cancel, deadline: timeout.and_then(|timeout| Instant::now().checked_add(timeout)) }
    }
    /// The same budget with at most `limit` from now on.
    pub fn at_most(self, limit: Duration) -> Self {
        let limit = Instant::now().checked_add(limit);
        Self { deadline: self.deadline.into_iter().chain(limit).min(), ..self }
    }
    pub fn check(&self) -> Result<(), Stop> {
        if self.cancel.is_cancelled() {
            Err(Stop::Cancelled)
        } else if self.deadline.is_some_and(|deadline| Instant::now() >= deadline) {
            Err(Stop::TimedOut)
        } else {
            Ok(())
        }
    }
}
