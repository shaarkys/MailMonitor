//! Not implemented yet: the signature is fixed, the body is to be written.

use crate::app::App;
use mailmonitor_core::accounts::AccountId;
use std::rc::Rc;

/// Values of a message that a new rule starts with.
pub struct RuleSeed {
    pub account_id: AccountId,
    pub sender: Option<String>,
    pub subject: String,
}

pub async fn show(_app: &Rc<App>, _seed: Option<RuleSeed>) {}
