//! What an agent gets of a message (ADR 0023).
use mailmonitor_core::agents::*;
use mailmonitor_security::SafeMessageReader;

const PNG: &str = "iVBORw0KGgoAAAANSUhEUg==";

fn message(parts: &[&str]) -> Vec<u8> {
    let mut raw = "From: a@example.com\r\nSubject: Crash\r\nMIME-Version: 1.0\r\n\
                   Content-Type: multipart/mixed; boundary=b\r\n\r\n"
        .to_owned();
    for part in parts {
        raw.push_str(&format!("--b\r\n{part}\r\n"));
    }
    raw.push_str("--b--\r\n");
    raw.into_bytes()
}
fn attached(content_type: &str, name: &str, base64: &str) -> String {
    format!(
        "Content-Type: {content_type}\r\nContent-Disposition: attachment; filename=\"{name}\"\r\n\
         Content-Transfer-Encoding: base64\r\n\r\n{base64}"
    )
}
fn text(text: &str) -> AttachmentData {
    AttachmentData::Text { text: text.into(), truncated: false }
}

#[test]
fn text_and_attachments_are_read_only_as_far_as_the_rule_passes_them() {
    let raw =
        message(&["Content-Type: text/plain\r\n\r\nIt crashed.", &attached("text/plain", "crash.log", "TGluZSAxCkxpbmUgMg==")]);
    let reader = SafeMessageReader::new();
    let body = |text, attachments| reader.body(&raw, text, attachments).unwrap();
    assert_eq!((body(true, false).text.as_deref(), body(true, false).attachments), (Some("It crashed."), None));
    let only = body(false, true);
    let list = [HandoffAttachment {
        name: "crash.log".into(),
        content_type: "text/plain".into(),
        size: Some(15),
        access: AttachmentAccess::Available,
    }];
    assert_eq!(only.text, None);
    assert!(only.attachments.as_deref() == Some(&list[..]));
    assert!(!only.text_truncated && !only.attachments_truncated);
    let file = reader.attachment(&raw, 0).unwrap();
    assert_eq!((file.name.as_str(), file.content_type.as_str()), ("crash.log", "text/plain"));
    assert!(file.data == text("Line 1\nLine 2"));
    assert!(reader.attachment(&raw, 1).is_none());
    assert_eq!(format!("{file:?} {:?}", body(true, true)), "AttachmentFile([REDACTED]) HandoffBody([REDACTED])");
}

#[test]
fn an_html_message_becomes_text() {
    let raw = message(&["Content-Type: text/html\r\n\r\n<style>x</style><p>It <b>crashed</b>.</p><script>evil()</script>"]);
    let body = SafeMessageReader::new().body(&raw, true, true).unwrap();
    assert_eq!((body.text.as_deref(), body.attachments.map(|a| a.len())), (Some("It crashed."), Some(0)));
}

#[test]
fn the_kind_of_an_attachment_comes_from_its_content() {
    let raw = message(&[
        &attached("application/octet-stream", "app.log", "TGluZSAx"),
        &attached("text/plain", "photo.txt", PNG),
        &attached("image/png", "wrong.png", "AAECAwQF"),
        // "Hi" in UTF-16 with a mark, as Windows programs write it.
        &attached("application/octet-stream", "events.txt", "//5IAGkA"),
        &attached("application/zip", "dump.zip", "UEsDBAAAAAA="),
    ]);
    let reader = SafeMessageReader::new();
    let data = |index| reader.attachment(&raw, index).unwrap().data;
    assert!(data(0) == text("Line 1"));
    assert!(matches!(data(1), AttachmentData::Image { media_type: "image/png", data } if data.starts_with(b"\x89PNG")));
    assert!(data(2) == AttachmentData::Other(vec![0, 1, 2, 3, 4, 5]));
    assert!(data(3) == text("Hi"));
    assert!(matches!(data(4), AttachmentData::Other(data) if data.starts_with(b"PK")));
}

#[test]
fn dangerous_and_large_attachments_are_only_listed() {
    let large = "QUFB".repeat(MAX_ATTACHMENT_BYTES / 3 + 1);
    let raw = message(&[
        &attached("application/octet-stream", "setup.exe", "TVo="),
        &attached("text/plain", "invoice.pdf.js", "YWxlcnQoMSk="),
        &attached("text/plain", "large.log", &large),
        &attached("text/plain", "..\\..\\small.log", "T0s="),
    ]);
    let reader = SafeMessageReader::new();
    let list = reader.body(&raw, false, true).unwrap().attachments.unwrap();
    let access: Vec<_> = list.iter().map(|a| (a.name.as_str(), a.access)).collect();
    use AttachmentAccess::*;
    let expected =
        [("setup.exe", DangerousType), ("invoice.pdf.js", DangerousType), ("large.log", TooLarge), ("small.log", Available)];
    assert_eq!(access, expected);
    let given: Vec<_> = (0..4).map(|index| reader.attachment(&raw, index).is_some()).collect();
    assert_eq!(given, [false, false, false, true]);
}

#[test]
fn many_attachments_long_texts_and_broken_messages_are_limited() {
    let part = attached("text/plain", "a.log", "T0s=");
    let long = format!("Content-Type: text/plain\r\n\r\n{}", "word ".repeat(MAX_TEXT_CHARS / 4));
    let mut parts = vec![long.as_str()];
    parts.extend(std::iter::repeat_n(part.as_str(), MAX_ATTACHMENTS + 1));
    let raw = message(&parts);
    let reader = SafeMessageReader::new();
    let body = reader.body(&raw, true, true).unwrap();
    assert!(body.text_truncated && body.attachments_truncated);
    assert!(body.text.unwrap().encode_utf16().count() <= MAX_TEXT_CHARS);
    assert_eq!(body.attachments.unwrap().len(), MAX_ATTACHMENTS);
    assert!(reader.attachment(&raw, MAX_ATTACHMENTS - 1).is_some());
    assert!(reader.attachment(&raw, MAX_ATTACHMENTS).is_none());
    assert!(reader.body(b"", true, true).is_none());
    assert!(reader.attachment(b"", 0).is_none());
}

