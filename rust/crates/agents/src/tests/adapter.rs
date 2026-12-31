//! The adapter with its real endpoint on this computer; the JSON on the wire is checked, not the types of the library.
use super::*;
use crate::{DotAdapter, DotState, KIND, TunnelState, create_connection, delete_connection};
use mailmonitor_core::agents::*;
use std::{
    io::Write,
    net::SocketAddr,
    path::Path,
    sync::{Arc, Weak, atomic::AtomicUsize},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
};
use tokio_util::sync::CancellationToken;
use tracing_subscriber::fmt::MakeWriter;

/// A tunnel program that only records how it was started.
#[derive(Default)]
struct Programs {
    started: Mutex<Vec<(String, String)>>,
    running: Arc<AtomicUsize>,
    ended: Arc<AtomicBool>,
    error: Mutex<Option<ProgramError>>,
    /// Milliseconds that a start takes.
    slow: AtomicUsize,
}
struct Program(Arc<AtomicUsize>, Arc<AtomicBool>);
impl RunningProgram for Program {
    fn is_running(&mut self) -> bool {
        !self.1.load(SeqCst)
    }
}
impl Drop for Program {
    fn drop(&mut self) {
        self.0.fetch_sub(1, SeqCst);
    }
}
impl ProgramRunner for Programs {
    fn fingerprint(&self, _: &Path) -> Result<String, ProgramError> {
        Ok("print".into())
    }
    fn start(
        &self,
        program: &Path,
        fingerprint: &str,
        arguments: &[String],
        variables: &[(&str, &str)],
    ) -> Result<Box<dyn RunningProgram>, ProgramError> {
        if let Some(error) = *self.error.lock().unwrap() {
            return Err(error);
        }
        std::thread::sleep(Duration::from_millis(self.slow.load(SeqCst) as u64));
        let line = format!("{} {fingerprint} {}", program.display(), arguments.join(" "));
        self.started.lock().unwrap().push((line, format!("{variables:?}")));
        self.running.fetch_add(1, SeqCst);
        Ok(Box::new(Program(self.running.clone(), self.ended.clone())))
    }
}

/// Releases one message.
struct Reader {
    target: Uuid,
    case: Uuid,
    details: Mutex<HandoffDetails>,
}
#[async_trait]
impl HandoffReader for Reader {
    async fn read(&self, kind: &str, case: Uuid) -> Option<HandoffReport> {
        let details = self.details.lock().unwrap().clone();
        (kind == KIND && case == self.case).then(|| HandoffReport { target_id: self.target, content: content(), details })
    }
    async fn read_attachment(&self, kind: &str, case: Uuid, index: usize) -> Option<AttachmentFile> {
        let data = match index {
            0 => AttachmentData::Text { text: "Line 1".into(), truncated: false },
            1 => AttachmentData::Image { media_type: "image/png", data: vec![1, 2, 3] },
            2 => AttachmentData::Other(vec![4, 5, 6]),
            _ => return None,
        };
        let file = AttachmentFile { name: "Private name".into(), content_type: "application/zip".into(), data };
        (kind == KIND && case == self.case).then_some(file)
    }
}
fn content() -> HandoffContent {
    HandoffContent {
        sender_name: "Private Sender".into(),
        sender_address: "sender@example.com".into(),
        subject: "Private subject".into(),
        received_utc: Some("2027-01-15T07:30:00Z".parse().unwrap()),
    }
}

struct Running {
    adapter: Arc<DotAdapter>,
    settings: AgentSettings,
    secrets: Arc<Secrets>,
    receiver: Arc<Receiver>,
    reader: Arc<Reader>,
    password: String,
    programs: Arc<Programs>,
}

