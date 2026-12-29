//! Folder names and roles (imap-pop3.md section 5.7, capabilities.md section 2).
//!
//! A role comes from the RFC 6154 attributes of the folder list, else from the separate special-use list, else from the name,
//! including common Czech names. Folders with control characters in the name are ignored.
use mailmonitor_core::messages::{FolderKind, FolderRole, MailFolder};
use mailmonitor_security::text::clean_single_line;

const NAMES: [(FolderRole, &[&str]); 5] = [
    (
        FolderRole::Trash,
        &[
            "Trash",
            "Deleted Items",
            "Deleted Messages",
            "Deleted",
            "Bin",
            "Koš",
            "Odstraněná pošta",
            "Smazané",
            "[Gmail]/Trash",
            "[Gmail]/Bin",
        ],
    ),
    (FolderRole::Junk, &["Junk", "Junk E-mail", "Junk Email", "Spam", "Bulk Mail", "Nevyžádaná pošta", "[Gmail]/Spam"]),
    (FolderRole::Archive, &["Archive", "Archives", "Archiv"]),
    (FolderRole::Sent, &["Sent", "Sent Items", "Sent Messages", "Sent Mail", "Odeslaná pošta", "Odeslané", "[Gmail]/Sent Mail"]),
    (FolderRole::Drafts, &["Drafts", "Koncepty", "Rozepsané", "[Gmail]/Drafts"]),
];
const SPECIAL: [FolderRole; 6] =
    [FolderRole::Trash, FolderRole::Junk, FolderRole::Archive, FolderRole::Sent, FolderRole::Drafts, FolderRole::All];

/// One line of a folder list.
#[derive(Clone, Debug, Default)]
pub struct Folder {
    /// The decoded name; it is part of the message identifiers.
    pub id: String,
    /// The name as the server wrote it.
    pub wire: String,
    pub delimiter: Option<char>,
    pub selectable: bool,
    pub special: Vec<FolderRole>,
}

impl Folder {
    fn split(&self) -> (Option<&str>, &str) {
        match self.delimiter.and_then(|d| self.id.rsplit_once(d)) {
            Some((parent, name)) if !name.is_empty() => (Some(parent).filter(|p| !p.is_empty()), name),
            _ => (None, &self.id),
        }
    }

    /// The full name, or the last part of a folder directly below the inbox.
    fn has_name(&self, name: &str, inbox: &str) -> bool {
        let (parent, last) = self.split();
        same(&self.id, name) || (parent.is_some_and(|p| same(p, inbox)) && same(last, name))
    }
}

fn same(a: &str, b: &str) -> bool {
    a.to_lowercase() == b.to_lowercase()
}

/// Which folder has which role; the inbox is always present.
#[derive(Clone, Debug, Default)]
pub struct Roles(Vec<(FolderRole, String)>);

impl Roles {
    /// `marked` are the folders of the separate special-use list.
    pub fn resolve(inbox: &str, folders: &[Folder], marked: &[Folder]) -> Self {
        let mut roles = Self(vec![(FolderRole::Inbox, inbox.to_owned())]);
        for list in [folders, marked] {
            for role in SPECIAL {
                if let Some(folder) = list.iter().find(|f| f.selectable && f.special.contains(&role)) {
                    roles.add(role, &folder.id);
                }
            }
        }
        for (role, names) in NAMES {
            let by_name = |name: &&str| folders.iter().find(|f| f.selectable && f.has_name(name, inbox));
            if let Some(folder) = names.iter().find_map(by_name) {
                roles.add(role, &folder.id);
            }
        }
        roles
    }

    fn add(&mut self, role: FolderRole, folder: &str) {
        if self.get(role).is_none() {
            self.0.push((role, folder.to_owned()));
        }
    }

    pub fn get(&self, role: FolderRole) -> Option<&str> {
        self.0.iter().find(|(r, _)| *r == role).map(|(_, f)| f.as_str())
    }

    pub fn names(&self) -> Vec<FolderRole> {
        self.0.iter().map(|(r, _)| *r).collect()
    }

    pub fn to_mail_folder(&self, folder: &Folder) -> MailFolder {
        let role = self.0.iter().find(|(_, f)| *f == folder.id).map_or(FolderRole::None, |(r, _)| *r);
        let (parent, name) = folder.split();
        let shown = clean_single_line(if role == FolderRole::Inbox { &folder.id } else { name }, 256);
        let inbox = self.get(FolderRole::Inbox).unwrap_or("INBOX");
        // A second Trash, Junk, Sent or Drafts folder next to the server's own.
        let by_name = || {
            let named = |(role, names): &&(FolderRole, &[&str])| {
                *role != FolderRole::Archive && names.iter().any(|n| folder.has_name(n, inbox))
            };
            NAMES.iter().find(named).map_or(FolderRole::None, |(role, _)| *role)
        };
        MailFolder {
            id: folder.id.clone(),
            display_name: if shown.is_empty() { "?".to_owned() } else { shown },
            role,
            kind: FolderKind::Folder,
            parent_id: parent.map(str::to_owned),
            unread_count: None,
            total_count: None,
            name_role: if role == FolderRole::None { by_name() } else { FolderRole::None },
        }
    }
}