#[test]
fn text_of_the_message_is_never_an_attachment() {
    let reader = SafeMessageReader::new();
    let amp =
        message(&["Content-Type: multipart/alternative; boundary=c\r\n\r\n--c\r\nContent-Type: text/plain\r\n\r\nHello\r\n\
                         --c\r\nContent-Type: text/x-amp-html\r\n\r\n<p>Code 482913</p>\r\n--c\r\n\
                         Content-Type: text/html\r\n\r\n<p>Hello</p>\r\n--c--"]);
    // As Apple Mail writes a file in the middle of a message.
    let split = message(&[
        "Content-Type: text/html\r\n\r\n<p>First</p>",
        &attached("application/pdf", "a.pdf", "JVBERgA="),
        "Content-Type: text/html\r\n\r\n<p>Second 482913</p>",
        "Content-Type: text/csv\r\n\r\na;b",
    ]);
    let names = |raw: &[u8]| {
        let list = reader.body(raw, false, true).unwrap().attachments.unwrap();
        list.into_iter().map(|a| a.name).collect::<Vec<_>>()
    };
    let text = |raw: &[u8]| reader.body(raw, true, false).unwrap().text.unwrap();
    assert_eq!((names(&amp).len(), text(&amp)), (0, "Hello".to_owned()));
    assert!(reader.attachment(&amp, 0).is_none());
    assert_eq!((names(&split), text(&split)), (vec!["a.pdf".to_owned()], "First\n\nSecond 482913\n\na;b".to_owned()));
    assert!(reader.attachment(&split, 0).is_some() && reader.attachment(&split, 1).is_none());
}

#[test]
fn programs_are_recognized_under_another_name() {
    let raw = message(&[
        "Content-Type: message/rfc822\r\nContent-Disposition: attachment; filename=\"setup.exe\"\r\n\r\nSubject: x\r\n\r\nMZ",
        &attached("application/pdf", "report.pdf", "TVqQAAM="),
        &attached("text/plain", "sizes.txt", "TVogaXMgdGV4dA=="),
    ]);
    let reader = SafeMessageReader::new();
    let access: Vec<_> = reader.body(&raw, false, true).unwrap().attachments.unwrap().iter().map(|a| a.access).collect();
    use AttachmentAccess::*;
    assert_eq!(access, [DangerousType, DangerousType, Available]);
    assert!(reader.attachment(&raw, 0).is_none() && reader.attachment(&raw, 1).is_none());
}

#[test]
fn the_message_id_is_read_from_the_header() {
    let reader = SafeMessageReader::new();
    assert_eq!(reader.message_id(b"Subject: x\r\nMessage-ID:\r\n <a@b>\r\n\r\nMessage-ID: <c@d>").as_deref(), Some("<a@b>"));
    assert_eq!(reader.message_id(b"Subject: x\r\n\r\nMessage-ID: <c@d>"), None);
    assert_eq!(reader.message_id(b"Message-ID: =?utf-8?q?=3Cabc=40x=3E?=\r\n\r\nx").as_deref(), Some("<abc@x>"));
}

#[test]
fn nothing_of_a_message_disappears() {
    let reader = SafeMessageReader::new();
    let read = |raw: &[u8]| {
        let body = reader.body(raw, true, true).unwrap();
        (body.text.unwrap(), body.attachments.unwrap().into_iter().map(|a| a.name).collect::<Vec<_>>())
    };
    let html = |text: &str| format!("Content-Type: text/html\r\n\r\n<p>{text}</p>");
    let csv = "Content-Type: text/csv; name=\"data.csv\"\r\nContent-Disposition: inline; filename=\"data.csv\"\r\n\r\na;b";
    let apple = format!(
        "Content-Type: multipart/alternative; boundary=c\r\n\r\n--c\r\nContent-Type: text/plain\r\n\r\nPlain\r\n--c\r\n\
         Content-Type: multipart/mixed; boundary=d\r\n\r\n--d\r\n{}\r\n--d\r\n{csv}\r\n--d\r\n{}\r\n--d--\r\n--c--",
        html("H1"),
        html("H2")
    );
    assert_eq!(read(&message(&[&apple])), ("Plain".to_owned(), vec!["data.csv".to_owned()]));
    let invitation = "Content-Type: multipart/alternative; boundary=c\r\n\r\n--c\r\nContent-Type: text/plain\r\n\r\nCome\r\n\
                      --c\r\nContent-Type: text/calendar; method=REQUEST\r\n\r\nBEGIN:VCALENDAR\r\n--c--";
    assert_eq!(read(&message(&[invitation])), ("Come\n\nBEGIN:VCALENDAR".to_owned(), vec![]));
    let mixed = message(&["Content-Type: text/plain\r\n\r\nP", &html("H1"), &html("H2")]);
    assert_eq!(read(&mixed), ("P\n\nH1\n\nH2".to_owned(), vec![]));
    let empty = format!(
        "Content-Type: multipart/alternative; boundary=c\r\n\r\n--c\r\nContent-Type: text/plain\r\n\r\n \r\n--c\r\n{}\r\n--c--",
        html("Only here")
    );
    assert_eq!(read(&message(&[&empty])).0, "Only here");
}