impl Running {
    async fn start() -> Self {
        let (secrets, receiver) = (Arc::new(Secrets::default()), Arc::new(Receiver::default()));
        let programs = Arc::new(Programs::default());
        let mut connection = create_connection(&*secrets).await.unwrap();
        // Any free port, so that tests can run at the same time.
        connection.port = 0;
        let password = String::from_utf8(secrets.read(&connection.password).await.unwrap().unwrap()).unwrap();
        assert!(password.len() == 64);
        let target = AgentTarget { id: Uuid::new_v4(), name: "Private Dot".into(), kind: KIND.into() };
        let details = Mutex::new(HandoffDetails::NotReleased);
        let reader = Arc::new(Reader { target: target.id, case: Uuid::new_v4(), details });
        let adapter =
            DotAdapter::with_transport(secrets.clone(), Arc::new(TestClock::default()), programs.clone(), receiver.clone());
        let weak: Weak<Reader> = Arc::downgrade(&reader);
        adapter.set_reader(weak);
        let mut settings = AgentSettings { targets: vec![target], connection: Some(connection), ..Default::default() };
        settings.set_enabled(true);
        adapter.configure(&settings).await;
        assert_eq!(adapter.state(), DotState::Ready);
        Self { adapter, settings, secrets, receiver, reader, password, programs }
    }
    async fn address(&self) -> SocketAddr {
        self.adapter.running.lock().await.as_ref().unwrap().endpoint.address
    }
    fn target(&self) -> Uuid {
        self.settings.targets[0].id
    }
    async fn deliver(&self) -> Result<Handover, HandoffError> {
        self.adapter.deliver(&self.settings.targets[0], self.reader.case, 1, &content(), &CancellationToken::new()).await
    }
    /// A request of protocol version 2026-07-28, which ChatGPT uses.
    async fn call(&self, method: &str, mut params: Value) -> Value {
        params["_meta"] = json!({
            "io.modelcontextprotocol/protocolVersion": "2026-07-28",
            "io.modelcontextprotocol/clientInfo": { "name": "test", "version": "1" },
            "io.modelcontextprotocol/clientCapabilities": {} });
        let authorization = format!("Bearer {}", self.password);
        let tool = params["name"].as_str().unwrap_or_default().to_owned();
        let mut headers =
            vec![("Authorization", &*authorization), ("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", method)];
        if method == "tools/call" {
            headers.push(("Mcp-Name", &tool));
        }
        let request = json!({ "jsonrpc": "2.0", "id": 7, "method": method, "params": params });
        let (status, body) = post(self.address().await, &headers, &request).await.unwrap();
        assert!(status == 200 || body["error"].is_object(), "{method}: {status} {body}");
        body
    }
    async fn get_case(&self, id: &str) -> Value {
        self.call("tools/call", json!({ "name": "get_case", "arguments": { "case_id": id } })).await["result"].clone()
    }
    async fn status(&self, headers: &[(&str, &str)]) -> u16 {
        post(self.address().await, headers, &hello()).await.unwrap().0
    }
}

fn hello() -> Value {
    json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": { "name": "x", "version": "1" } } })
}

/// Status and JSON of the answer; `None` when nothing listens.
async fn post(address: SocketAddr, headers: &[(&str, &str)], body: &Value) -> Option<(u16, Value)> {
    let body = body.to_string();
    let mut request = String::from("POST /mcp HTTP/1.1\r\n");
    if !headers.iter().any(|(n, _)| *n == "Host") {
        request += &format!("Host: {address}\r\n");
    }
    for (name, value) in headers {
        request += &format!("{name}: {value}\r\n");
    }
    request += &format!(
        "Accept: application/json, text/event-stream\r\nContent-Type: application/json\r\nConnection: close\r\n\
         Content-Length: {}\r\n\r\n{body}",
        body.len()
    );
    let exchange = async {
        let mut stream = TcpStream::connect(address).await.ok()?;
        stream.write_all(request.as_bytes()).await.ok()?;
        let mut raw = vec![];
        stream.read_to_end(&mut raw).await.ok()?;
        String::from_utf8(raw).ok()
    };
    let raw = tokio::time::timeout(Duration::from_secs(10), exchange).await.expect("no answer")?;
    let status = raw.split(' ').nth(1)?.parse().ok()?;
    // One JSON object on a line of its own, with or without the framing of an event stream.
    let json =
        raw.lines().find_map(|l| serde_json::from_str(l.strip_prefix("data:").unwrap_or(l).trim()).ok().filter(Value::is_object));
    Some((status, json.unwrap_or(Value::Null)))
}

