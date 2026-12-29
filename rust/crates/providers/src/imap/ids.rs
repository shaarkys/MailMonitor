//! Persisted identifiers. Their text form is the one of the .NET application, so existing databases stay valid.
use super::roles::is_usable_name;

/// `{folder}\n{uidvalidity}\n{uid}` (provider-contract.md section 3). A folder name cannot contain LF, and parsing starts at the
/// end, so a hostile name cannot move the numbers.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImapMessageId {
    pub folder: String,
    pub validity: u32,
    pub uid: u32,
}

const MAX_LENGTH: usize = 4096;

impl ImapMessageId {
    pub fn format(folder: &str, validity: u32, uid: u32) -> String {
        format!("{folder}\n{validity}\n{uid}")
    }

    pub fn parse(value: &str) -> Option<Self> {
        if value.encode_utf16().count() > MAX_LENGTH {
            return None;
        }
        let (rest, uid) = value.rsplit_once('\n')?;
        let (folder, validity) = rest.rsplit_once('\n')?;
        let (validity, uid) = (number(validity)?, number(uid)?);
        (validity != 0 && uid != 0 && is_usable_name(folder)).then(|| Self { folder: folder.to_owned(), validity, uid })
    }
}

/// `{uidvalidity}:{highestmodseq}:{uidnext}` (provider-contract.md section 4.6); without CONDSTORE the middle is 0.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ImapCursor {
    pub validity: u32,
    pub mod_seq: u64,
    pub uid_next: u32,
}

impl ImapCursor {
    pub fn format(&self) -> String {
        format!("{}:{}:{}", self.validity, self.mod_seq, self.uid_next)
    }

    pub fn parse(value: &str) -> Option<Self> {
        let mut parts = value.split(':');
        let cursor = Self { validity: number(parts.next()?)?, mod_seq: number(parts.next()?)?, uid_next: number(parts.next()?)? };
        (parts.next().is_none() && value.len() <= 64 && cursor.validity != 0 && cursor.uid_next != 0).then_some(cursor)
    }
}

/// Decimal digits only; `str::parse` alone would accept a sign.
fn number<T: std::str::FromStr>(text: &str) -> Option<T> {
    text.bytes().all(|b| b.is_ascii_digit()).then(|| text.parse().ok()).flatten()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn identifiers_round_trip_and_reject_garbage() {
        let text = "Práce/2026\n1000\n42";
        let id = ImapMessageId::parse(text).unwrap();
        assert_eq!((id.folder.as_str(), id.validity, id.uid), ("Práce/2026", 1000, 42));
        assert_eq!(ImapMessageId::format(&id.folder, id.validity, id.uid), text);
        for bad in [
            "",
            "INBOX",
            "INBOX\n1",
            "\n1\n2",
            "INBOX\n0\n1",
            "INBOX\n1\n0",
            "INBOX\n+1\n2",
            "INBOX\n1\n4294967296",
            "a\nb\n1\n2",
        ] {
            assert_eq!(ImapMessageId::parse(bad), None, "{bad:?}");
        }
    }

    #[test]
    fn cursors_round_trip_and_reject_garbage() {
        let cursor = ImapCursor::parse("1000:18446744073709551615:43").unwrap();
        assert_eq!(cursor, ImapCursor { validity: 1000, mod_seq: u64::MAX, uid_next: 43 });
        assert_eq!(cursor.format(), "1000:18446744073709551615:43");
        for bad in ["", "1:2", "1:2:3:4", "0:1:2", "1:1:0", "a:b:c", "-1:2:3", "1::3"] {
            assert_eq!(ImapCursor::parse(bad), None, "{bad:?}");
        }
    }
}
