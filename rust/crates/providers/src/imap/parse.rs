//! Server responses. `imap-proto` parses them; this module closes the gaps where its result would be wrong or unsafe:
//! it panics on `INTERNALDATE NIL`, follows nested body structures without a limit, leaves the backslashes in quoted strings
//! and always writes the inbox as `INBOX`.
use super::roles::{Folder, decode_name};
use crate::metadata::{self, HeaderBlock};
use chrono::{DateTime, Utc};
use imap_proto::{AttributeValue, BodyStructure, MailboxDatum, NameAttribute, Response};
use mailmonitor_core::messages::{FolderRole, MailAddress};
use std::borrow::Cow;
use std::ops::RangeInclusive;

const MAX_DEPTH: usize = 100;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Status {
    Ok,
    No,
    Bad,
    Bye,
    PreAuth,
}

/// `OK [CODE arguments] text`.
#[derive(Debug)]
pub struct StatusLine {
    pub status: Status,
    /// Without brackets; empty when there is none.
    pub code: String,
    /// Everything after the status word.
    pub text: String,
}

impl StatusLine {
    /// The arguments of a response code with this name.
    pub fn code(&self, name: &str) -> Option<&str> {
        let (word, arguments) = self.code.split_once(' ').unwrap_or((&self.code, ""));
        word.eq_ignore_ascii_case(name).then_some(arguments)
    }
}

pub fn parse_status(line: &[u8]) -> Option<StatusLine> {
    let line = String::from_utf8_lossy(line);
    let line = line.trim_end_matches(['\r', '\n']);
    let (word, text) = line.split_once(' ').unwrap_or((line, ""));
    let status = match word.to_ascii_uppercase().as_str() {
        "OK" => Status::Ok,
        "NO" => Status::No,
        "BAD" => Status::Bad,
        "BYE" => Status::Bye,
        "PREAUTH" => Status::PreAuth,
        _ => return None,
    };
    let code = text.strip_prefix('[').and_then(|t| t.split_once(']')).map_or("", |(code, _)| code);
    Some(StatusLine { status, code: code.to_owned(), text: text.to_owned() })
}

/// Where messages were copied or moved to, as `COPYUID` tells it. Both sets name the same number of messages.
#[derive(Debug, PartialEq)]
pub struct CopiedUids {
    /// UIDVALIDITY of the target folder.
    pub validity: u32,
    pub source: Vec<RangeInclusive<u32>>,
    pub target: Vec<RangeInclusive<u32>>,
}

/// The answer of `COPYUID`: `None` when there is no such code, `Err` when it is unreadable. (`imap-proto` reads it too, but
/// does not export the type of its result.)
pub fn copied_uids(line: &StatusLine) -> Option<Result<CopiedUids, ()>> {
    let mut parts = line.code("COPYUID")?.split_ascii_whitespace();
    let (validity, source, target, rest) = (parts.next(), parts.next(), parts.next(), parts.next());
    let count = |set: &[RangeInclusive<u32>]| set.iter().map(|r| u64::from(r.end() - r.start()) + 1).sum::<u64>();
    let read = || {
        let validity = validity?.parse::<u32>().ok()?;
        let (source, target) = (uid_ranges(source?)?, uid_ranges(target?)?);
        // Each copied message has exactly one new UID.
        (rest.is_none() && count(&source) == count(&target)).then_some(CopiedUids { validity, source, target })
    };
    Some(read().ok_or(()))
}

fn uid_ranges(set: &str) -> Option<Vec<RangeInclusive<u32>>> {
    let uid = |text: &str| text.parse::<u32>().ok().filter(|u| *u > 0);
    set.split(',')
        .map(|part| {
            let (first, last) = part.split_once(':').unwrap_or((part, part));
            Some(ordered(&(uid(first)?..=uid(last)?)))
        })
        .collect()
}

fn ordered(range: &RangeInclusive<u32>) -> RangeInclusive<u32> {
    *range.start().min(range.end())..=*range.start().max(range.end())
}

/// Name, address, date and so on of one message, as far as the server sent them.
#[derive(Debug, Default)]
pub struct Fetched {
    pub uid: u32,
    /// (seen, flagged)
    pub flags: Option<(bool, bool)>,
    pub size: Option<u32>,
    pub internal_date: Option<DateTime<Utc>>,
    pub envelope: Option<EnvelopeData>,
    pub has_attachments: Option<bool>,
    pub headers: Option<HeaderBlock>,
    /// `BODY[]`
    pub body: Option<Vec<u8>>,
    /// `BODY[HEADER]`
    pub header_block: Option<Vec<u8>>,
}

