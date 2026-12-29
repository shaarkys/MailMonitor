//! Conversion of untrusted header data (imap-pop3.md section 7, threat model T-MAIL-3).
//!
//! Values for display lose control, bidi and invisible characters and have a length limit. `mail-parser` decodes encoded
//! words, addresses and dates.
use chrono::{DateTime, FixedOffset, NaiveDate, TimeZone, Utc};
use mail_parser::HeaderForm;
use mailmonitor_core::messages::MailAddress;
use mailmonitor_security::text::clean_single_line;
use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::collections::BTreeMap;

const MAX_SUBJECT: usize = 1000;
const MAX_NAME: usize = 256;
const MAX_ADDRESS: usize = 320;
const MAX_HEADER_VALUE: usize = 2000;
const MAX_VALUES_PER_HEADER: usize = 20;
pub const MAX_RECIPIENTS: usize = 100;
const MAX_MESSAGE_ID: usize = 998;
/// Longest single header field; a block with a longer one counts as malformed.
const MAX_HEADER_LENGTH: usize = 64 * 1024;

#[derive(Debug)]
pub struct Header {
    pub name: String,
    /// The bytes after the colon, folded as received.
    raw: Vec<u8>,
}

impl Header {
    /// Unfolded and with encoded words decoded.
    pub fn value(&self) -> String {
        decode_text(&self.raw)
    }
}

#[derive(Debug)]
pub struct HeaderBlock {
    pub headers: Vec<Header>,
    /// SHA-256 of the block with CR LF line ends: the identity of a message on a POP3 server without UIDL. It equals the hash
    /// the .NET application computes, so existing databases stay valid.
    pub hash: [u8; 32],
}

impl HeaderBlock {
    /// Reads the headers at the start of `data`, up to the first empty line. `None` for a malformed block.
    pub fn parse(data: &[u8]) -> Option<Self> {
        if data.starts_with(b"From ") || data.first().is_some_and(|b| matches!(b, b' ' | b'\t')) {
            return None;
        }
        let mut canonical = Vec::with_capacity(data.len().min(MAX_HEADER_LENGTH));
        let mut fields: Vec<Vec<u8>> = vec![];
        for line in data.split_inclusive(|b| *b == b'\n') {
            let (content, ended) = match line.strip_suffix(b"\n") {
                Some(rest) => (rest.strip_suffix(b"\r").unwrap_or(rest), true),
                None => (line, false),
            };
            canonical.extend_from_slice(content);
            if ended {
                canonical.extend_from_slice(b"\r\n");
            }
            if content.is_empty() {
                break;
            }
            match fields.last_mut() {
                Some(field) if matches!(content[0], b' ' | b'\t') => {
                    field.extend_from_slice(b"\r\n");
                    field.extend_from_slice(content);
                }
                _ => fields.push(content.to_vec()),
            }
            if fields.last().is_some_and(|f| f.len() + 2 >= MAX_HEADER_LENGTH) {
                return None;
            }
        }
        let headers = fields
            .into_iter()
            .map(|field| {
                let colon = field.iter().position(|b| *b == b':');
                let (name, raw) = colon.map_or((field.as_slice(), &[][..]), |i| (&field[..i], &field[i + 1..]));
                Header { name: to_text(name).trim().to_owned(), raw: raw.to_vec() }
            })
            .collect();
        Some(Self { headers, hash: Sha256::digest(&canonical).into() })
    }

    fn first(&self, name: &str) -> Option<&Header> {
        self.headers.iter().find(|h| h.name.eq_ignore_ascii_case(name))
    }

    pub fn get(&self, name: &str) -> Option<String> {
        self.first(name).map(Header::value)
    }

    pub fn addresses(&self, name: &str) -> Vec<MailAddress> {
        let Some(header) = self.first(name) else { return vec![] };
        let raw = to_text(&header.raw);
        let parsed = HeaderForm::Addresses.parse(raw.as_bytes());
        let Some(list) = parsed.value().as_address() else { return vec![] };
        // A word without "@" and without angle brackets is no address ("undisclosed", "root").
        list.mailboxes()
            .filter(|m| raw.contains('<') || m.address().is_some_and(|a| a.contains('@')))
            .take(MAX_RECIPIENTS)
            .map(|m| mail_address(m.name(), m.address().unwrap_or_default()))
            .collect()
    }

    /// Receive time of a POP3 message: the topmost `Received` header, which the receiving server wrote, else `Date`.
    pub fn received_time(&self) -> Option<DateTime<Utc>> {
        self.get("Received").and_then(|r| parse_date(r.rsplit_once(';')?.1)).or_else(|| parse_date(&self.get("Date")?))
    }

    /// Without the body only a guess is possible: `multipart/mixed` usually has attachments, so the answer is unknown.
    pub fn has_attachments(&self) -> Option<bool> {
        let mixed = self
            .get("Content-Type")
            .is_some_and(|t| t.trim_start().get(..15).is_some_and(|t| t.eq_ignore_ascii_case("multipart/mixed")));
        if mixed { None } else { Some(false) }
    }

