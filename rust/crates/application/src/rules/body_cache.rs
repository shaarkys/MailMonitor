use crate::internal::{lock, utf16_len};
use mailmonitor_core::messages::MessageKey;
use std::{
    collections::{BTreeMap, HashMap},
    sync::{Arc, Mutex},
};

/// Small in-memory LRU of plain-text bodies fetched for rules, so re-evaluations do not download a message again. Bounded
/// by entries and total UTF-16 units; never persisted.
pub(crate) struct RuleBodyCache {
    max_entries: usize,
    max_total_chars: usize,
    state: Mutex<State>,
}

#[derive(Default)]
struct State {
    entries: HashMap<MessageKey, Entry>,
    /// Least recently used first.
    order: BTreeMap<u64, MessageKey>,
    next_use: u64,
    total_chars: usize,
}

struct Entry {
    text: Arc<str>,
    chars: usize,
    last_use: u64,
}

impl Default for RuleBodyCache {
    fn default() -> Self {
        Self::new(64, 2 * 1024 * 1024)
    }
}

impl RuleBodyCache {
    pub fn new(max_entries: usize, max_total_chars: usize) -> Self {
        Self { max_entries, max_total_chars, state: Default::default() }
    }

    #[cfg(test)]
    pub fn len(&self) -> usize {
        lock(&self.state).entries.len()
    }

    pub fn try_get(&self, key: &MessageKey) -> Option<Arc<str>> {
        let state = &mut *lock(&self.state);
        let entry = state.entries.get_mut(key)?;
        state.next_use += 1;
        state.order.remove(&entry.last_use);
        state.order.insert(state.next_use, key.clone());
        entry.last_use = state.next_use;
        Some(entry.text.clone())
    }

    pub fn add(&self, key: MessageKey, text: Arc<str>) {
        let chars = utf16_len(&text);
        if chars > self.max_total_chars {
            return;
        }
        let state = &mut *lock(&self.state);
        state.remove(&key);
        state.next_use += 1;
        state.order.insert(state.next_use, key.clone());
        state.entries.insert(key, Entry { text, chars, last_use: state.next_use });
        state.total_chars += chars;
        while state.entries.len() > self.max_entries || state.total_chars > self.max_total_chars {
            let Some((_, oldest)) = state.order.pop_first() else { break };
            state.remove(&oldest);
        }
    }

    pub fn clear(&self) {
        *lock(&self.state) = State::default();
    }
}

impl State {
    fn remove(&mut self, key: &MessageKey) {
        if let Some(entry) = self.entries.remove(key) {
            self.order.remove(&entry.last_use);
            self.total_chars -= entry.chars;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::accounts::AccountId;

    #[test]
    fn body_cache_is_bounded_by_count_and_size() {
        let cache = RuleBodyCache::new(2, 10);
        let account = AccountId::new_random();
        let [a, b, c] = ["a", "b", "c"].map(|id| MessageKey::new(account, id));
        cache.add(a.clone(), "1234".into());
        cache.add(b.clone(), "1234".into());
        // Reading makes "a" the most recently used entry.
        assert_eq!(cache.try_get(&a).as_deref(), Some("1234"));
        cache.add(c.clone(), "12".into());
        assert_eq!(cache.len(), 2);
        assert!(cache.try_get(&b).is_none());

        // Too much text in total evicts the oldest entry; a text over the limit is not kept at all.
        cache.add(c.clone(), "1234567".into());
        assert!(cache.try_get(&a).is_none());
        assert_eq!(cache.len(), 1);
        cache.add(a.clone(), "12345678901".into());
        assert!(cache.try_get(&a).is_none());
        cache.clear();
        assert_eq!(cache.len(), 0);
        cache.add(b, "1234567890".into());
        assert_eq!(cache.len(), 1);
    }
}
