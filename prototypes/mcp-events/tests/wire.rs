//! Talks to the real server over loopback HTTP and checks the JSON on the wire, not the types of the library.

use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

use prototype::cases::{Case, Cases, DEMO_PROFILE, MANUAL_CASE, Principal};
use prototype::http::{Tokens, bind, router};
use prototype::server::{Log, Server};
use prototype::subscriptions::Subscriptions;
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;

const TOKEN: &str = "test-token-of-the-owner-0123456789abcdef";
const OTHER: &str = "test-token-of-another-0123456789abcdef";
mod common;
use common::{Memory, Receiver};

const SECRET: &str = "whsec_c3ludGhldGljLXNlY3JldC1mb3ItdGVzdHMtb25seQ==";

struct Running {
    address: SocketAddr,
    cases: Arc<Cases>,
    now: Arc<Mutex<SystemTime>>,
    log: Arc<Mutex<Vec<String>>>,
    manual: Case,
    receiver: Arc<Receiver>,
}

struct Answer {
    status: u16,
    session: Option<String>,
    body: Value,
}

async fn start() -> Running {
    let now = Arc::new(Mutex::new(SystemTime::UNIX_EPOCH + Duration::from_secs(1_800_000_000)));
    let clock = now.clone();
    let clock: prototype::cases::Clock = Arc::new(move || *clock.lock().unwrap());
    let cases = Arc::new(Cases::new(clock.clone(), Duration::from_secs(600)));
    let owner = Principal("owner".into());
    let manual = cases.create_manual(&owner).unwrap();
    let log = Arc::new(Mutex::new(Vec::new()));
    let sink = log.clone();
    let sink: Log = Arc::new(move |line| sink.lock().unwrap().push(line.to_owned()));
    let receiver = Arc::new(Receiver::default());
    let subscriptions = Subscriptions::open(clock, receiver.clone(), Arc::new(Memory::default()), sink.clone()).unwrap();
    let server = Server { cases: cases.clone(), subscriptions: Arc::new(subscriptions), log: sink };
    let tokens = Tokens::new(&[(TOKEN, owner), (OTHER, Principal("other".into()))]).unwrap();
    let listener = bind(0).await.unwrap();
    let address = listener.local_addr().unwrap();
    tokio::spawn(async move { axum::serve(listener, router(server, tokens)).await.unwrap() });
    Running { address, cases, now, log, manual, receiver }
}

impl Running {
    async fn post(&self, headers: &[(&str, &str)], body: &Value) -> Answer {
        let body = body.to_string();
        let host = self.address.to_string();
        let mut request = String::from("POST /mcp HTTP/1.1\r\n");
        if !headers.iter().any(|(n, _)| *n == "Host") {
            request += &format!("Host: {host}\r\n");
        }
        for (name, value) in headers {
            request += &format!("{name}: {value}\r\n");
        }
        request += &format!(
            "Accept: application/json, text/event-stream\r\nContent-Type: application/json\r\nUser-Agent: wire-test\r\n\
             Connection: close\r\nContent-Length: {}\r\n\r\n{body}",
            body.len()
        );
        let exchange = async {
            let mut stream = TcpStream::connect(self.address).await.unwrap();
            stream.write_all(request.as_bytes()).await.unwrap();
            let mut raw = Vec::new();
            stream.read_to_end(&mut raw).await.unwrap();
            raw
        };
        parse(&tokio::time::timeout(Duration::from_secs(10), exchange).await.expect("no answer"))
    }