    /// The wanted fields with lower-case names, for rules.
    pub fn select(&self, names: &[String]) -> BTreeMap<String, Vec<String>> {
        let mut result = BTreeMap::<String, Vec<String>>::new();
        for header in self.headers.iter().filter(|h| names.iter().any(|n| n.eq_ignore_ascii_case(&h.name))) {
            let values = result.entry(header.name.to_ascii_lowercase()).or_default();
            if values.len() < MAX_VALUES_PER_HEADER {
                values.push(clean_single_line(&header.value(), MAX_HEADER_VALUE));
            }
        }
        result
    }
}

/// UTF-8, or Latin-1 when the bytes are not valid UTF-8.
pub fn to_text(bytes: &[u8]) -> Cow<'_, str> {
    match std::str::from_utf8(bytes) {
        Ok(text) => Cow::Borrowed(text),
        Err(_) => Cow::Owned(bytes.iter().map(|b| char::from(*b)).collect()),
    }
}

/// Unfolds an unstructured header value and decodes encoded words.
pub fn decode_text(raw: &[u8]) -> String {
    let text = to_text(raw);
    if text.contains("=?")
        && let Some(decoded) = HeaderForm::Text.parse(text.as_bytes()).value().as_text()
    {
        return decoded.trim().to_owned();
    }
    text.replace(['\r', '\n'], "").trim().to_owned()
}

pub fn clean_subject(subject: &str) -> String {
    clean_single_line(subject, MAX_SUBJECT)
}

/// Without angle brackets; informational only.
pub fn clean_message_id(id: &str) -> Option<String> {
    let id = id.trim();
    let id = id.strip_prefix('<').unwrap_or(id);
    let id = clean_single_line(id.strip_suffix('>').unwrap_or(id), MAX_MESSAGE_ID);
    (!id.is_empty()).then_some(id)
}

pub fn mail_address(name: Option<&str>, address: &str) -> MailAddress {
    let name = clean_single_line(name.unwrap_or_default(), MAX_NAME);
    MailAddress { display_name: (!name.is_empty()).then_some(name), address: clean_single_line(address, MAX_ADDRESS) }
}

/// Completes a time like `10:00`, which RFC 5322 allows.
fn insert_seconds(text: &str) -> Option<String> {
    let (before, after) = text.split_once(':')?;
    let digits = after.bytes().take_while(u8::is_ascii_digit).count();
    let rest = &after[digits..];
    (digits > 0 && !rest.starts_with(':')).then(|| format!("{before}:{}:00{rest}", &after[..digits]))
}

