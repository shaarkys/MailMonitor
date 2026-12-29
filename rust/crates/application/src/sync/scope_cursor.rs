//! Encodes, in the cursor the cache stores per scope, whether the scope's initial listing has been completed.
//!
//! The marker is written in the same transaction as the page it belongs to, so "initial" survives failures, cancellations
//! and restarts. The strings are those of the .NET application (the database is shared). Providers never see them.
//! - no stored cursor: the initial listing has not started;
//! - [`INITIAL_PAGE_PREFIX`] + provider cursor: the initial listing is in progress;
//! - [`COMPLETED_WITHOUT_CURSOR`]: the listing completed, but the provider keeps no cursor (POP3);
//! - anything else: the provider cursor of a scope whose initial listing completed.

pub(crate) const INITIAL_PAGE_PREFIX: &str = "mailmonitor:initial-page:";
pub(crate) const COMPLETED_WITHOUT_CURSOR: &str = "mailmonitor:initial-complete";

/// The provider cursor and whether the initial listing completed.
pub(crate) fn decode(stored: Option<String>) -> (Option<String>, bool) {
    match stored {
        None => (None, false),
        Some(stored) if stored == COMPLETED_WITHOUT_CURSOR => (None, true),
        Some(stored) => match stored.strip_prefix(INITIAL_PAGE_PREFIX) {
            Some(cursor) => (Some(cursor.to_owned()), false),
            None => (Some(stored), true),
        },
    }
}

/// The value to store. An unfinished listing without a continuation cursor restarts from scratch next time.
pub(crate) fn encode(provider_cursor: Option<&str>, initial_listing_completed: bool) -> Option<String> {
    if initial_listing_completed {
        Some(provider_cursor.unwrap_or(COMPLETED_WITHOUT_CURSOR).to_owned())
    } else {
        provider_cursor.map(|cursor| format!("{INITIAL_PAGE_PREFIX}{cursor}"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stored_strings_round_trip_and_match_the_dotnet_application() {
        for (cursor, completed, stored) in [
            (None, false, None),
            (None, true, Some("mailmonitor:initial-complete")),
            (Some("c1"), false, Some("mailmonitor:initial-page:c1")),
            (Some("c1"), true, Some("c1")),
        ] {
            assert_eq!(encode(cursor, completed).as_deref(), stored);
            assert_eq!(decode(stored.map(str::to_owned)), (cursor.map(str::to_owned), completed));
        }
    }
}
