use chrono::{TimeZone, Utc};
use mailmonitor_core::{CancellationToken, rules::MessageBodyTextExtractor};
use mailmonitor_security::{
    BodySource, LinkOrigin, LinkRisk, LinkVerdict, MessageReadError, MessageWarning, SafeMessageReader, SafeMessageView,
    SafeReadOptions,
};
use std::{
    pin::Pin,
    task::{Context, Poll},
    time::Duration,
};
use tokio::io::{AsyncRead, ReadBuf};

const HEADERS: &str = "From: Alice Example <alice@example.com>
To: Bob <bob@example.org>, carol@example.net
Cc: dave@example.com
Subject: Hello
Date: Tue, 08 Dec 2026 10:15:00 +0100
MIME-Version: 1.0
";

fn read_raw(raw: &[u8], options: &SafeReadOptions) -> SafeMessageView {
    SafeMessageReader::new().read(raw, options, &CancellationToken::new()).unwrap()
}

fn read_with(mime: &str, options: &SafeReadOptions) -> SafeMessageView {
    read_raw(mime.replace('\n', "\r\n").as_bytes(), options)
}

fn read(mime: &str) -> SafeMessageView {
    read_with(mime, &SafeReadOptions::default())
}

/// The usual headers, a content type and the body.
fn message(content_type: &str, body: &str) -> String {
    format!("{HEADERS}Content-Type: {content_type}\n\n{body}")
}

#[test]
fn plain_text_is_preferred() {
    let view = read(&message(
        "multipart/alternative; boundary=\"b1\"",
        "
--b1
Content-Type: text/plain; charset=utf-8

Plain body text.
--b1
Content-Type: text/html; charset=utf-8

<html><body><p>HTML body text</p></body></html>
--b1--",
    ));
    assert_eq!(view.body_source, BodySource::PlainTextPart);
    assert!(view.plain_text.contains("Plain body text."));
    assert!(!view.plain_text.contains("HTML body text"));
    assert_eq!(view.from, "Alice Example <alice@example.com>");
    assert_eq!(view.to, "Bob <bob@example.org>, carol@example.net");
    assert_eq!(view.cc, "dave@example.com");
    assert_eq!(view.subject, "Hello");
    assert_eq!(view.date_utc, Some(Utc.with_ymd_and_hms(2026, 12, 8, 9, 15, 0).unwrap()));
    assert!(!view.truncated);
    assert_eq!(view.warnings, []);
}

#[test]
fn runs_of_empty_lines_are_shown_as_one() {
    for (kind, body) in [
        ("text/plain", "\n\n \u{A0}\n\u{200C} \u{34F}\n\nPayment\n\n\n\t\n\nOrder 1\n  Item\n\n\n"),
        (
            "text/html",
            "<table><tr><td>&nbsp;</td></tr><tr><td><br><br><br>&zwnj;&nbsp;</td></tr></table><p>Payment</p><br><br><br><br><p>Order 1<br>  Item</p><br><br>",
        ),
    ] {
        let view = read(&format!("Subject: x\nMIME-Version: 1.0\nContent-Type: {kind}; charset=utf-8\n\n{body}"));
        let lines: Vec<_> = view.plain_text.trim_end().lines().map(str::trim).collect();
        assert_eq!(lines.join("|"), "Payment||Order 1|Item", "{kind}");
    }
}

#[test]
fn html_is_converted_without_scripts_and_styles() {
    let view = read(&message(
        "text/html; charset=utf-8",
        "<html><head><style>body { color: red; } .secret-style {}</style>
<script>alert('stolen-cookie');</script></head>
<body><p>Visible paragraph</p><script type=\"text/javascript\">document.write('evil-script')</script>
<a href=\"https://example.com/offer\">Offer</a></body></html>",
    ));
    assert_eq!(view.body_source, BodySource::ConvertedFromHtml);
    assert!(view.plain_text.contains("Visible paragraph"));
    for hidden in ["stolen-cookie", "evil-script", "secret-style", "<p>"] {
        assert!(!view.plain_text.contains(hidden), "{hidden}");
    }
    assert_eq!(view.links.len(), 1);
    let link = &view.links[0];
    assert_eq!(link.href, "https://example.com/offer");
    assert_eq!(link.display_text, "Offer");
    assert_eq!(link.origin, LinkOrigin::HtmlAnchor);
    assert_eq!(link.inspection.verdict, LinkVerdict::Allowed);
}