/// An RFC 5322 date, or the asctime and ISO forms some programs write. A missing zone means UTC.
pub fn parse_date(text: &str) -> Option<DateTime<Utc>> {
    let text = text.trim();
    for format in ["%Y-%m-%d %H:%M:%S", "%a %b %e %H:%M:%S %Y"] {
        if let Ok(time) = chrono::NaiveDateTime::parse_from_str(text, format) {
            return Some(time.and_utc());
        }
    }
    // `mail-parser` wants the seconds and a zone.
    let with_seconds = insert_seconds(text);
    let text = with_seconds.as_deref().unwrap_or(text);
    let parse = mail_parser::DateTime::parse_rfc822;
    let date = parse(text).or_else(|| parse(&format!("{text} +0000")))?;
    let local = NaiveDate::from_ymd_opt(date.year.into(), date.month.into(), date.day.into())?.and_hms_opt(
        date.hour.into(),
        date.minute.into(),
        // A leap second.
        u32::from(date.second).min(59),
    )?;
    let offset = i32::from(date.tz_hour) * 3600 + i32::from(date.tz_minute) * 60;
    let zone = FixedOffset::east_opt(if date.tz_before_gmt { -offset } else { offset })?;
    Some(zone.from_local_datetime(&local).single()?.to_utc())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hash(data: &str) -> String {
        HeaderBlock::parse(data.as_bytes()).unwrap().hash.iter().map(|b| format!("{b:02x}")).collect()
    }

    /// Expected values were produced by the .NET application's own code (MimeKit).
    #[test]
    fn header_hashes_equal_those_of_the_net_application() {
        for (block, expected) in [
            (
                "From: Alice <alice@example.com>\r\nSubject: Plain\r\nTo: user@example.com\r\n\r\n",
                "2f0d10b7b478eafd7fff7760386cd23290bed1b2dc83acf7e1a092e7c1dbc569",
            ),
            (
                "Subject: LF only\nTo: a@example.com,\n b@example.com\n\n",
                "e6b13206a751b0d1e82687de5eb2afbd7e2ee0c91a26cbebca7b6f11e4f7e3ca",
            ),
            (
                "Subject: raw é utf8\r\nBroken line without colon\r\nX: 1\r\n\r\n",
                "d5023de57c75cfa6bf75ff897e59a617ff80f4b45e7b108f32b0c6ba924ecfca",
            ),
            ("Subject: no blank line at end\r\nX: y", "7b205cef8f747433e3576d72e2ec7322406da5b2595e1873e2f9ddd67b3ff102"),
        ] {
            assert_eq!(hash(block), expected, "{block:?}");
        }
        // The body does not belong to the hash.
        assert_eq!(hash("A: b\r\n\r\n"), hash("A: b\r\n\r\nbody"));
        assert_ne!(hash("A: b\r\n"), hash("A: b\r\n\r\n"));
    }

    #[test]
    fn malformed_blocks_are_recognized() {
        assert!(HeaderBlock::parse(b"From someone Mon Dec 7\r\nA: b\r\n\r\n").is_none());
        assert!(HeaderBlock::parse(b" folded\r\nA: b\r\n\r\n").is_none());
        let long = |n: usize| format!("X: {}\r\n\r\n", "a".repeat(n));
        assert!(HeaderBlock::parse(long(65_500).as_bytes()).is_some());
        assert!(HeaderBlock::parse(long(65_536).as_bytes()).is_none());
        assert!(HeaderBlock::parse(b"").unwrap().headers.is_empty());
    }

    #[test]
    fn values_are_unfolded_and_decoded() {
        let block = HeaderBlock::parse(
            b"X-A: x\r\n  folded\r\n\tmore \r\nX-B : spaced\r\nX-C: =?utf-8?Q?a_b?=c =?utf-8?B?xb4=?=\r\nX-D: caf\xe9\r\nbroken\r\n\r\n",
        )
        .unwrap();
        let all: Vec<_> = block.headers.iter().map(|h| (h.name.as_str(), h.value())).collect();
        assert_eq!(all[0], ("X-A", "x  folded\tmore".to_owned()));
        assert_eq!(all[1], ("X-B", "spaced".to_owned()));
        assert_eq!(all[2], ("X-C", "a bc ž".to_owned()));
        assert_eq!(all[3], ("X-D", "café".to_owned()));
        assert_eq!(all[4], ("broken", String::new()));
    }

    #[test]
    fn addresses_are_read_like_the_net_application_does() {
        let read = |value: &str| {
            HeaderBlock::parse(format!("From: {value}\r\n\r\n").as_bytes())
                .unwrap()
                .addresses("from")
                .into_iter()
                .map(|a| (a.display_name.unwrap_or_default(), a.address))
                .collect::<Vec<_>>()
        };
        let pair = |a: &str, b: &str| (a.to_owned(), b.to_owned());
        assert_eq!(
            read(
                "\"Doe, John\" <john@example.com>, Group: a@example.com, b@example.com;, =?utf-8?Q?J=C3=A1n?= <jan@example.com>"
            ),
            [
                pair("Doe, John", "john@example.com"),
                pair("", "a@example.com"),
                pair("", "b@example.com"),
                pair("Ján", "jan@example.com")
            ]
        );
        assert!(read("undisclosed-recipients:;").is_empty());
        assert!(read("root").is_empty());
        assert_eq!(read("a@example.com (Comment Name)"), [pair("Comment Name", "a@example.com")]);
    }

    #[test]
    fn dates_are_read_like_the_net_application_does() {
        for (text, expected) in [
            ("Mon, 7 Dec 2026 10:00:00 +0100 (CET)", 1_796_634_000),
            ("7 Dec 26 10:00 GMT", 1_796_637_600),
            ("Mon Dec  7 10:00:00 2026", 1_796_637_600),
            ("2026-12-07 10:00:00", 1_796_637_600),
            ("Mon, 7 Dec 2026 10:00:00", 1_796_637_600),
            ("Mon, 7 Dec 2026 10:00:00 EST", 1_796_655_600),
        ] {
            assert_eq!(parse_date(text).map(|d| d.timestamp()), Some(expected), "{text}");
        }
        assert_eq!(parse_date("garbage"), None);
        assert_eq!(parse_date("Mon, 32 Dec 2026 10:00:00 +0000"), None);
    }

    #[test]
    fn message_ids_and_received_time() {
        assert_eq!(clean_message_id(" <a@b> ").as_deref(), Some("a@b"));
        assert_eq!(clean_message_id("<>"), None);
        let block = HeaderBlock::parse(
            b"Received: from a by b; Mon, 7 Dec 2026 10:00:00 +0000\r\nReceived: x; Tue, 8 Dec 2026 10:00:00 +0000\r\nDate: Wed, 9 Dec 2026 10:00:00 +0000\r\n\r\n",
        )
        .unwrap();
        assert_eq!(block.received_time().unwrap().timestamp(), 1_796_637_600);
    }
}