    /// The handshake of MCP versions before 2026-07-28, as ChatGPT documents it.
    async fn connect(&self, token: &str) -> (String, Value) {
        let bearer = format!("Bearer {token}");
        let hello = json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": { "name": "wire\u{1b}[31m-test", "version": "1" } } });
        let answer = self.post(&[("Authorization", &bearer)], &hello).await;
        assert_eq!(answer.status, 200);
        let session = answer.session.expect("session");
        let ready = json!({ "jsonrpc": "2.0", "method": "notifications/initialized" });
        let accepted = self.post(&[("Authorization", &bearer), ("Mcp-Session-Id", &session)], &ready).await;
        assert_eq!(accepted.status, 202);
        (session, answer.body)
    }

    async fn call(&self, token: &str, session: &str, method: &str, params: Value) -> Value {
        let request = json!({ "jsonrpc": "2.0", "id": 7, "method": method, "params": params });
        let headers = [("Authorization", &*format!("Bearer {token}")), ("Mcp-Session-Id", session)];
        let answer = self.post(&headers, &request).await;
        assert_eq!(answer.status, 200, "{method}: {}", answer.body);
        assert_eq!(answer.body["id"], 7);
        answer.body
    }

    async fn get_case(&self, token: &str, session: &str, id: &str) -> Value {
        self.call(token, session, "tools/call", json!({ "name": "get_case", "arguments": { "case_id": id } })).await["result"]
            .clone()
    }

    fn log(&self) -> String {
        self.log.lock().unwrap().join("\n")
    }
}

fn parse(raw: &[u8]) -> Answer {
    let split = raw.windows(4).position(|w| w == b"\r\n\r\n").expect("header end");
    let head = String::from_utf8_lossy(&raw[..split]).to_string();
    let field = |name: &str| {
        head.lines().find_map(|l| l.split_once(": ").filter(|(n, _)| n.eq_ignore_ascii_case(name)).map(|(_, v)| v.to_owned()))
    };
    let mut body = raw[split + 4..].to_vec();
    if field("transfer-encoding").is_some_and(|v| v == "chunked") {
        body = dechunk(&body);
    }
    let text = String::from_utf8(body).unwrap();
    let json = if field("content-type").is_some_and(|v| v.starts_with("text/event-stream")) {
        text.lines().filter_map(|l| l.strip_prefix("data:")).find_map(|d| serde_json::from_str(d.trim()).ok())
    } else {
        serde_json::from_str(&text).ok()
    };
    Answer {
        status: head.split(' ').nth(1).unwrap().parse().unwrap(),
        session: field("mcp-session-id"),
        body: json.unwrap_or(Value::Null),
    }
}

fn dechunk(mut data: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    while let Some(end) = data.windows(2).position(|w| w == b"\r\n") {
        let size = usize::from_str_radix(std::str::from_utf8(&data[..end]).unwrap(), 16).unwrap();
        if size == 0 {
            break;
        }
        out.extend_from_slice(&data[end + 2..end + 2 + size]);
        data = &data[end + 2 + size + 2..];
    }
    out
}

#[tokio::test]
async fn handshake_announces_tools_and_events() {
    let s = start().await;
    let (_, answer) = s.connect(TOKEN).await;
    let result = &answer["result"];
    assert_eq!(result["protocolVersion"], "2025-03-26");
    assert_eq!(result["capabilities"]["events"], json!({}));
    assert!(result["capabilities"]["tools"].is_object());
    assert_eq!(result["serverInfo"]["name"], "mailmonitor-events-prototype");
}

#[tokio::test]
async fn discover_of_the_new_version_announces_events() {
    let s = start().await;
    let request = json!({ "jsonrpc": "2.0", "id": 1, "method": "server/discover", "params": { "_meta": {
        "io.modelcontextprotocol/protocolVersion": "2026-07-28",
        "io.modelcontextprotocol/clientInfo": { "name": "wire-test", "version": "1" },
        "io.modelcontextprotocol/clientCapabilities": {} } } });
    let bearer = format!("Bearer {TOKEN}");
    let headers = [("Authorization", &*bearer), ("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "server/discover")];
    let answer = s.post(&headers, &request).await;
    assert_eq!(answer.status, 200, "{}", answer.body);
    let result = &answer.body["result"];
    assert!(result["supportedVersions"].as_array().unwrap().contains(&json!("2026-07-28")));
    assert_eq!(result["capabilities"]["events"], json!({}));
    assert_eq!(result["capabilities"]["extensions"]["io.modelcontextprotocol/events"], json!({}));
}

#[tokio::test]
async fn event_definition_has_the_documented_shape() {
    let s = start().await;
    let (session, _) = s.connect(TOKEN).await;
    let answer = s.call(TOKEN, &session, "events/list", json!({})).await;
    let events = answer["result"]["events"].as_array().unwrap();
    assert_eq!(events.len(), 1);
    let event = &events[0];
    assert_eq!(event["name"], "mailmonitor.rule_matched");
    assert_eq!(event["delivery"], json!(["webhook"]));
    assert_eq!(event["inputSchema"]["required"], json!(["profile_id"]));
    assert_eq!(event["inputSchema"]["additionalProperties"], false);
    let fields: Vec<_> = event["payloadSchema"]["properties"].as_object().unwrap().keys().collect();
    assert_eq!(fields, ["case_id", "profile_id"]);
    let wrong = s.call(TOKEN, &session, "events/list", json!({ "cursor": "x" })).await;
    assert_eq!(wrong["error"]["code"], -32602);
}

#[tokio::test]
async fn tool_is_read_only_and_returns_the_code() {
    let s = start().await;
    let (session, _) = s.connect(TOKEN).await;
    let tools = s.call(TOKEN, &session, "tools/list", json!({})).await;
    let list = tools["result"]["tools"].as_array().unwrap();
    assert_eq!(list.len(), 1);
    assert_eq!(list[0]["name"], "get_case");
    assert_eq!(list[0]["annotations"]["readOnlyHint"], true);
    let result = s.get_case(TOKEN, &session, MANUAL_CASE).await;
    assert_eq!(result["isError"], false);
    let report: Value = serde_json::from_str(result["content"][0]["text"].as_str().unwrap()).unwrap();
    assert_eq!(report["control_code"], s.manual.code);
    assert_eq!(report["profile_id"], DEMO_PROFILE);
}

#[tokio::test]
async fn code_is_random_and_appears_only_in_the_report() {
    let s = start().await;
    let other = s.cases.create(DEMO_PROFILE, &Principal("owner".into())).unwrap();
    assert_ne!(other.code, s.manual.code);
    let (session, hello) = s.connect(TOKEN).await;
    let mut seen = hello.to_string();
    for method in ["tools/list", "events/list"] {
        seen += &s.call(TOKEN, &session, method, json!({})).await.to_string();
    }
    s.get_case(TOKEN, &session, MANUAL_CASE).await;
    seen += &s.log();
    assert!(!seen.contains(&s.manual.code) && !seen.contains(&other.code));
}

#[tokio::test]
async fn foreign_expired_and_unknown_cases_get_the_same_refusal() {
    let s = start().await;
    let (mine, _) = s.connect(TOKEN).await;
    let (foreign, _) = s.connect(OTHER).await;
    let unknown = s.get_case(TOKEN, &mine, "case-that-does-not-exist").await;
    let other_owner = s.get_case(OTHER, &foreign, MANUAL_CASE).await;
    *s.now.lock().unwrap() += Duration::from_secs(600);
    let expired = s.get_case(TOKEN, &mine, MANUAL_CASE).await;
    assert_eq!(unknown["isError"], true);
    assert_eq!(unknown, other_owner);
    assert_eq!(unknown, expired);
    for reason in ["Unknown", "OtherOwner", "Expired"] {
        assert!(s.log().contains(reason), "{}", s.log());
    }
}

#[tokio::test]
async fn invalid_arguments_and_tools_are_protocol_errors() {
    let s = start().await;
    let (session, _) = s.connect(TOKEN).await;
    for params in [
        json!({ "name": "get_case" }),
        json!({ "name": "get_case", "arguments": { "case_id": 5 } }),
        json!({ "name": "get_case", "arguments": { "case_id": MANUAL_CASE, "more": true } }),
        json!({ "name": "get_case", "arguments": { "case_id": "x".repeat(65) } }),
        json!({ "name": "send_mail", "arguments": {} }),
    ] {
        assert_eq!(s.call(TOKEN, &session, "tools/call", params).await["error"]["code"], -32602);
    }
}

fn subscription(url: &str) -> Value {
    json!({ "name": "mailmonitor.rule_matched", "arguments": { "profile_id": DEMO_PROFILE },
        "delivery": { "mode": "webhook", "url": url, "secret": SECRET }, "cursor": null })
}

#[tokio::test]
async fn subscribing_and_unsubscribing_over_the_wire() {
    let s = start().await;
    let (session, _) = s.connect(TOKEN).await;
    let params = subscription("https://callback.example/secret-path");
    let answer = s.call(TOKEN, &session, "events/subscribe", params.clone()).await;
    let result = &answer["result"];
    assert!(result["id"].as_str().unwrap().starts_with("sub_"), "{answer}");
    assert_eq!(result["refreshBefore"], "2027-01-16T08:00:00Z");
    assert_eq!((&result["cursor"], &result["truncated"]), (&Value::Null, &json!(false)));
    assert!(result.get("resultType").is_none());
    assert_eq!(s.receiver.taken().len(), 1, "the challenge");
    assert_eq!(s.call(TOKEN, &session, "events/unsubscribe", params).await["result"], json!({}));
    let log = s.log();
    assert!(log.contains("SUBSCRIBED") && log.contains("UNSUBSCRIBED"), "{log}");
    assert!(!log.contains("callback.example") && !log.contains("whsec_") && !log.contains(DEMO_PROFILE), "{log}");
}

/// ChatGPT reached the prototype with this version on 2026-12-30.
#[tokio::test]
async fn subscribing_works_in_the_new_version_without_a_session() {
    let s = start().await;
    let mut params = subscription("https://callback.example/a");
    params["_meta"] = json!({
        "io.modelcontextprotocol/protocolVersion": "2026-07-28",
        "io.modelcontextprotocol/clientInfo": { "name": "wire-test", "version": "1" },
        "io.modelcontextprotocol/clientCapabilities": {} });
    let bearer = format!("Bearer {TOKEN}");
    for name in [None, Some(("Mcp-Name", "mailmonitor.rule_matched"))] {
        let mut headers =
            vec![("Authorization", &*bearer), ("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "events/subscribe")];
        headers.extend(name);
        let request = json!({ "jsonrpc": "2.0", "id": 1, "method": "events/subscribe", "params": params });
        let answer = s.post(&headers, &request).await;
        assert_eq!((answer.status, &answer.body["result"]["resultType"]), (200, &json!("complete")), "{}", answer.body);
    }
}

#[tokio::test]
async fn refusals_name_a_reason_but_not_the_address() {
    let s = start().await;
    let (session, _) = s.connect(TOKEN).await;
    let answer = s.call(TOKEN, &session, "events/subscribe", subscription("http://callback.example/secret-path")).await;
    assert_eq!((&answer["error"]["code"], &answer["error"]["data"]["reason"]), (&json!(-32602), &json!("delivery.url")));
    s.receiver.answer_challenges(false);
    let answer = s.call(TOKEN, &session, "events/subscribe", subscription("https://callback.example/secret-path")).await;
    assert_eq!((&answer["error"]["code"], &answer["error"]["data"]["reason"]), (&json!(-32015), &json!("challenge_failed")));
    assert!(!answer.to_string().contains("callback.example") && !s.log().contains("callback.example"));
    assert_eq!(s.call(TOKEN, &session, "events/poll", json!({})).await["error"]["code"], -32601);
    // Without any parameters.
    let answer = s.call(TOKEN, &session, "events/subscribe", Value::Null).await;
    assert_eq!(answer["error"]["code"], -32602, "{answer}");
}

#[tokio::test]
async fn requests_without_a_valid_token_are_refused() {
    let s = start().await;
    let hello = json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": { "name": "x", "version": "1" } } });
    let good = format!("Bearer {TOKEN}");
    for headers in [
        vec![],
        vec![("Authorization", "Bearer wrong")],
        vec![("Authorization", TOKEN)],
        vec![("Authorization", &*good), ("Authorization", &*good)],
        vec![("X-Forwarded-User", "owner")],
    ] {
        assert_eq!(s.post(&headers, &hello).await.status, 401, "{headers:?}");
    }
    assert!(!s.log().contains(TOKEN));
}

#[tokio::test]
async fn browser_pages_and_foreign_host_names_are_refused() {
    let s = start().await;
    let good = format!("Bearer {TOKEN}");
    let hello = json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": { "name": "x", "version": "1" } } });
    for extra in [("Origin", "https://evil.example"), ("Host", "evil.example")] {
        assert_eq!(s.post(&[("Authorization", &good), extra], &hello).await.status, 403, "{extra:?}");
    }
}

#[tokio::test]
async fn console_lines_contain_no_control_characters() {
    let s = start().await;
    s.connect(TOKEN).await;
    let log = s.log();
    assert!(log.contains("initialize from wire[31m-test 1 (user agent: wire-test)"), "{log}");
    assert!(!log.contains('\u{1b}'));
}

#[test]
fn weak_tokens_are_refused() {
    let owner = Principal("owner".into());
    for token in ["", "short", "with spaces in it but more than thirty-two characters"] {
        assert!(Tokens::new(&[(token, owner.clone())]).is_err());
    }
}