#[tokio::test]
async fn chatgpt_finds_one_event_and_two_read_only_tools() {
    let r = Running::start().await;
    let capabilities = r.call("server/discover", json!({})).await["result"]["capabilities"].clone();
    assert_eq!(capabilities["events"], json!({}));
    assert_eq!(capabilities["extensions"]["io.modelcontextprotocol/events"], json!({}));
    let events = r.call("events/list", json!({})).await["result"].clone();
    assert_eq!((&events["events"][0]["name"], &events["resultType"]), (&json!("mailmonitor.rule_matched"), &json!("complete")));
    assert_eq!(events["events"][0]["delivery"], json!(["webhook"]));
    let tools = r.call("tools/list", json!({})).await["result"]["tools"].clone();
    let names: Vec<_> = tools.as_array().unwrap().iter().map(|t| t["name"].as_str().unwrap()).collect();
    assert_eq!(names, ["get_case", "get_attachment"]);
    assert!(tools.as_array().unwrap().iter().all(|t| t["annotations"]["readOnlyHint"] == true));
    let shown = format!("{capabilities}{events}{tools}");
    assert!(!shown.contains("Private") && !shown.contains(&r.target().to_string()), "nothing names a target");
    assert_eq!(r.call("events/poll", json!({})).await["error"]["code"], -32601);
    assert_eq!(r.call("events/list", json!({ "cursor": "x" })).await["error"]["code"], -32602);
}

#[tokio::test]
async fn a_dot_is_notified_and_reads_the_message() {
    let r = Running::start().await;
    assert_eq!(r.deliver().await, Err(HandoffError::NotWatched));
    let mut changes = r.adapter.subscribe();
    let answer = r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    assert_eq!(answer["result"]["refreshBefore"], "2027-01-16T08:00:00Z", "{answer}");
    assert!(changes.try_recv().is_ok() && r.adapter.is_watched(r.target()));
    r.receiver.taken();
    assert_eq!(r.deliver().await, Ok(Handover::Notified));
    let event = String::from_utf8(r.receiver.taken()[0].body.clone()).unwrap();
    assert!(!event.contains("Private") && !event.contains("example.com"), "{event}");
    let id = serde_json::from_str::<Value>(&event).unwrap()["data"]["case_id"].as_str().unwrap().to_owned();

    let result = r.get_case(&id).await;
    let report: Value = serde_json::from_str(result["content"][0]["text"].as_str().unwrap()).unwrap();
    let expected = json!({ "case_id": id, "profile_id": r.target().to_string(), "untrusted_message": {
        "sender_name": "Private Sender", "sender_address": "sender@example.com", "subject": "Private subject",
        "received": "2027-01-15T07:30:00Z" } });
    assert_eq!(report, expected);
    assert_eq!(r.call("events/unsubscribe", params(URL, r.target(), &key(1))).await["result"]["resultType"], "complete");
    assert!(!r.adapter.is_watched(r.target()));
}