#[derive(Debug, Default)]
pub struct EnvelopeData {
    pub subject: String,
    pub from: Option<MailAddress>,
    pub to: Vec<MailAddress>,
    pub date: Option<DateTime<Utc>>,
    pub message_id: Option<String>,
}

impl Fetched {
    /// Takes over what another response for the same message contains.
    pub fn merge(&mut self, other: Self) {
        fn take<T>(target: &mut Option<T>, value: Option<T>) {
            if value.is_some() {
                *target = value;
            }
        }
        take(&mut self.flags, other.flags);
        take(&mut self.size, other.size);
        take(&mut self.internal_date, other.internal_date);
        take(&mut self.envelope, other.envelope);
        take(&mut self.has_attachments, other.has_attachments);
        take(&mut self.headers, other.headers);
        take(&mut self.body, other.body);
        take(&mut self.header_block, other.header_block);
    }
}

pub enum Data {
    Exists(u32),
    Expunge,
    Vanished {
        earlier: bool,
        uids: Vec<RangeInclusive<u32>>,
    },
    Search(Vec<u32>),
    List(Folder),
    /// `None`: no UID, so it cannot be assigned to a message.
    Fetch(Option<Fetched>),
    Capabilities(Vec<String>),
    /// QRESYNC was switched on.
    Enabled {
        qresync: bool,
    },
    Namespace(String),
    /// FETCH, SEARCH, LIST or VANISHED that cannot be read.
    Unreadable(&'static str),
    Other,
}

/// An untagged response other than a status line. `frame` is complete, with its literals and the last line end.
pub fn parse_data(frame: &mut [u8]) -> Data {
    let head = String::from_utf8_lossy(&frame[..frame.len().min(64)]).to_ascii_uppercase();
    let mut words = head.split_ascii_whitespace().skip(1);
    let first = words.next().unwrap_or_default();
    let kind = if first.bytes().all(|b| b.is_ascii_digit()) { words.next().unwrap_or_default() } else { first };
    let kind = match kind {
        "CAPABILITY" => {
            return Data::Capabilities(split_words(&String::from_utf8_lossy(frame)).skip(2).collect());
        }
        "ENABLED" => {
            let qresync = split_words(&String::from_utf8_lossy(frame)).any(|w| w == "QRESYNC");
            return Data::Enabled { qresync };
        }
        "NAMESPACE" => return Data::Namespace(personal_prefix(&String::from_utf8_lossy(frame))),
        "FETCH" => "FETCH",
        "SEARCH" => {
            // CONDSTORE adds "(MODSEQ n)", which the parser does not know.
            if let Some(open) = frame.iter().position(|b| *b == b'(') {
                frame[open..].fill(b' ');
                let end = frame[..open].trim_ascii_end().len();
                return search(&[&frame[..end], b"\r\n"].concat());
            }
            return search(frame);
        }
        "LIST" => "LIST",
        "VANISHED" => "VANISHED",
        "EXISTS" => "EXISTS",
        "EXPUNGE" => return Data::Expunge,
        _ => return Data::Other,
    };
    let (depth, without_date) = survey(frame);
    if depth > MAX_DEPTH {
        return Data::Unreadable(kind);
    }
    for position in without_date {
        frame[position + 13..position + 16].copy_from_slice(b"\" \"");
    }
    let frame = &*frame;
    match Response::parse(frame) {
        Ok(([], Response::MailboxData(MailboxDatum::Exists(count)))) => Data::Exists(count),
        Ok(([], Response::Vanished { earlier, uids })) => Data::Vanished { earlier, uids: uids.iter().map(ordered).collect() },
        Ok(([], Response::MailboxData(MailboxDatum::List(list)))) => {
            let mut folder = Folder { selectable: true, ..Folder::default() };
            for attribute in &list.name_attributes {
                match attribute {
                    NameAttribute::NoSelect => folder.selectable = false,
                    NameAttribute::Extension(name) if name.eq_ignore_ascii_case("\\NonExistent") => {
                        folder.selectable = false;
                    }
                    NameAttribute::Trash => folder.special.push(FolderRole::Trash),
                    NameAttribute::Junk => folder.special.push(FolderRole::Junk),
                    NameAttribute::Archive => folder.special.push(FolderRole::Archive),
                    NameAttribute::Sent => folder.special.push(FolderRole::Sent),
                    NameAttribute::Drafts => folder.special.push(FolderRole::Drafts),
                    NameAttribute::All => folder.special.push(FolderRole::All),
                    _ => {}
                }
            }
            folder.delimiter = list.delimiter.as_ref().and_then(|d| d.trim_start_matches('\\').chars().next().or(Some('\\')));
            folder.wire = if list.name == "INBOX" {
                // The spelling of the server is part of the message identifiers.
                let text = String::from_utf8_lossy(frame);
                let name = text.trim_end().trim_end_matches('"');
                let spelled = name.get(name.len().saturating_sub(5)..).filter(|n| n.eq_ignore_ascii_case("INBOX"));
                spelled.unwrap_or("INBOX").to_owned()
            } else {
                String::from_utf8_lossy(&unquote(frame, list.name.as_bytes())).into_owned()
            };
            folder.id = decode_name(&folder.wire);
            Data::List(folder)
        }
        Ok(([], Response::Fetch(_, attributes))) => {
            // The parser reports items it does not understand as unknown; one of them may have been the UID.
            let unknown = attributes.iter().any(|a| matches!(a, AttributeValue::Unknown));
            match fetched(frame, attributes) {
                None if unknown => Data::Unreadable(kind),
                message => Data::Fetch(message),
            }
        }
        _ => Data::Unreadable(kind),
    }
}

fn search(frame: &[u8]) -> Data {
    match Response::parse(frame) {
        Ok(([], Response::MailboxData(MailboxDatum::Search(uids)))) => Data::Search(uids),
        _ => Data::Unreadable("SEARCH"),
    }
}

pub fn split_words(text: &str) -> impl Iterator<Item = String> {
    text.split_ascii_whitespace().map(str::to_ascii_uppercase)
}

/// The prefix of the first personal namespace, as written on the wire.
fn personal_prefix(text: &str) -> String {
    let quoted = text.split_once("((\"").map(|(_, rest)| rest);
    let prefix = quoted.and_then(|rest| rest.split_once('"')).map_or("", |(prefix, _)| prefix);
    if prefix.contains('\\') { String::new() } else { prefix.to_owned() }
}

fn fetched(frame: &[u8], attributes: Vec<AttributeValue<'_>>) -> Option<Fetched> {
    let mut result = Fetched::default();
    for attribute in attributes {
        match attribute {
            AttributeValue::Uid(uid) => result.uid = uid,
            AttributeValue::Rfc822Size(size) => result.size = Some(size),
            AttributeValue::Flags(flags) => {
                let has = |name: &str| flags.iter().any(|f| f.eq_ignore_ascii_case(name));
                result.flags = Some((has("\\Seen"), has("\\Flagged")));
            }
            AttributeValue::InternalDate(date) => {
                let date = DateTime::parse_from_str(date.trim(), "%d-%b-%Y %H:%M:%S %z");
                result.internal_date = date.ok().map(|d| d.to_utc());
            }
            AttributeValue::Envelope(envelope) => {
                let text = |value: &Option<Cow<'_, [u8]>>| value.as_ref().map(|v| metadata::decode_text(&unquote(frame, v)));
                let people = |list: &Option<Vec<imap_proto::Address<'_>>>| addresses(frame, list.as_deref().unwrap_or(&[]));
                result.envelope = Some(EnvelopeData {
                    subject: metadata::clean_subject(&text(&envelope.subject).unwrap_or_default()),
                    from: people(&envelope.from).into_iter().next(),
                    to: people(&envelope.to),
                    date: text(&envelope.date).and_then(|d| metadata::parse_date(&d)),
                    message_id: text(&envelope.message_id).and_then(|id| metadata::clean_message_id(&id)),
                });
            }
            AttributeValue::BodyStructure(body) => result.has_attachments = Some(has_attachment(&body)),
            AttributeValue::BodySection { section, data, .. } => {
                use imap_proto::{MessageSection, SectionPath};
                let data = data.as_ref().map(|d| unquote(frame, d).into_owned());
                match section {
                    None => result.body = data,
                    Some(SectionPath::Full(MessageSection::Header)) => {
                        result.headers = data.as_deref().and_then(HeaderBlock::parse);
                        result.header_block = data;
                    }
                    Some(_) => {}
                }
            }
            _ => {}
        }
    }
    (result.uid != 0).then_some(result)
}

/// A group is flattened: its start (no host) and its end (nothing at all) are left out.
fn addresses(frame: &[u8], list: &[imap_proto::Address<'_>]) -> Vec<MailAddress> {
    let mut result = vec![];
    for (index, address) in list.iter().enumerate() {
        let text = |value: &Cow<'_, [u8]>| metadata::to_text(&unquote(frame, value)).into_owned();
        let Some(mailbox) = address.mailbox.as_ref().map(text) else { continue };
        let host = address.host.as_ref().map(text).filter(|h| !h.is_empty());
        if host.is_none() && list[index..].iter().any(|a| a.mailbox.is_none()) {
            continue;
        }
        let name = address.name.as_ref().map(|n| metadata::decode_text(&unquote(frame, n)));
        let full = host.map_or_else(|| mailbox.clone(), |host| format!("{mailbox}@{host}"));
        result.push(metadata::mail_address(name.as_deref(), &full));
        if result.len() == metadata::MAX_RECIPIENTS {
            break;
        }
    }
    result
}

fn has_attachment(body: &BodyStructure<'_>) -> bool {
    match body {
        BodyStructure::Multipart { bodies, .. } => bodies.iter().any(has_attachment),
        BodyStructure::Basic { common, .. } | BodyStructure::Text { common, .. } | BodyStructure::Message { common, .. } => {
            common.disposition.as_ref().is_some_and(|d| d.ty.eq_ignore_ascii_case("attachment"))
        }
    }
}

/// `imap-proto` returns the inside of a quoted string with its backslashes. A slice of `frame` right after a quotation mark is
/// such a string; a literal follows a line end instead.
fn unquote<'a>(frame: &[u8], value: &'a [u8]) -> Cow<'a, [u8]> {
    let offset = (value.as_ptr() as usize).wrapping_sub(frame.as_ptr() as usize);
    let quoted = offset > 0 && offset < frame.len() && frame[offset - 1] == b'"';
    if !quoted || !value.contains(&b'\\') {
        return Cow::Borrowed(value);
    }
    let mut out = Vec::with_capacity(value.len());
    let mut bytes = value.iter();
    while let Some(byte) = bytes.next() {
        out.extend(if *byte == b'\\' { bytes.next() } else { Some(byte) });
    }
    Cow::Owned(out)
}

