//! Input made to break the parser, the converter or the sanitizer.
use mailmonitor_core::CancellationToken;
use mailmonitor_security::{
    LinkInspector, MessageReadError, MessageWarning, SafeMessageReader, SafeMessageView, SafeReadOptions,
    content::attachments::sanitize_file_name, parse_certificate_rejection, redaction::redact,
};
use std::time::{Duration, Instant};

fn read(raw: &[u8]) -> SafeMessageView {
    let started = Instant::now();
    let view = SafeMessageReader::new().read(raw, &SafeReadOptions::default(), &CancellationToken::new()).unwrap();
    assert!(started.elapsed() < Duration::from_secs(10));
    if let Some(page) = &view.formatted {
        assert_safe(&page.html);
    }
    view
}

/// Only markup that the sanitizer writes: every `<` in the page starts one of its tags.
fn assert_safe(page: &str) {
    let body = &page[page.find("</style>").unwrap()..].to_lowercase();
    for tag in
        ["script", "iframe", "object", "embed", "svg", "math", "form", "input", "meta", "base", "link", "template", "noscript"]
    {
        assert!(!body.contains(&format!("<{tag}")), "<{tag} in {body}");
    }
    let mut in_tag = false;
    let mut quoted = false;
    let mut tag = String::new();
    for c in body.chars() {
        match c {
            '<' if !in_tag => in_tag = true,
            '"' if in_tag => quoted = !quoted,
            '>' if in_tag && !quoted => {
                assert!(!tag.split_whitespace().any(|name| name.starts_with("on")), "{tag}");
                in_tag = false;
                tag.clear();
            }
            _ if in_tag && !quoted => tag.push(c),
            _ => {}
        }
    }
}

fn html(html: &str) -> SafeMessageView {
    read(format!("Content-Type: text/html; charset=utf-8\r\n\r\n{html}").as_bytes())
}

#[test]
fn ten_thousand_nested_multiparts() {
    let mut raw = String::from("Content-Type: multipart/mixed; boundary=b0\r\n\r\n");
    for i in 0..10_000 {
        raw += &format!("--b{i}\r\nContent-Type: multipart/mixed; boundary=b{}\r\n\r\n", i + 1);
    }
    raw += "--b10000\r\n\r\nDeep text";
    let view = read(raw.as_bytes());
    assert!(view.warnings.contains(&MessageWarning::NestedTooDeep { max: 32 }), "{:?}", view.warnings);
    assert!(!view.plain_text.contains("Deep text"));
}

#[test]
fn ten_thousand_nested_messages() {
    let raw = "Content-Type: message/rfc822\r\n\r\n".repeat(10_000);
    assert!(read(raw.as_bytes()).attachments.len() <= 1);
}

/// All parts share one boundary, so every level sees every delimiter.
#[test]
fn a_boundary_shared_by_all_levels() {
    let raw = "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n".repeat(20_000);
    read(raw.as_bytes());
}

#[test]
fn too_many_parts() {
    let raw = format!("Content-Type: multipart/mixed; boundary=b\r\n\r\n{}--b--", "--b\r\n\r\nx\r\n".repeat(5000));
    let view = read(raw.as_bytes());
    assert!(view.truncated);
    assert!(view.warnings.contains(&MessageWarning::TooManyParts { max: 1000 }));
    let attachments = "--b\r\nContent-Type: image/png\r\n\r\nx\r\n".repeat(900);
    let view = read(format!("Content-Type: multipart/mixed; boundary=b\r\n\r\n{attachments}--b--").as_bytes());
    assert_eq!(view.attachments.len(), 200);
    assert_eq!(view.warnings, [MessageWarning::TooManyAttachments { max: 200 }]);
}