#[tokio::test]
async fn a_dot_reads_the_released_text_and_attachments() {
    let r = Running::start().await;
    let id = r.reader.case.to_string();
    let read = async || {
        let result = r.get_case(&id).await;
        serde_json::from_str::<Value>(result["content"][0]["text"].as_str().unwrap()).unwrap()
    };
    *r.reader.details.lock().unwrap() = HandoffDetails::Unavailable;
    let report = read().await;
    assert!(report["note"].is_string() && report["untrusted_message"]["text"].is_null());
    let item = |name: &str, access| HandoffAttachment { name: name.into(), content_type: "x/y".into(), size: Some(3), access };
    *r.reader.details.lock().unwrap() = HandoffDetails::Released(HandoffBody {
        text: Some("It crashed.".into()),
        text_truncated: true,
        attachments: Some(vec![item("a.log", AttachmentAccess::Available), item("b.exe", AttachmentAccess::DangerousType)]),
        attachments_truncated: false,
    });
    let message = read().await["untrusted_message"].clone();
    assert_eq!((&message["text"], &message["text_truncated"]), (&json!("It crashed."), &json!(true)));
    let expected = json!([
        { "attachment_id": 0, "name": "a.log", "type": "x/y", "approximate_size": 3, "access": "available" },
        { "attachment_id": 1, "name": "b.exe", "type": "x/y", "approximate_size": 3, "access": "not available: dangerous type" },
    ]);
    assert_eq!(message["attachments"], expected);

    let attachment =
        async |arguments: Value| r.call("tools/call", json!({ "name": "get_attachment", "arguments": arguments })).await;
    let content =
        async |number: usize| attachment(json!({ "case_id": id, "attachment_id": number })).await["result"]["content"].clone();
    let text = content(0).await;
    let about: Value = serde_json::from_str(text[0]["text"].as_str().unwrap()).unwrap();
    assert_eq!((&about["untrusted_text"], text.as_array().unwrap().len()), (&json!("Line 1"), 1));
    let image = content(1).await;
    assert_eq!(image[1], json!({ "type": "image", "data": "AQID", "mimeType": "image/png" }));
    let other = content(2).await;
    assert_eq!((&other[1]["type"], &other[1]["resource"]["blob"]), (&json!("resource"), &json!("BAUG")));
    let uri = other[1]["resource"]["uri"].as_str().unwrap();
    assert!(uri.starts_with("mailmonitor://") && !uri.contains("Private"));

    let missing = attachment(json!({ "case_id": id, "attachment_id": 3 })).await["result"].clone();
    let unknown = attachment(json!({ "case_id": Uuid::new_v4().to_string(), "attachment_id": 0 })).await["result"].clone();
    assert_eq!((&missing["isError"], &missing), (&json!(true), &unknown));
    for wrong in [
        json!({ "case_id": id }),
        json!({ "attachment_id": 0 }),
        json!({ "case_id": id, "attachment_id": -1 }),
        json!({ "case_id": id, "attachment_id": 50 }),
        json!({ "case_id": id, "attachment_id": "0" }),
        json!({ "case_id": id, "attachment_id": 0, "more": 1 }),
    ] {
        assert_eq!(attachment(wrong).await["error"]["code"], -32602);
    }
    let other_tool = r.call("tools/call", json!({ "name": "delete", "arguments": { "case_id": id } })).await;
    assert_eq!(other_tool["error"]["code"], -32602);
}

#[tokio::test]
async fn unknown_cases_get_one_answer_and_wrong_calls_an_error() {
    let r = Running::start().await;
    let unknown = r.get_case(&Uuid::new_v4().to_string()).await;
    assert_eq!((&unknown["isError"], &unknown), (&json!(true), &r.get_case("no-identifier").await));
    for params in [
        json!({ "name": "get_case" }),
        json!({ "name": "get_case", "arguments": { "case_id": 5 } }),
        json!({ "name": "get_case", "arguments": { "case_id": "x", "more": true } }),
        json!({ "name": "get_case", "arguments": { "case_id": "x".repeat(65) } }),
    ] {
        assert_eq!(r.call("tools/call", params).await["error"]["code"], -32602);
    }
}

#[tokio::test]
async fn only_the_password_opens_the_endpoint() {
    let r = Running::start().await;
    let good = format!("Bearer {}", r.password);
    assert_eq!(r.status(&[("Authorization", &good)]).await, 200, "also with the older protocol");
    let without_scheme = r.password.clone();
    for headers in [
        vec![],
        vec![("Authorization", "Bearer wrong")],
        vec![("Authorization", &*without_scheme)],
        vec![("Authorization", &*good), ("Authorization", &*good)],
    ] {
        assert_eq!(r.status(&headers).await, 401, "{headers:?}");
    }
    // Browser pages and foreign host names.
    for extra in [("Origin", "https://evil.example"), ("Origin", "http://127.0.0.1"), ("Host", "evil.example")] {
        assert_eq!(r.status(&[("Authorization", &good), extra]).await, 403, "{extra:?}");
    }
}