/// Control characters include LF, the separator of the message identifiers.
pub fn is_usable_name(name: &str) -> bool {
    !name.is_empty() && name.encode_utf16().count() <= 1024 && !name.chars().any(|c| c.is_control())
}

/// Modified UTF-7 (RFC 3501 section 5.1.3). Text that is not valid stays as it is. `mail-parser` and `imap-proto` do not offer
/// this conversion.
pub fn decode_name(wire: &str) -> String {
    fn decode(wire: &str) -> Option<String> {
        let mut out = String::with_capacity(wire.len());
        let mut rest = wire;
        while let Some((plain, tail)) = rest.split_once('&') {
            out.push_str(plain);
            let (encoded, tail) = tail.split_once('-')?;
            rest = tail;
            if encoded.is_empty() {
                out.push('&');
                continue;
            }
            let (mut bits, mut count, mut units) = (0u32, 0, vec![]);
            for byte in encoded.bytes() {
                let value = ALPHABET.iter().position(|b| *b == byte)? as u32;
                bits = bits << 6 | value;
                count += 6;
                if count >= 16 {
                    count -= 16;
                    units.push((bits >> count) as u16);
                    bits &= (1 << count) - 1;
                }
            }
            if count >= 6 || bits != 0 {
                return None;
            }
            out.push_str(&String::from_utf16(&units).ok()?);
        }
        out.push_str(rest);
        Some(out)
    }
    decode(wire).unwrap_or_else(|| wire.to_owned())
}

pub fn encode_name(name: &str) -> String {
    fn flush(units: &mut Vec<u16>, out: &mut String) {
        if units.is_empty() {
            return;
        }
        out.push('&');
        let (mut bits, mut count) = (0u32, 0);
        for unit in units.drain(..) {
            bits = bits << 16 | u32::from(unit);
            count += 16;
            while count >= 6 {
                count -= 6;
                out.push(char::from(ALPHABET[(bits >> count) as usize & 63]));
                bits &= (1 << count) - 1;
            }
        }
        if count > 0 {
            out.push(char::from(ALPHABET[(bits << (6 - count)) as usize & 63]));
        }
        out.push('-');
    }
    let (mut out, mut units) = (String::with_capacity(name.len()), vec![]);
    for c in name.chars() {
        if (' '..='~').contains(&c) {
            flush(&mut units, &mut out);
            out.push(c);
            if c == '&' {
                out.push('-');
            }
        } else {
            units.extend_from_slice(c.encode_utf16(&mut [0; 2]));
        }
    }
    flush(&mut units, &mut out);
    out
}

const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+,";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_converted() {
        for (wire, name) in [
            ("INBOX", "INBOX"),
            ("Ko&AWE-", "Koš"),
            ("A &- B", "A & B"),
            ("~peter/mail/&U,BTFw-/&ZeVnLIqe-", "~peter/mail/台北/日本語"),
        ] {
            assert_eq!(decode_name(wire), name);
            assert_eq!(encode_name(name), wire);
        }
        assert_eq!(decode_name(&encode_name("x😀y")), "x😀y");
        for invalid in ["a&b", "&A-", "&AWEé-", "&2AA-"] {
            assert_eq!(decode_name(invalid), invalid);
        }
    }

    fn folder(id: &str, delimiter: char, special: &[FolderRole]) -> Folder {
        Folder { id: id.into(), wire: id.into(), delimiter: Some(delimiter), selectable: true, special: special.to_vec() }
    }

    #[test]
    fn attributes_win_over_names_and_a_second_folder_gets_a_name_role() {
        let folders = [
            folder("INBOX", '.', &[]),
            folder("INBOX.Trash", '.', &[]),
            folder("INBOX.Koš", '.', &[FolderRole::Trash]),
            folder("INBOX.spam", '.', &[]),
            folder("Work.Sent", '.', &[]),
        ];
        let roles = Roles::resolve("INBOX", &folders, &[]);
        assert_eq!(roles.get(FolderRole::Trash), Some("INBOX.Koš"));
        assert_eq!(roles.get(FolderRole::Junk), Some("INBOX.spam"));
        assert_eq!(roles.get(FolderRole::Sent), None);
        let shown = roles.to_mail_folder(&folders[1]);
        assert_eq!((shown.role, shown.name_role), (FolderRole::None, FolderRole::Trash));
        assert_eq!((shown.display_name.as_str(), shown.parent_id.as_deref()), ("Trash", Some("INBOX")));
        assert!(!is_usable_name("a\nb") && !is_usable_name("") && is_usable_name("Koš"));
    }
}