#[test]
fn huge_headers() {
    let view = read(format!("Subject: {}\r\n\r\nbody", "a".repeat(100_000)).as_bytes());
    assert_eq!(view.warnings, [MessageWarning::Malformed]);
    // Folded over many lines it is still one header.
    let view = read(format!("Subject: x{}\r\n\r\nbody", "\r\n aaaaaaaa".repeat(10_000)).as_bytes());
    assert_eq!(view.warnings, [MessageWarning::Malformed]);
    let view = read(format!("Subject: {}\r\n\r\nbody", "a".repeat(60_000)).as_bytes());
    assert_eq!(view.subject.len(), 2000);
    assert_eq!(view.plain_text, "body");
    // Many recipients and many fields.
    let view = read(format!("To: {}\r\n\r\nbody", "a@example.com,".repeat(4000)).as_bytes());
    assert!(view.to.len() <= 2000 && view.to.starts_with("a@example.com, a@example.com"));
    read(format!("{}\r\nbody", "X: y\r\n".repeat(200_000)).as_bytes());
    read(format!("To: {}\r\n\r\nbody", "(".repeat(60_000)).as_bytes());
    read(format!("Content-Type: text/plain{}\r\n\r\nbody", ";a*0*=x".repeat(8000)).as_bytes());
}

#[test]
fn invalid_utf8_everywhere() {
    let mut raw =
        b"From: \xFF\xFE <a\xC3@example.com>\r\nSubject: \xE2\x80 x\r\nContent-Type: text/html; charset=utf-8\r\n\r\n".to_vec();
    raw.extend_from_slice(b"<p title=\"\xFF\">a\xF0\x9F b</p><a href=\"https://ex\xC3ample.com/\">\xED\xA0\x80</a>");
    let view = read(&raw);
    assert!(view.plain_text.contains('a') && view.plain_text.contains('b'));
    assert!(view.formatted.is_some());
}

/// Markup that a sanitizer reads differently than a browser.
#[test]
fn mutation_samples_stay_harmless() {
    for sample in [
        "<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\">",
        "<math><mtext><table><mglyph><style><!--</style><img title=\"--&gt;&lt;img src=1 onerror=alert(1)&gt;\">",
        "<svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\">",
        "<form><math><mtext></form><form><mglyph><style></math><img src onerror=alert(1)>",
        "<svg><desc><noscript></noscript></desc><style><!--</style><img src=x onerror=alert(1)>--></style></svg>",
        "<template><style></template><img src=x onerror=alert(1)></style>",
        "<select><template><style><!--</style><a rel=\"--></style></template></select><script>alert(1)</script>\">",
        "<textarea></textarea><script>alert(1)</script></textarea>",
        "<xmp><p title=\"</xmp><img src=x onerror=alert(1)>\">",
        "<title><!--</title><img src=x onerror=alert(1)>-->",
        "<!--><img src=x onerror=alert(1)>-->",
        "<!--!><img src=x onerror=alert(1)>--!><script>alert(1)</script>",
        "<![CDATA[><img src=x onerror=alert(1)>]]>",
        "<svg><![CDATA[</svg><img src=x onerror=alert(1)>]]>",
        "<?xml ><img src=x onerror=alert(1)>?>",
        "<p title='a\"onmouseover=alert(1) b'>x</p>",
        "<p title=`>` onclick=alert(1)>x</p>",
        "<img src=\"x` `<script>alert(1)</script>\"` `>",
        "<a href=\"&#106;avascript&colon;alert(1)\">x</a>",
        "<table><td><svg><title><table><a href=\"</title></svg><img src=x onerror=alert(1)>\">",
        "<plaintext><script>alert(1)</script>",
        "<style>p{}<!-- </style><script>alert(1)</script> --></style>",
        "<div style=\"color:red;}</style><script>alert(1)</script>\">",
    ] {
        let view = html(sample);
        let page = view.formatted.unwrap_or_else(|| panic!("{sample}")).html;
        let rest = &page[page.find("</style>").unwrap()..];
        assert!(!rest.contains("<img"), "{sample} -> {rest}");
    }
}

#[test]
fn deep_and_long_markup() {
    for piece in [
        "<div>",
        "<table><tr><td>",
        "<ul><li>",
        "<blockquote>",
        "<b>",
        "<a href=https://a.example/>",
        "<svg>",
        "</div>",
        "<",
        "<!--",
        "&",
        "&#",
        "<p ",
        "\"",
        "<style>/*",
        "<img alt='",
    ] {
        html(&piece.repeat(50_000));
    }
}

