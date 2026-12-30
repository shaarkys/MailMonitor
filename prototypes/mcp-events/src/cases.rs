//! Synthetic cases. A case belongs to one principal and expires.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, SystemTime};

/// The case for the manual test in ChatGPT.
pub const MANUAL_CASE: &str = "demo-manual";
/// The profile of the manual case.
pub const DEMO_PROFILE: &str = "demo-security";
const MAX_CASES: usize = 100;

/// Who sent a request, as established by the bearer token. Never taken from a header or a parameter.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Principal(pub String);

/// The time source; tests use their own.
pub type Clock = Arc<dyn Fn() -> SystemTime + Send + Sync>;

#[derive(Clone)]
pub struct Case {
    pub id: String,
    pub profile_id: String,
    /// Proves that the reader called `get_case`: it appears nowhere else but on the local console.
    pub code: String,
    pub owner: Principal,
    expires: SystemTime,
}

/// The reason is only for the local log. The caller gets the same answer for all of them, so that IDs cannot be probed.
#[derive(Debug, PartialEq, Eq)]
pub enum Denied {
    Unknown,
    OtherOwner,
    Expired,
}

pub struct Cases {
    clock: Clock,
    lifetime: Duration,
    cases: Mutex<HashMap<String, Case>>,
}

impl Cases {
    pub fn new(clock: Clock, lifetime: Duration) -> Self {
        Self { clock, lifetime, cases: Mutex::default() }
    }

    /// Creates the fixed case for the manual test, with a new code.
    pub fn create_manual(&self, owner: &Principal) -> Result<Case, String> {
        self.insert(MANUAL_CASE.into(), DEMO_PROFILE, owner)
    }

    /// Creates a case with an opaque random ID.
    pub fn create(&self, profile_id: &str, owner: &Principal) -> Result<Case, String> {
        self.insert(format!("case-{}", random_hex::<16>()?), profile_id, owner)
    }

    fn insert(&self, id: String, profile_id: &str, owner: &Principal) -> Result<Case, String> {
        let now = (self.clock)();
        let case = Case {
            id: id.clone(),
            profile_id: profile_id.into(),
            code: format!("MM-{}", random_hex::<6>()?),
            owner: owner.clone(),
            expires: now + self.lifetime,
        };
        let mut cases = self.cases.lock().unwrap_or_else(PoisonError::into_inner);
        cases.retain(|_, c| c.expires > now);
        if cases.len() >= MAX_CASES && !cases.contains_key(&id) {
            return Err(format!("at most {MAX_CASES} cases at a time"));
        }
        cases.insert(id, case.clone());
        Ok(case)
    }

    pub fn get(&self, id: &str, caller: &Principal) -> Result<Case, Denied> {
        let cases = self.cases.lock().unwrap_or_else(PoisonError::into_inner);
        let case = cases.get(id).ok_or(Denied::Unknown)?;
        if case.owner != *caller {
            return Err(Denied::OtherOwner);
        }
        if case.expires <= (self.clock)() {
            return Err(Denied::Expired);
        }
        Ok(case.clone())
    }
}

pub fn random_hex<const N: usize>() -> Result<String, String> {
    let mut bytes = [0u8; N];
    getrandom::fill(&mut bytes).map_err(|e| format!("no random numbers: {e}"))?;
    Ok(bytes.iter().map(|b| format!("{b:02x}")).collect())
}