const NO_DATE: &[u8] = b"INTERNALDATE NIL";

/// The deepest level of parentheses and the positions of [`NO_DATE`], both outside quoted strings and literals: the content of
/// a message is never touched.
fn survey(frame: &[u8]) -> (usize, Vec<usize>) {
    let (mut depth, mut deepest, mut index, mut dates) = (0usize, 0, 0, vec![]);
    while index < frame.len() {
        match frame[index] {
            b'"' => {
                index += 1;
                while index < frame.len() && frame[index] != b'"' {
                    index += if frame[index] == b'\\' { 2 } else { 1 };
                }
            }
            b'{' => {
                let line = &frame[index..];
                if let Some(end) = line.iter().position(|b| *b == b'\n')
                    && let Some(length) = literal_length(&line[..end])
                {
                    index = index.saturating_add(end).saturating_add(length);
                }
            }
            b'(' => {
                depth += 1;
                deepest = deepest.max(depth);
            }
            b')' => depth = depth.saturating_sub(1),
            b'I' | b'i' if frame[index..].get(..NO_DATE.len()).is_some_and(|t| t.eq_ignore_ascii_case(NO_DATE)) => {
                dates.push(index)
            }
            _ => {}
        }
        index = index.saturating_add(1);
    }
    (deepest, dates)
}