#[test]
fn the_time_limit_covers_all_work() {
    let raw = format!("Content-Type: text/html\r\n\r\n{}", "<a href=https://a.example/>x</a>".repeat(100_000));
    let options = SafeReadOptions { timeout: Some(Duration::from_millis(1)), ..Default::default() };
    let started = Instant::now();
    let result = SafeMessageReader::new().read(raw.as_bytes(), &options, &CancellationToken::new());
    assert_eq!(result.unwrap_err(), MessageReadError::TimedOut);
    assert!(started.elapsed() < Duration::from_secs(2), "{:?}", started.elapsed());
}

/// xorshift64*: the same input in every run.
struct Random(u64);
impl Random {
    fn next(&mut self, below: usize) -> usize {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        (self.0.wrapping_mul(0x2545_F491_4F6C_DD1D) >> 33) as usize % below
    }
}

#[test]
fn random_bytes_do_not_panic() {
    let mut random = Random(12_345);
    for _ in 0..300 {
        let bytes: Vec<u8> = (0..random.next(4096) + 1).map(|_| random.next(256) as u8).collect();
        read(&bytes);
        let text = String::from_utf8_lossy(&bytes);
        redact(&text);
        sanitize_file_name(&text);
        LinkInspector.inspect(&text, Some(&text));
        parse_certificate_rejection(&text);
    }
}

const SAMPLE: &str = "From: =?UTF-8?B?xb1sdcWl?= \"a, b\" <a@example.com>, group: b@example.com, c@example.com;\r\n\
Subject: =?iso-8859-2?Q?=B9=EC?=\r\n =?utf-8?q?x?=\r\nDate: Tue, 08 Dec 2026 10:15:00 +0100\r\nMIME-Version: 1.0\r\n\
Content-Type: multipart/mixed; boundary=\"b1\"\r\n\r\n--b1\r\nContent-Type: multipart/related; boundary=b2\r\n\r\n--b2\r\n\
Content-Type: text/html; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n\
<html><head><style>p{color:red}</style></head><body><p style=3D\"width:1px\">P=C5=99=C3=\r\n=ADklad &amp; <a href=3D\"https://www.example.com/?a=3D1\">example.org</a></p>\
<table><tr><td>1<td>2</table><ul><li>x</ul><img src=3D\"cid:p\"><img src=3D\"https://example.net/x.png\"></body></html>\r\n--b2\r\n\
Content-Type: image/png\r\nContent-ID: <p>\r\nContent-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b2--\r\n--b1\r\n\
Content-Type: message/rfc822\r\n\r\nSubject: inner\r\n\r\nx\r\n--b1\r\nContent-Type: application/x; name*0*=utf-8''a%20; name*1=b.exe\r\n\r\nx\r\n--b1--\r\n";

#[test]
fn every_truncation_of_a_message_is_read() {
    let full = read(SAMPLE.as_bytes());
    assert!(full.plain_text.contains("Příklad & example.org"), "{}", full.plain_text);
    assert_eq!(full.attachments.len(), 3);
    for end in 0..SAMPLE.len() {
        read(&SAMPLE.as_bytes()[..end]);
    }
}

#[test]
fn damaged_messages_do_not_panic() {
    let mut random = Random(98_765);
    for _ in 0..3000 {
        let mut raw = SAMPLE.as_bytes().to_vec();
        for _ in 0..=random.next(8) {
            let at = random.next(raw.len());
            match random.next(4) {
                0 => raw[at] = random.next(256) as u8,
                1 => drop(raw.remove(at)),
                2 => raw.insert(at, b"<>\"'=;:\r\n-&"[random.next(11)]),
                _ => {
                    let end = (at + random.next(200)).min(raw.len());
                    let copy = raw[at..end].to_vec();
                    let to = random.next(raw.len());
                    raw.splice(to..to, copy);
                }
            }
        }
        read(&raw);
    }
}