#[test]
fn remote_resources_are_counted() {
    let view = read(&message(
        "text/html",
        r#"<html><head>
<link rel="stylesheet" href="https://tracker.invalid/s.css">
<style>@import url("https://tracker.invalid/i.css"); @import 'https://tracker.invalid/j.css'; div { background: url(https://tracker.invalid/bg.png) }</style>
</head><body background="https://tracker.invalid/body.png">
<img src="https://tracker.invalid/pixel.gif" width="1" height="1">
<img src="cid:inline-logo@local">
<img src="data:image/png;base64,iVBORw0KGgo=">
<img srcset="https://tracker.invalid/a.png 1x, https://tracker.invalid/b.png 2x">
<div style="background-image:url('http://tracker.invalid/div.png')">x</div>
<iframe src="https://tracker.invalid/frame"></iframe>
<object data="https://tracker.invalid/obj"></object>
<embed src="https://tracker.invalid/embed">
</body></html>"#,
    ));
    // link, @import url(), @import '...', css url(), body background, img, srcset, inline style, iframe, object, embed.
    assert_eq!(view.blocked_remote_resources, 11);
    assert_eq!(view.links, []);
}

#[test]
fn addresses_in_plain_text_are_links() {
    let view = read(&format!(
        "{HEADERS}\nSee https://example.com/page. Also (www.example.org/info) and javascript:alert(1)\nand a homograph https://xn--pypal-4ve.com/login, thanks."
    ));
    let find = |href: &str| view.links.iter().find(|link| link.href == href).unwrap_or_else(|| panic!("{href}"));
    assert_eq!(find("https://example.com/page").origin, LinkOrigin::PlainText);
    assert_eq!(find("https://example.com/page").inspection.verdict, LinkVerdict::Allowed);
    find("http://www.example.org/info");
    assert!(find("https://xn--pypal-4ve.com/login").inspection.has_risk(LinkRisk::PUNYCODE_HOST));
    assert!(!view.links.iter().any(|link| link.href.to_lowercase().starts_with("javascript")));
}

#[test]
fn hostile_anchors_are_inspected() {
    let view = read(&message(
        "text/html",
        "<a href=\"javascript:alert(1)\">Click</a>\n<a href=\"https://evil.example.net/login\">https://www.paypal.com/login</a>",
    ));
    let anchors: Vec<_> = view.links.iter().filter(|link| link.origin == LinkOrigin::HtmlAnchor).collect();
    assert_eq!(anchors.len(), 2);
    assert_eq!(anchors[0].inspection.verdict, LinkVerdict::Block);
    assert!(anchors[1].inspection.has_risk(LinkRisk::DISPLAY_TEXT_MISMATCH));
    assert_eq!(anchors[1].href, "https://evil.example.net/login");
    // The visible text is also a link of its own in the converted text.
    assert!(view.links.iter().any(|l| l.origin == LinkOrigin::PlainText && l.href == "https://www.paypal.com/login"));
}

/// `depth` multiparts around "Deep text".
fn nested(depth: usize) -> String {
    let mut mime = message("multipart/mixed; boundary=\"b0\"", "\n");
    for i in 0..depth {
        mime += &format!("--b{i}\nContent-Type: multipart/mixed; boundary=\"b{}\"\n\n", i + 1);
    }
    mime += &format!("--b{depth}\nContent-Type: text/plain\n\nDeep text\n--b{depth}--\n");
    for i in (0..depth).rev() {
        mime += &format!("--b{i}--\n");
    }
    mime
}

#[test]
fn deeper_parts_than_allowed_are_not_opened() {
    let view = read_with(&nested(12), &SafeReadOptions { max_mime_depth: 4, ..Default::default() });
    assert_eq!(view.warnings, [MessageWarning::NestedTooDeep { max: 4 }]);
    assert!(view.warnings[0].to_string().contains("nested"));
    assert!(!view.plain_text.contains("Deep text"));
    assert!(read(&nested(12)).plain_text.contains("Deep text"));
}

#[test]
fn oversized_input_is_cut() {
    let mime = format!("{HEADERS}\n{}", "Line of body text that repeats.\n".repeat(500));
    let view = read_with(&mime, &SafeReadOptions { max_input_bytes: 1024, ..Default::default() });
    assert!(view.truncated);
    assert_eq!(view.warnings, [MessageWarning::InputTruncated { max_bytes: 1024 }]);
    assert!(view.warnings[0].to_string().contains("1024"));
    assert!(view.plain_text.len() < 1024);
    assert!(view.plain_text.starts_with("Line of body"));
}

#[test]
fn long_text_is_cut() {
    let mime = format!("{HEADERS}\n{}", "0123456789".repeat(1000));
    let view = read_with(&mime, &SafeReadOptions { max_text_chars: 100, ..Default::default() });
    assert!(view.truncated);
    assert_eq!(view.plain_text.len(), 100);
    assert_eq!(view.warnings, [MessageWarning::TextTruncated]);
}

#[test]
fn long_html_is_cut() {
    let mime = message("text/html", &format!("<html><body>{}</body></html>", "<p>paragraph text</p>".repeat(2000)));
    let view = read_with(&mime, &SafeReadOptions { max_text_chars: 200, ..Default::default() });
    assert!(view.truncated);
    assert!(view.plain_text.len() <= 200);
    assert!(view.plain_text.starts_with("paragraph text\n\nparagraph text"));
    let view = read_with(&mime, &SafeReadOptions { max_html_chars: 200, ..Default::default() });
    assert!(view.warnings.contains(&MessageWarning::HtmlTruncated));
}

#[test]
fn malformed_input_gives_a_view() {
    for mime in [
        "",
        "\0\0\0\u{1}\u{2} garbage ÿþ",
        "Content-Type: multipart/mixed; boundary=x\r\n\r\n--x\r\nContent-Type: text/plain\r\n",
        "From: <<<@@@>>>\r\nSubject: =?bogus?Q?=ZZ?=\r\nContent-Type: text/html; charset=no-such-charset\r\n\r\n<a href=\"\r\n",
        "Content-Type: message/rfc822\r\n\r\nContent-Type: message/rfc822\r\n\r\n",
    ] {
        let latin1: Vec<u8> = mime.chars().map(|c| c as u8).collect();
        read_raw(&latin1, &SafeReadOptions::default());
    }
}

#[test]
fn hostile_attachment_names_are_sanitized() {
    let view = read(&message(
        "multipart/mixed; boundary=\"m\"",
        "
--m
Content-Type: text/plain

See attachments.
--m
Content-Type: application/octet-stream
Content-Disposition: attachment; filename=\"../../Windows/System32/evil.exe\"
Content-Transfer-Encoding: base64

TVqQAAMAAAAEAAAA//8AALgAAAAAAAAAQAAAAAAAAAA=
--m
Content-Type: application/pdf
Content-Disposition: attachment; filename*=utf-8''invoice%E2%80%AEfdp.exe

data
--m
Content-Type: text/plain
Content-Disposition: attachment; filename=\"CON.txt\"

text attachment
--m
Content-Type: image/png
Content-Disposition: inline; filename=\"logo.png\"
Content-ID: <logo@local>

png
--m--",
    ));
    let [exe, disguised, device, logo] = view.attachments.as_slice() else { panic!("{:?}", view.attachments) };
    assert_eq!(exe.sanitized_file_name, "evil.exe");
    assert!(exe.is_potentially_dangerous);
    assert_eq!(exe.content_type, "application/octet-stream");
    assert!(exe.approximate_size_bytes.is_some_and(|size| (32..36).contains(&size)));

    assert_eq!(disguised.sanitized_file_name, "invoicefdp.exe");
    assert!(disguised.is_potentially_dangerous);
    assert!(disguised.original_file_name_for_display.contains("\\u202E"));
    assert!(!disguised.original_file_name_for_display.contains('\u{202E}'));

    assert_eq!(device.sanitized_file_name, "_CON.txt");
    assert!(!device.is_potentially_dangerous);
    assert!(logo.is_inline);

    assert_eq!(view.warnings, [MessageWarning::InvisibleCharactersInAttachmentName]);
    assert_eq!(view.plain_text.trim(), "See attachments.");
}

#[test]
fn encoded_words_are_decoded() {
    let view = read(
        "From: =?UTF-8?Q?Ji=C5=99=C3=AD_Nov=C3=A1k?= <jiri@example.cz>
Subject: =?UTF-8?B?xb1sdcWlb3XEjWvDvSBrxa/FiA==?=
Content-Type: text/plain; charset=utf-8

body",
    );
    assert_eq!(view.subject, "Žluťoučký kůň");
    assert_eq!(view.from, "Jiří Novák <jiri@example.cz>");
}

#[test]
fn hidden_characters_are_removed_everywhere() {
    let view = read(
        "From: =?UTF-8?Q?Support=E2=80=AE?= <support@example.com>
Subject: =?UTF-8?Q?Invoice_=E2=80=AEcod.exe_=E2=80=8B?=
Content-Type: text/plain; charset=utf-8
Content-Transfer-Encoding: quoted-printable

Pay=E2=80=AE now=E2=80=8B=EF=BB=BF=01 please",
    );
    for text in [&view.subject, &view.from, &view.plain_text] {
        assert!(!text.contains(['\u{202E}', '\u{200B}', '\u{FEFF}', '\u{1}']), "{text:?}");
    }
    assert_eq!(view.subject, "Invoice cod.exe");
    assert!(view.warnings.contains(&MessageWarning::InvisibleCharactersInSubject));
    assert!(view.warnings.contains(&MessageWarning::InvisibleCharactersInText));
}

#[test]
fn a_sender_name_with_another_address_is_warned_about() {
    let view = read("From: \"ceo@bank.example\" <attacker@evil.example>\nSubject: x\n\nbody");
    assert_eq!(view.warnings, [MessageWarning::SenderNameShowsAnotherAddress]);
    assert!(view.warnings[0].to_string().contains("display name"));
}

#[test]
fn a_missing_date_is_none() {
    let view = read("Subject: x\n\nbody\n");
    assert_eq!(view.date_utc, None);
    assert_eq!(view.body_source, BodySource::PlainTextPart);
}

/// Never delivers anything.
struct StallingSource;
impl AsyncRead for StallingSource {
    fn poll_read(self: Pin<&mut Self>, _: &mut Context<'_>, _: &mut ReadBuf<'_>) -> Poll<std::io::Result<()>> {
        Poll::Pending
    }
}

#[tokio::test(start_paused = true)]
async fn a_stalled_source_times_out() {
    let options = SafeReadOptions { timeout: Some(Duration::from_secs(5)), ..Default::default() };
    let result = SafeMessageReader::new().read_from(StallingSource, options, &CancellationToken::new()).await;
    assert_eq!(result.unwrap_err(), MessageReadError::TimedOut);
}

#[tokio::test]
async fn the_caller_can_cancel() {
    let cancel = CancellationToken::new();
    let task = tokio::spawn({
        let cancel = cancel.clone();
        async move { SafeMessageReader::new().read_from(StallingSource, SafeReadOptions::default(), &cancel).await }
    });
    tokio::task::yield_now().await;
    assert!(!task.is_finished());
    cancel.cancel();
    assert_eq!(task.await.unwrap().unwrap_err(), MessageReadError::Cancelled);
    let result = SafeMessageReader::new().read(b"Subject: x\r\n\r\nx", &SafeReadOptions::default(), &cancel);
    assert_eq!(result.unwrap_err(), MessageReadError::Cancelled);
}

#[tokio::test]
async fn a_source_is_read_up_to_the_limit() {
    let raw = format!("Subject: x\r\n\r\n{}", "a".repeat(5000));
    let cancel = CancellationToken::new();
    let options = SafeReadOptions { max_input_bytes: 1000, ..Default::default() };
    let view = SafeMessageReader::new().read_from(raw.as_bytes(), options, &cancel).await.unwrap();
    assert!(view.truncated);
    assert_eq!(view.plain_text.len(), 1000 - 14);
    let view = SafeMessageReader::new().read_from(raw.as_bytes(), SafeReadOptions::default(), &cancel).await.unwrap();
    assert!(!view.truncated);
}

#[test]
fn invalid_options_are_rejected() {
    let options = SafeReadOptions { max_input_bytes: 0, ..Default::default() };
    let result = SafeMessageReader::new().read(b"", &options, &CancellationToken::new());
    assert_eq!(result.unwrap_err(), MessageReadError::InvalidOptions);
}

#[test]
fn the_number_of_links_is_limited() {
    let body: Vec<_> = (0..50).map(|i| format!("https://example.com/{i}")).collect();
    let view = read_with(&format!("{HEADERS}\n{}", body.join(" ")), &SafeReadOptions { max_links: 10, ..Default::default() });
    assert_eq!(view.links.len(), 10);
    assert_eq!(view.warnings, [MessageWarning::TooManyLinks { max: 10 }]);
}

#[test]
fn the_text_for_rules() {
    let extract = |mime: &str, max| SafeMessageReader::new().extract_plain_text(mime.as_bytes(), max);
    assert_eq!(extract("Subject: x\r\n\r\nHello rule\r\n", 100).unwrap().trim(), "Hello rule");
    assert_eq!(extract("Subject: x\r\n\r\nHello rule\r\n", 5).as_deref(), Some("Hello"));
    assert_eq!(extract("Subject: x\r\n\r\nHello", 0).as_deref(), Some(""));
    assert_eq!(extract("Content-Type: text/html\r\n\r\n<p>a</p><p>b</p>", 100).as_deref(), Some("a\n\nb"));
    // An attachment is no text.
    assert_eq!(extract("Content-Type: image/png\r\n\r\npng", 100).as_deref(), Some(""));
}

#[test]
fn text_is_decoded_with_its_charset_or_a_guess() {
    for (content_type, body, expected) in [
        ("text/plain; charset=windows-1250", &b"\x8Elu\x9Dou\xE8k\xFD"[..], "Žluťoučký"),
        ("text/plain; charset=iso-8859-2", b"\xB9\xEC", "šě"),
        ("text/plain; charset=gb2312", b"\xC4\xE3\xBA\xC3", "你好"),
        ("text/plain; charset=shift_jis", b"\x93\xFA\x96\x7B", "日本"),
        // Unknown or missing: UTF-8 if valid, otherwise Windows-1252.
        ("text/plain; charset=no-such-charset", "příklad".as_bytes(), "příklad"),
        ("text/plain", "příklad".as_bytes(), "příklad"),
        ("text/plain", b"caf\xE9", "café"),
        ("text/html", b"<meta charset=windows-1250><p>\x8Elu\x9D", "Žluť"),
        ("text/plain; charset=utf-8", b"a\xFFb", "a\u{FFFD}b"),
    ] {
        let mut raw = format!("Content-Type: {content_type}\r\n\r\n").into_bytes();
        raw.extend_from_slice(body);
        assert_eq!(read_raw(&raw, &SafeReadOptions::default()).plain_text, expected, "{content_type}");
    }
}

#[test]
fn header_fields_that_other_programs_do_not_encode_are_read() {
    let raw = b"From: Jos\xE9 <j@example.com>\r\nSubject: P\xC5\x99\xC3\xADklad\r\nDate: 8 Dec 2026 10:15 GMT\r\n\r\nbody";
    let view = read_raw(raw, &SafeReadOptions::default());
    assert_eq!(view.from, "José <j@example.com>");
    assert_eq!(view.subject, "Příklad");
    assert_eq!(view.date_utc, Some(Utc.with_ymd_and_hms(2026, 12, 8, 10, 15, 0).unwrap()));
}

#[test]
fn an_attached_message_is_an_attachment() {
    let view = read(&message(
        "multipart/mixed; boundary=m",
        "--m\nContent-Type: text/plain\n\nouter\n--m\nContent-Type: message/rfc822\n\nSubject: Re: Inner/1\n\ninner\n--m--\n",
    ));
    assert_eq!(view.plain_text, "outer");
    assert_eq!(view.attachments.len(), 1);
    assert_eq!(view.attachments[0].sanitized_file_name, "Re_ Inner_1.eml");
    assert_eq!(view.attachments[0].content_type, "message/rfc822");
}

/// A second sender field must not be hidden behind the first one.
#[test]
fn repeated_address_fields_are_all_shown() {
    let view = read("From: a@example.com\nFrom: b@example.com\nSubject: one\nSubject: two\n\nx");
    assert_eq!(view.from, "a@example.com, b@example.com");
    assert_eq!(view.subject, "one");
}
