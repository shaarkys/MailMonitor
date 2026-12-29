//! Not implemented yet: the signature is fixed, the body is to be written.

use crate::app::App;
use mailmonitor_core::import::ImportSourceKind;
use std::rc::Rc;

/// Returns whether the accounts window should open afterwards.
pub async fn show(_app: &Rc<App>, _source: ImportSourceKind) -> bool {
    false
}
