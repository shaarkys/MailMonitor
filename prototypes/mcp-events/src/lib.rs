//! Prototype for steps A1 and A2: does ChatGPT recognise the tool and the event, and does an event wake a Dot?
//!
//! Synthetic data only. It reads no mailbox, no MailMonitor configuration and no database. The only
//! outgoing connections are the signed calls to the callback address of a subscription.

pub mod callback;
pub mod cases;
mod dpapi;
pub mod http;
pub mod server;
pub mod signing;
pub mod subscriptions;