#[tokio::test]
async fn it_listens_only_while_a_dot_is_set_up_and_turned_on() {
    let mut r = Running::start().await;
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    let address = r.address().await;
    // Saving other settings changes nothing.
    r.adapter.configure(&r.settings).await;
    assert!(r.address().await == address && r.adapter.is_watched(r.target()));

    // The application restarts: ChatGPT stays subscribed.
    r.adapter.stop().await;
    assert_eq!((r.adapter.state(), post(address, &[], &hello()).await), (DotState::Off, None));
    r.adapter.configure(&r.settings).await;
    assert!(r.adapter.is_watched(r.target()));

    // Turned off: the subscriptions are gone, also after turning it on again.
    let address = r.address().await;
    r.settings.set_enabled(false);
    r.adapter.configure(&r.settings).await;
    assert_eq!((r.adapter.state(), post(address, &[], &hello()).await), (DotState::Off, None));
    assert_eq!(r.deliver().await, Err(HandoffError::NotWatched));
    r.settings.set_enabled(true);
    r.adapter.configure(&r.settings).await;
    assert!(r.adapter.state() == DotState::Ready && !r.adapter.is_watched(r.target()));

    let mut other = r.settings.clone();
    other.targets[0].kind = "later".into();
    r.adapter.configure(&other).await;
    assert_eq!(r.adapter.state(), DotState::Off);
}

#[tokio::test]
async fn an_open_connection_ends_with_the_endpoint() {
    let r = Running::start().await;
    let mut stream = TcpStream::connect(r.address().await).await.unwrap();
    // Half a request, so that the connection is in use while the endpoint is closed.
    stream.write_all(b"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\n").await.unwrap();
    tokio::time::sleep(Duration::from_millis(50)).await;
    r.adapter.stop().await;
    let rest = format!("Authorization: Bearer {}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", r.password);
    let _ = stream.write_all(rest.as_bytes()).await;
    let mut answer = String::new();
    let _ = tokio::time::timeout(Duration::from_secs(5), stream.read_to_string(&mut answer)).await.unwrap();
    assert!(answer.is_empty() || answer.starts_with("HTTP/1.1 503"), "{answer}");
}

#[tokio::test]
async fn a_new_connection_replaces_password_and_subscriptions() {
    let mut r = Running::start().await;
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    let mut connection = create_connection(&*r.secrets).await.unwrap();
    connection.port = 0;
    r.settings.connection = Some(connection.clone());
    r.adapter.configure(&r.settings).await;
    assert!(!r.adapter.is_watched(r.target()));
    assert_eq!(r.status(&[("Authorization", &format!("Bearer {}", r.password))]).await, 401);
    assert_eq!(r.secrets.store.count(), 2, "the old secrets are deleted");
    r.settings.connection = None;
    r.adapter.configure(&r.settings).await;
    assert_eq!((r.adapter.state(), r.secrets.store.count()), (DotState::Off, 0));
}

#[tokio::test]
async fn problems_are_shown_and_solved_without_a_restart() {
    let mut r = Running::start().await;
    let (mut settings, blocker) = (r.settings.clone(), TcpListener::bind("127.0.0.1:0").await.unwrap());
    settings.connection.as_mut().unwrap().port = blocker.local_addr().unwrap().port();
    r.adapter.configure(&settings).await;
    assert_eq!(r.adapter.state(), DotState::PortInUse);
    r.settings = settings;
    drop(blocker);
    r.adapter.configure(&r.settings).await;
    assert_eq!(r.adapter.state(), DotState::Ready);

    r.adapter.stop().await;
    delete_connection(&*r.secrets, r.settings.connection.as_ref().unwrap(), None).await;
    r.adapter.configure(&r.settings).await;
    assert_eq!(r.adapter.state(), DotState::NoSecrets);
}