/// The size of the literal announced at the end of a line (without LF): `{12}`.
pub fn literal_length(line: &[u8]) -> Option<usize> {
    let line = line.strip_suffix(b"\r").unwrap_or(line).strip_suffix(b"}")?;
    let line = line.strip_suffix(b"+").unwrap_or(line);
    let open = line.iter().rposition(|b| *b == b'{')?;
    let digits = &line[open + 1..];
    (!digits.is_empty() && digits.iter().all(u8::is_ascii_digit))
        .then(|| std::str::from_utf8(digits).ok()?.parse().ok())
        .flatten()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn data(text: &str) -> Data {
        parse_data(&mut text.as_bytes().to_vec())
    }
    fn fetch(text: &str) -> Fetched {
        match data(text) {
            Data::Fetch(Some(fetched)) => fetched,
            _ => panic!("no FETCH: {text}"),
        }
    }

    #[test]
    fn quoted_strings_and_literals_are_read_exactly() {
        let f = fetch(concat!(
            "* 1 FETCH (UID 7 ENVELOPE (NIL \"a \\\"b\\\" \\\\ c\" ((\"X \\\\ Y\" NIL \"me\" \"example.com\")) NIL NIL ",
            "((NIL NIL \"team\" NIL)(NIL NIL {1}\r\na \"example.com\")(NIL NIL NIL NIL)) NIL NIL NIL \"<id@x>\"))\r\n"
        ));
        let envelope = f.envelope.unwrap();
        assert_eq!(envelope.subject, "a \"b\" \\ c");
        assert_eq!(envelope.from.unwrap().display_name.as_deref(), Some("X \\ Y"));
        assert_eq!(envelope.to.iter().map(|a| a.address.as_str()).collect::<Vec<_>>(), ["a@example.com"]);
        assert_eq!(envelope.message_id.as_deref(), Some("id@x"));
        let f = fetch("* 1 FETCH (UID 7 BODY[] {5}\r\na\\\"b( FLAGS (\\Seen))\r\n");
        assert_eq!(f.body.as_deref(), Some(&b"a\\\"b("[..]));
        assert_eq!(f.flags, Some((true, false)));
    }

    #[test]
    fn hostile_input_neither_panics_nor_recurses() {
        let f = fetch("* 1 FETCH (UID 7 INTERNALDATE NIL RFC822.SIZE 5)\r\n");
        assert_eq!((f.internal_date, f.size), (None, Some(5)));
        let deep = format!("* 1 FETCH (UID 7 BODYSTRUCTURE {}{})\r\n", "(".repeat(100_000), ")".repeat(100_000));
        assert!(matches!(data(&deep), Data::Unreadable("FETCH")));
        assert!(matches!(data("* 1 FETCH (UID x)\r\n"), Data::Unreadable("FETCH")));
        assert!(matches!(data("* SEARCH 1 x\r\n"), Data::Unreadable("SEARCH")));
        assert!(matches!(data("* 2 FETCH (FLAGS ())\r\n"), Data::Fetch(None)));
        assert!(matches!(data("*\r\n"), Data::Other));
        assert_eq!(survey(b"(\"((\" {2}\r\n(( )").0, 1);
        let f = fetch("* 1 FETCH (UID 7 BODY[] {16}\r\nINTERNALDATE NIL INTERNALDATE NIL)\r\n");
        assert_eq!(f.body.as_deref(), Some(&b"INTERNALDATE NIL"[..]));
    }

    #[test]
    fn lists_searches_and_codes() {
        let list = |text: &str| match data(text) {
            Data::List(folder) => folder,
            _ => panic!("no LIST: {text}"),
        };
        assert_eq!(list("* LIST (\\HasNoChildren) \".\" Inbox\r\n").id, "Inbox");
        assert_eq!(list("* LIST () \".\" \"iNbox\"\r\n").id, "iNbox");
        let folder = list("* LIST (\\Trash) \"\\\\\" \"INBOX\\\\Ko&AWE-\"\r\n");
        assert_eq!((folder.id.as_str(), folder.wire.as_str(), folder.delimiter), ("INBOX\\Koš", "INBOX\\Ko&AWE-", Some('\\')));
        assert_eq!(folder.special, [FolderRole::Trash]);
        assert!(!list("* LIST (\\Noselect) NIL a\r\n").selectable);
        assert!(matches!(data("* SEARCH 1 2 (MODSEQ 5)\r\n"), Data::Search(uids) if uids == [1, 2]));
        assert!(matches!(data("* SEARCH\r\n"), Data::Search(uids) if uids.is_empty()));
        assert!(
            matches!(data("* VANISHED (EARLIER) 5:3,9\r\n"), Data::Vanished { earlier: true, uids } if uids == [3..=5, 9..=9])
        );
        assert!(matches!(data("* NAMESPACE ((\"INBOX.\" \".\")) NIL NIL\r\n"), Data::Namespace(p) if p == "INBOX."));

        let code = |text: &str| copied_uids(&parse_status(text.as_bytes()).unwrap());
        let copied = CopiedUids { validity: 5, source: vec![1..=2, 7..=7], target: std::iter::once(11..=13).collect() };
        assert_eq!(code("OK [COPYUID 5 1:2,7 11:13] done"), Some(Ok(copied)));
        assert_eq!(code("OK [COPYUID 5 1:3 11] done"), Some(Err(())));
        assert_eq!(code("OK [COPYUID nonsense] done"), Some(Err(())));
        assert_eq!(code("OK done"), None);
        assert_eq!(literal_length(b"x {12}\r"), Some(12));
        assert_eq!(literal_length(b"x {12} \r"), None);
    }
}
