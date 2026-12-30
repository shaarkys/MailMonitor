//! Usage: see README.md.

use std::path::PathBuf;
use std::sync::Arc;
use std::time::{Duration, SystemTime};

use prototype::callback::HttpsTransport;
use prototype::cases::{Case, Cases, Clock, DEMO_PROFILE, Principal};
use prototype::http::{Tokens, bind, router};
use prototype::server::{Log, Server};
use prototype::subscriptions::{EncryptedFile, Event, Subscriptions};
use tokio::io::{AsyncBufReadExt, BufReader};

const TOKEN_VARIABLE: &str = "MAILMONITOR_PROTOTYPE_TOKEN";
const LIFETIME: Duration = Duration::from_secs(24 * 3600);
const COMMANDS: &str = "Commands: event = new case and event, repeat = the last event again, other = event of another profile,
          status = subscriptions, block = end them and refuse new ones, allow = accept them again, new = case only, quit";

fn show(case: &Case) {
    println!("case {} (profile {}): expected control code {}", case.id, case.profile_id, case.code);
}

/// Sends in the background, so that commands work during repeated attempts.
fn send(subscriptions: &Arc<Subscriptions>, event: Event) {
    let subscriptions = subscriptions.clone();
    tokio::spawn(async move { subscriptions.publish(&event).await });
}

#[tokio::main]
async fn main() -> Result<(), String> {
    let mut arguments = std::env::args().skip(1);
    let port = match arguments.next() {
        None => 8791,
        Some(text) => text.parse().map_err(|_| "usage: mcp-events-prototype [port] [state file]")?,
    };
    let file = PathBuf::from(arguments.next().unwrap_or_else(|| "state/subscriptions.bin".into()));
    let token = std::env::var(TOKEN_VARIABLE).map_err(|_| format!("set {TOKEN_VARIABLE} first, see README.md"))?;
    let owner = Principal("local-owner".into());
    let tokens = Tokens::new(&[(&token, owner.clone())])?;
    let clock: Clock = Arc::new(SystemTime::now);
    let cases = Arc::new(Cases::new(clock.clone(), LIFETIME));
    let log: Log = Arc::new(|line| println!("  > {line}"));
    let subscriptions = Subscriptions::open(clock, Arc::new(HttpsTransport::new()?), Arc::new(EncryptedFile(file)), log.clone())
        .map_err(|e| format!("saved subscriptions: {e}"))?;
    let subscriptions = Arc::new(subscriptions);
    let server = Server { cases: cases.clone(), subscriptions: subscriptions.clone(), log };
    let listener = bind(port).await.map_err(|e| format!("port {port}: {e}"))?;

    println!("MCP endpoint: http://{}/mcp (this computer only)", listener.local_addr().map_err(|e| e.to_string())?);
    show(&cases.create_manual(&owner)?);
    println!("active subscriptions: {}", subscriptions.status().len());
    println!("{COMMANDS}");

    let app = router(server, tokens);
    let web = tokio::spawn(async move { axum::serve(listener, app).await });
    let mut last = None;
    let mut lines = BufReader::new(tokio::io::stdin()).lines();
    while let Ok(Some(line)) = lines.next_line().await {
        match line.trim() {
            "" => {}
            "new" => show(&cases.create(DEMO_PROFILE, &owner)?),
            command @ ("event" | "other") => {
                let case = cases.create(if command == "event" { DEMO_PROFILE } else { "demo-other" }, &owner)?;
                show(&case);
                let event = Event::new(&case, SystemTime::now())?;
                if command == "event" {
                    last = Some(event.clone());
                }
                send(&subscriptions, event);
            }
            "repeat" => match &last {
                Some(event) => send(&subscriptions, event.clone()),
                None => println!("There was no event yet."),
            },
            "status" => match subscriptions.status() {
                list if list.is_empty() => println!("no active subscription"),
                list => list.iter().for_each(|s| println!("subscription: {s}")),
            },
            "block" => match subscriptions.block().await {
                Ok(()) => println!("All subscriptions ended; new ones are refused."),
                Err(_) => println!("All subscriptions ended, but the saved ones could not be deleted."),
            },
            "allow" => {
                subscriptions.allow();
                println!("New subscriptions are accepted.");
            }
            "quit" => return Ok(()),
            _ => println!("{COMMANDS}"),
        }
    }
    // No console input (started in the background): run until the process is ended.
    web.await.map_err(|e| e.to_string())?.map_err(|e| e.to_string())
}