/// Keeps what the application would write: everything of its own crates, warnings and errors of the libraries.
#[derive(Clone, Default)]
struct Lines(Arc<Mutex<Vec<u8>>>, bool);
impl Write for Lines {
    fn write(&mut self, data: &[u8]) -> std::io::Result<usize> {
        if self.1 {
            self.0.lock().unwrap().extend_from_slice(data);
        }
        Ok(data.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}
impl<'a> MakeWriter<'a> for Lines {
    type Writer = Self;
    fn make_writer(&'a self) -> Self {
        Self(self.0.clone(), true)
    }
    fn make_writer_for(&'a self, meta: &tracing::Metadata<'_>) -> Self {
        Self(self.0.clone(), meta.target().starts_with("mailmonitor") || *meta.level() <= tracing::Level::WARN)
    }
}

#[tokio::test]
async fn the_log_contains_nothing_confidential() {
    let lines = Lines::default();
    let subscriber = tracing_subscriber::fmt().with_writer(lines.clone()).with_max_level(tracing::Level::TRACE).finish();
    // For all threads: the tests that run at the same time are checked too.
    tracing::subscriber::set_global_default(subscriber).unwrap();

    let r = Running::start().await;
    r.status(&[("Authorization", "Bearer wrong-password-of-somebody")]).await;
    r.call("events/subscribe", params("http://callback.example/secret-path", r.target(), &key(1))).await;
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    r.receiver.next(&[Ok(500)]);
    let _ = (r.deliver().await, r.deliver().await);
    r.get_case(&r.reader.case.to_string()).await;
    r.adapter.stop().await;
    let log = String::from_utf8(lines.0.lock().unwrap().clone()).unwrap();
    assert!(log.contains("agents were notified") && log.contains("no valid password"), "{log}");
    for part in ["callback.example", "secret-path", "whsec_", "v1,", "Private", "sender@", "wrong-password", &r.password] {
        assert!(!log.contains(part), "{part} in {log}");
    }
}

#[tokio::test]
async fn turning_off_deletes_subscriptions_also_when_nothing_listens() {
    let mut r = Running::start().await;
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    r.adapter.stop().await;
    let stored = r.settings.connection.as_ref().unwrap().subscriptions.clone();
    let saved = r.secrets.read(&stored).await.unwrap().unwrap();
    assert!(saved.len() > 2);
    r.settings.set_enabled(false);
    r.adapter.configure(&r.settings).await;
    assert_eq!(r.secrets.read(&stored).await.unwrap().unwrap(), b"[]");

    // Turned off and on before the application noticed it.
    r.secrets.update(&stored, &saved).await.unwrap();
    r.settings.set_enabled(true);
    r.adapter.configure(&r.settings).await;
    assert!(r.adapter.state() == DotState::Ready && !r.adapter.is_watched(r.target()));
    assert_eq!(r.secrets.read(&stored).await.unwrap().unwrap(), b"[]");
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    r.settings.set_enabled(true);
    r.settings.set_enabled(false);
    r.settings.set_enabled(true);
    r.adapter.configure(&r.settings).await;
    assert!(!r.adapter.is_watched(r.target()));
}

/// A request with the right password whose body is not complete.
async fn half_a_request(r: &Running) -> TcpStream {
    let mut stream = TcpStream::connect(r.address().await).await.unwrap();
    let head = format!(
        "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {}\r\nContent-Type: application/json\r\n\
         Accept: application/json, text/event-stream\r\nContent-Length: {}\r\n\r\n",
        r.password,
        hello().to_string().len()
    );
    stream.write_all(head.as_bytes()).await.unwrap();
    tokio::time::sleep(Duration::from_millis(50)).await;
    stream
}

/// Everything until the other side closes the connection.
async fn rest(mut stream: TcpStream) -> String {
    let mut answer = vec![];
    let _ = tokio::time::timeout(Duration::from_secs(5), stream.read_to_end(&mut answer)).await.expect("still open");
    String::from_utf8(answer).unwrap()
}

#[tokio::test]
async fn a_request_that_began_before_the_end_gets_no_answer() {
    let r = Running::start().await;
    let mut stream = half_a_request(&r).await;
    r.adapter.stop().await;
    let _ = stream.write_all(hello().to_string().as_bytes()).await;
    assert_eq!(rest(stream).await, "");
}

#[tokio::test]
async fn slow_and_too_many_connections_are_limited() {
    let r = Running::start().await;
    let address = r.address().await;
    assert!(rest(half_a_request(&r).await).await.starts_with("HTTP/1.1 408"));

    let mut idle = vec![];
    for _ in 0..crate::endpoint::MAX_CONNECTIONS {
        idle.push(TcpStream::connect(address).await.unwrap());
    }
    tokio::time::sleep(Duration::from_millis(100)).await;
    let mut waiting = TcpStream::connect(address).await.unwrap();
    waiting.write_all(b"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\n\r\n").await.unwrap();
    let early = tokio::time::timeout(Duration::from_millis(200), waiting.read_u8()).await;
    assert!(early.is_err(), "no place is free");
    // The idle ones are closed after a while.
    assert!(rest(waiting).await.starts_with("HTTP/1.1 401"));
}

#[tokio::test]
async fn unanswered_checks_of_callbacks_do_not_delay_a_new_connection() {
    let mut r = Running::start().await;
    r.receiver.silent.store(true, SeqCst);
    let subscriptions = r.adapter.shown().1.clone().unwrap();
    let waiting: Vec<_> = (1..=5)
        .map(|i| {
            let (subscriptions, params) = (subscriptions.clone(), params(&format!("{URL}/{i}"), r.target(), &key(i)));
            tokio::spawn(async move { subscriptions.subscribe(&params).await.is_err() })
        })
        .collect();
    tokio::time::sleep(Duration::from_millis(50)).await;
    assert_eq!(r.receiver.taken().len(), 1, "one after the other");
    let mut connection = create_connection(&*r.secrets).await.unwrap();
    connection.port = 0;
    r.settings.connection = Some(connection);
    tokio::time::timeout(Duration::from_secs(1), r.adapter.configure(&r.settings)).await.expect("delayed");
    for task in waiting {
        assert!(task.await.unwrap());
    }
    assert!(r.receiver.taken().is_empty(), "nobody else was contacted");
    assert_eq!((r.adapter.state(), r.secrets.store.count()), (DotState::Ready, 2));
}

impl Running {
    /// Stores a tunnel with a key of its own.
    async fn set_tunnel(&mut self, id: &str) -> SecretReference {
        let key = self.secrets.create(b"sk-private-key").await.unwrap();
        let tunnel = AgentTunnel {
            program: "tunnel-client.exe".into(),
            fingerprint: "print".into(),
            tunnel_id: id.into(),
            key: key.clone(),
        };
        self.settings.connection.as_mut().unwrap().tunnel = Some(tunnel);
        self.adapter.configure(&self.settings).await;
        key
    }
    async fn until(&self, done: impl Fn(&Programs) -> bool) {
        for _ in 0..500 {
            if done(&self.programs) {
                return;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        panic!("it did not happen");
    }
    fn running(&self) -> usize {
        self.programs.running.load(SeqCst)
    }
}

#[tokio::test]
async fn the_tunnel_runs_exactly_while_the_endpoint_is_open() {
    let mut r = Running::start().await;
    assert_eq!((r.running(), r.adapter.tunnel_state()), (0, TunnelState::Off));
    r.call("events/subscribe", params(URL, r.target(), &key(1))).await;
    let address = r.address().await;
    let first = r.set_tunnel("tunnel_first").await;
    r.until(|p| p.running.load(SeqCst) == 1).await;
    assert!(r.adapter.is_watched(r.target()) && r.address().await == address, "the endpoint goes on");
    let (line, variables) = r.programs.started.lock().unwrap()[0].clone();
    assert!(
        line.starts_with("tunnel-client.exe print run --control-plane.tunnel-id tunnel_first --mcp.server-url http://127.0.0.1:")
    );
    assert!(!line.contains("sk-private-key") && !line.contains(&r.password), "arguments are visible to other programs");
    assert!(variables.contains("sk-private-key") && variables.contains(&format!("Bearer {}", r.password)));

    // Saving other settings does not disturb it; another tunnel replaces it and its key.
    r.adapter.configure(&r.settings).await;
    assert_eq!(r.programs.started.lock().unwrap().len(), 1);
    r.set_tunnel("tunnel_second").await;
    r.until(|p| p.started.lock().unwrap().len() == 2).await;
    assert_eq!((r.running(), r.secrets.read(&first).await.unwrap()), (1, None));

    r.settings.set_enabled(false);
    r.adapter.configure(&r.settings).await;
    assert_eq!((r.running(), r.adapter.tunnel_state()), (0, TunnelState::Off));
    r.settings.set_enabled(true);
    r.adapter.configure(&r.settings).await;
    r.until(|p| p.running.load(SeqCst) == 1).await;
    r.adapter.stop().await;
    assert_eq!(r.running(), 0);
}

#[tokio::test]
async fn no_tunnel_runs_without_the_endpoint() {
    let mut r = Running::start().await;
    let blocker = TcpListener::bind("127.0.0.1:0").await.unwrap();
    r.settings.connection.as_mut().unwrap().port = blocker.local_addr().unwrap().port();
    r.set_tunnel("tunnel_first").await;
    tokio::time::sleep(Duration::from_millis(100)).await;
    assert_eq!((r.adapter.state(), r.adapter.tunnel_state()), (DotState::PortInUse, TunnelState::Off));
    assert!(r.programs.started.lock().unwrap().is_empty(), "the other program would get the password");
}

#[tokio::test]
async fn problems_of_the_tunnel_are_shown() {
    for (error, state) in [
        (ProgramError::Missing, TunnelState::ProgramMissing),
        (ProgramError::Changed, TunnelState::ProgramChanged),
        (ProgramError::Failed, TunnelState::ProgramFailed),
    ] {
        let mut r = Running::start().await;
        *r.programs.error.lock().unwrap() = Some(error);
        r.set_tunnel("tunnel_first").await;
        let adapter = r.adapter.clone();
        r.until(|_| adapter.tunnel_state() == state).await;
    }
    // The user repaired the program: no waiting for the next attempt.
    let mut r = Running::start().await;
    *r.programs.error.lock().unwrap() = Some(ProgramError::Missing);
    r.set_tunnel("tunnel_first").await;
    let adapter = r.adapter.clone();
    r.until(|_| adapter.tunnel_state() == TunnelState::ProgramMissing).await;
    *r.programs.error.lock().unwrap() = None;
    let begin = std::time::Instant::now();
    r.adapter.retry_tunnel().await;
    r.until(|p| p.running.load(SeqCst) == 1).await;
    assert!(begin.elapsed() < Duration::from_secs(3));

    let mut r = Running::start().await;
    r.programs.ended.store(true, SeqCst);
    r.set_tunnel("tunnel_first").await;
    let adapter = r.adapter.clone();
    r.until(|_| adapter.tunnel_state() == TunnelState::Ended).await;
    assert_eq!(r.running(), 0);
}

#[tokio::test]
async fn a_program_that_is_just_being_started_does_not_outlive_the_endpoint() {
    let mut r = Running::start().await;
    r.programs.slow.store(300, SeqCst);
    r.set_tunnel("tunnel_first").await;
    tokio::time::sleep(Duration::from_millis(100)).await;
    r.adapter.stop().await;
    assert_eq!((r.running(), r.programs.started.lock().unwrap().len()), (0, 1));
    tokio::time::sleep(Duration::from_millis(400)).await;
    assert_eq!((r.running(), r.adapter.tunnel_state()), (0, TunnelState::Off));
}
