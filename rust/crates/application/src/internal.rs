//! Helpers shared by the services: locks, cancellation, panics, handler lists and UTF-16 lengths.
use crate::error::{ApplicationError, ApplicationResult};
use std::{
    future::Future,
    panic::{AssertUnwindSafe, catch_unwind},
    pin::pin,
    sync::{Arc, Mutex, MutexGuard, PoisonError, Weak},
};
use tokio_util::sync::CancellationToken;

/// Locks; a panic of another holder does not make the state unusable (every critical section is short and consistent).
pub(crate) fn lock<T: ?Sized>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

/// Fails when the token is cancelled.
pub(crate) fn check(cancel: &CancellationToken) -> ApplicationResult<()> {
    if cancel.is_cancelled() { Err(ApplicationError::Cancelled) } else { Ok(()) }
}

/// Awaits `future` unless the token is cancelled first. Only for futures that may be dropped at any point.
pub(crate) async fn or_cancelled<F: Future>(cancel: &CancellationToken, future: F) -> ApplicationResult<F::Output> {
    tokio::select! {
        biased;
        _ = cancel.cancelled() => Err(ApplicationError::Cancelled),
        result = future => Ok(result),
    }
}

/// Runs a future of another component; a panic in it becomes `None` instead of ending the calling worker.
pub(crate) async fn catch_panic<F: Future>(future: F) -> Option<F::Output> {
    let mut future = pin!(future);
    std::future::poll_fn(move |context| match catch_unwind(AssertUnwindSafe(|| future.as_mut().poll(context))) {
        Ok(poll) => poll.map(Some),
        Err(_) => std::task::Poll::Ready(None),
    })
    .await
}

/// A token that is cancelled when any of several sources is.
pub(crate) struct LinkedToken {
    token: CancellationToken,
    sources: Vec<CancellationToken>,
}

impl LinkedToken {
    pub fn new(sources: &[&CancellationToken]) -> Self {
        let sources: Vec<CancellationToken> = sources.iter().map(|s| (*s).clone()).collect();
        let token = sources[0].child_token();
        for other in &sources[1..] {
            let (token, other) = (token.clone(), other.clone());
            tokio::spawn(async move {
                tokio::select! {
                    _ = other.cancelled() => token.cancel(),
                    _ = token.cancelled() => {}
                }
            });
        }
        Self { token, sources }
    }

    /// The token to pass on. Forwarding from the sources needs a task switch, so decisions use [`Self::is_cancelled`].
    pub fn token(&self) -> &CancellationToken {
        &self.token
    }

    pub fn is_cancelled(&self) -> bool {
        self.sources.iter().any(CancellationToken::is_cancelled)
    }

    pub fn check(&self) -> ApplicationResult<()> {
        if self.is_cancelled() { Err(ApplicationError::Cancelled) } else { Ok(()) }
    }
}

impl Drop for LinkedToken {
    fn drop(&mut self) {
        // Ends the forwarding tasks.
        self.token.cancel();
    }
}

/// Handlers called in the order of their registration. They are held weakly, so a list never keeps a service alive.
pub(crate) struct HandlerList<T: ?Sized> {
    /// The last identifier and the handlers with theirs.
    state: Mutex<(u64, Handlers<T>)>,
}
type Handlers<T> = Vec<(u64, Weak<T>)>;

impl<T: ?Sized + Send + Sync + 'static> HandlerList<T> {
    pub fn new() -> Arc<Self> {
        Arc::new(Self { state: Mutex::new((0, vec![])) })
    }

    pub fn add(self: &Arc<Self>, handler: Weak<T>) -> HandlerRegistration {
        let mut state = lock(&self.state);
        state.0 += 1;
        let id = state.0;
        state.1.push((id, handler));
        let list = Arc::downgrade(self);
        HandlerRegistration(Some(Box::new(move || {
            if let Some(list) = list.upgrade() {
                lock(&list.state).1.retain(|(other, _)| *other != id);
            }
        })))
    }

    pub fn snapshot(&self) -> Vec<Arc<T>> {
        lock(&self.state).1.iter().filter_map(|(_, handler)| handler.upgrade()).collect()
    }
}

/// Removes the handler again when it is dropped.
#[must_use = "dropping the registration removes the handler"]
pub struct HandlerRegistration(Option<Box<dyn FnOnce() + Send + Sync>>);

impl Drop for HandlerRegistration {
    fn drop(&mut self) {
        if let Some(remove) = self.0.take() {
            remove();
        }
    }
}

/// Length in UTF-16 units, the unit of every text limit (as in the .NET application).
pub(crate) fn utf16_len(value: &str) -> usize {
    if value.is_ascii() { value.len() } else { value.chars().map(char::len_utf16).sum() }
}

/// The longest prefix of at most `max` UTF-16 units; characters are never split.
pub(crate) fn utf16_prefix(value: &str, max: usize) -> &str {
    let mut units = 0;
    for (index, c) in value.char_indices() {
        units += c.len_utf16();
        if units > max {
            return &value[..index];
        }
    }
    value
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn linked_token_follows_every_source_and_ends_its_tasks() {
        let (a, b) = (CancellationToken::new(), CancellationToken::new());
        let linked = LinkedToken::new(&[&a, &b]);
        assert!(!linked.is_cancelled());
        b.cancel();
        assert!(linked.is_cancelled());
        linked.token().cancelled().await;
        assert!(!a.is_cancelled());
    }

    #[test]
    fn text_limits_count_utf16_units_without_splitting_characters() {
        assert_eq!(utf16_len("a😀"), 3);
        assert_eq!(utf16_prefix("a😀b", 2), "a");
        assert_eq!(utf16_prefix("a😀b", 3), "a😀");
        assert_eq!(utf16_prefix("abc", 9), "abc");
    }

    #[tokio::test]
    async fn catch_panic_contains_a_panic() {
        assert_eq!(catch_panic(async { 1 }).await, Some(1));
        assert_eq!(
            catch_panic(async {
                if true {
                    panic!("expected in this test")
                }
            })
            .await,
            None
        );
    }
}
