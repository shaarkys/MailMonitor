//! Pure tray presentation: which number the icon shows and the tooltip text.
use mailmonitor_core::configuration::TrayCountMode;
use mailmonitor_security::text::{clean_single_line, truncate_utf16, utf16_len};

/// What the number badge counts (it decides the badge colour).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum TrayBadgeKind {
    #[default]
    None,
    /// Red.
    New,
    /// Orange.
    Unread,
}

/// The number badge: 1 to 99, "99+" above; none for zero. Images below [`TrayBadge::FULL_TEXT_MIN_PIXEL_SIZE`] (the 100 %
/// and 125 % DPI tray sizes) show 1 to 9 and "9+" above, because more digits are not legible there. The tooltip always has
/// the exact numbers.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct TrayBadge {
    pub count: usize,
    pub kind: TrayBadgeKind,
}

impl TrayBadge {
    pub const MAX_SHOWN_COUNT: usize = 99;
    pub const MAX_COMPACT_COUNT: usize = 9;
    pub const FULL_TEXT_MIN_PIXEL_SIZE: u32 = 24;
    pub const NONE: Self = Self { count: 0, kind: TrayBadgeKind::None };

    pub const fn new(count: usize, kind: TrayBadgeKind) -> Self {
        Self { count, kind }
    }

    pub fn is_visible(&self) -> bool {
        self.kind != TrayBadgeKind::None && self.count > 0
    }

    /// The text drawn on an icon image of `pixel_size` pixels; empty when invisible.
    pub fn text_for(&self, pixel_size: u32) -> String {
        if !self.is_visible() {
            return String::new();
        }
        let max = if pixel_size < Self::FULL_TEXT_MIN_PIXEL_SIZE { Self::MAX_COMPACT_COUNT } else { Self::MAX_SHOWN_COUNT };
        if self.count > max { format!("{max}+") } else { self.count.to_string() }
    }

    pub fn for_mode(mode: TrayCountMode, total_new: usize, total_unread: usize) -> Self {
        let new = Self::new(total_new, TrayBadgeKind::New);
        let unread = Self::new(total_unread, TrayBadgeKind::Unread);
        let badge = match mode {
            TrayCountMode::None => Self::NONE,
            TrayCountMode::New => new,
            TrayCountMode::Unread => unread,
            TrayCountMode::NewAndUnread if total_new > 0 => new,
            TrayCountMode::NewAndUnread => unread,
        };
        if badge.is_visible() { badge } else { Self::NONE }
    }
}

/// Counts of one account in the tooltip.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AccountMailCount {
    pub name: String,
    pub new: usize,
    pub unread: usize,
}

/// The localized parts of the tooltip.
pub trait TrayTexts {
    /// "3 new" with the plural form of the language.
    fn new_messages(&self, count: usize) -> String;
    /// "3 unread" with the plural form of the language.
    fn unread_messages(&self, count: usize) -> String;
    /// "Monitoring paused".
    fn paused(&self) -> String;
}

/// Everything the tray icon shows.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct TrayState {
    pub badge: TrayBadge,
    pub paused: bool,
    pub tool_tip: String,
}

/// What decides how the icon looks; the image is drawn again only when it changes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TrayIconKey {
    pub text: String,
    pub kind: TrayBadgeKind,
    pub paused: bool,
    pub pixel_size: u32,
}

impl TrayState {
    pub fn compute(
        product_name: &str,
        mode: TrayCountMode,
        accounts: &[AccountMailCount],
        total_new: usize,
        total_unread: usize,
        paused: bool,
        texts: &dyn TrayTexts,
    ) -> Self {
        Self {
            badge: TrayBadge::for_mode(mode, total_new, total_unread),
            paused,
            tool_tip: tool_tip(product_name, total_new, total_unread, accounts, paused, texts),
        }
    }

    pub fn icon_key(&self, pixel_size: u32) -> TrayIconKey {
        TrayIconKey { text: self.badge.text_for(pixel_size), kind: self.badge.kind, paused: self.paused, pixel_size }
    }
}

/// UTF-16 units; the Windows notification area holds 127 and the terminating zero.
pub const MAX_TOOL_TIP_LENGTH: usize = 127;
pub const MAX_ACCOUNT_LINES: usize = 5;
const MAX_ACCOUNT_NAME_LENGTH: usize = 24;
pub(crate) const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// "Product: N new, M unread" (– paused), then up to [`MAX_ACCOUNT_LINES`] accounts with new or unread mail as
/// "Account: N new / M unread" (a zero part left out), accounts with new mail first. Lines that would exceed
/// [`MAX_TOOL_TIP_LENGTH`] are left out.
pub fn tool_tip(
    product_name: &str,
    total_new: usize,
    total_unread: usize,
    accounts: &[AccountMailCount],
    paused: bool,
    texts: &dyn TrayTexts,
) -> String {
    let mut first = format!("{product_name}: {}, {}", texts.new_messages(total_new), texts.unread_messages(total_unread));
    if paused {
        first = format!("{first} – {}", texts.paused());
    }
    let mut text = truncate(&first, MAX_TOOL_TIP_LENGTH);
    let mut shown = 0;
    // Accounts with new mail come first (otherwise in the given order), so the length limit drops the less useful lines.
    let (with_new, others): (Vec<_>, Vec<_>) = accounts.iter().partition(|a| a.new > 0);
    for account in with_new.into_iter().chain(others).filter(|a| a.new > 0 || a.unread > 0) {
        if shown == MAX_ACCOUNT_LINES {
            break;
        }
        let name = truncate(&clean_single_line(&account.name, 100), MAX_ACCOUNT_NAME_LENGTH);
        let counts: Vec<String> = [
            (account.new > 0).then(|| texts.new_messages(account.new)),
            (account.unread > 0).then(|| texts.unread_messages(account.unread)),
        ]
        .into_iter()
        .flatten()
        .collect();
        let line = format!("{NEW_LINE}{name}: {}", counts.join(" / "));
        if utf16_len(&text) + utf16_len(&line) > MAX_TOOL_TIP_LENGTH {
            continue; // a shorter line of a later account may still fit
        }
        text.push_str(&line);
        shown += 1;
    }
    text
}

/// At most `max` UTF-16 units, the last one an ellipsis when something was cut.
fn truncate(text: &str, max: usize) -> String {
    if utf16_len(text) <= max { text.to_owned() } else { format!("{}…", truncate_utf16(text, max - 1)) }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct English;
    impl TrayTexts for English {
        fn new_messages(&self, count: usize) -> String {
            format!("{count} new")
        }
        fn unread_messages(&self, count: usize) -> String {
            format!("{count} unread")
        }
        fn paused(&self) -> String {
            "Monitoring paused".into()
        }
    }

    struct Czech;
    impl Czech {
        fn form(count: usize, forms: [&str; 3]) -> String {
            let form = match count {
                1 => forms[0],
                2..=4 => forms[1],
                _ => forms[2],
            };
            format!("{count} {form}")
        }
    }
    impl TrayTexts for Czech {
        fn new_messages(&self, count: usize) -> String {
            Self::form(count, ["nová", "nové", "nových"])
        }
        fn unread_messages(&self, count: usize) -> String {
            Self::form(count, ["nepřečtená", "nepřečtené", "nepřečtených"])
        }
        fn paused(&self) -> String {
            "Kontrola pozastavena".into()
        }
    }

    fn account(name: &str, new: usize, unread: usize) -> AccountMailCount {
        AccountMailCount { name: name.into(), new, unread }
    }

    #[test]
    fn badge_follows_the_count_mode() {
        use TrayBadgeKind::{New, None, Unread};
        for (mode, total_new, total_unread, count, kind) in [
            (TrayCountMode::None, 3, 7, 0, None),
            (TrayCountMode::New, 3, 7, 3, New),
            (TrayCountMode::New, 0, 7, 0, None),
            (TrayCountMode::Unread, 3, 7, 7, Unread),
            (TrayCountMode::Unread, 3, 0, 0, None),
            (TrayCountMode::NewAndUnread, 3, 7, 3, New),
            (TrayCountMode::NewAndUnread, 0, 7, 7, Unread),
            (TrayCountMode::NewAndUnread, 0, 0, 0, None),
        ] {
            let badge = TrayBadge::for_mode(mode, total_new, total_unread);
            assert_eq!(kind != None, badge.is_visible());
            assert_eq!(TrayBadge::new(count, kind), badge);
        }
    }

    #[test]
    fn badge_text_is_capped() {
        for (count, expected) in [(1, "1"), (99, "99"), (100, "99+"), (12345, "99+")] {
            assert_eq!(expected, TrayBadge::new(count, TrayBadgeKind::New).text_for(TrayBadge::FULL_TEXT_MIN_PIXEL_SIZE));
        }
    }

    #[test]
    fn small_icon_images_show_at_most_one_digit() {
        for (pixel_size, count, expected) in
            [(16, 7, "7"), (16, 9, "9"), (16, 42, "9+"), (20, 150, "9+"), (24, 42, "42"), (32, 150, "99+")]
        {
            assert_eq!(expected, TrayBadge::new(count, TrayBadgeKind::Unread).text_for(pixel_size));
        }
    }

    #[test]
    fn invisible_badge_has_no_text() {
        assert_eq!("", TrayBadge::NONE.text_for(24));
        assert_eq!("", TrayBadge::new(0, TrayBadgeKind::Unread).text_for(24));
        assert_eq!("", TrayBadge::NONE.text_for(16));
    }

    #[test]
    fn the_icon_changes_only_with_the_shown_number_colour_paused_state_or_size() {
        let state = |new, mode, paused| TrayState::compute("M", mode, &[], new, new, paused, &English);
        let base = state(100, TrayCountMode::New, false);
        let more = state(150, TrayCountMode::New, false);
        assert_ne!(base.tool_tip, more.tool_tip);
        assert_eq!(base.icon_key(32), more.icon_key(32));
        assert_ne!(base.icon_key(32), state(42, TrayCountMode::New, false).icon_key(32));
        assert_eq!(base.icon_key(16), state(42, TrayCountMode::New, false).icon_key(16));
        assert_ne!(base.icon_key(32), state(100, TrayCountMode::Unread, false).icon_key(32));
        assert_ne!(base.icon_key(32), state(100, TrayCountMode::New, true).icon_key(32));
        assert_ne!(base.icon_key(24), base.icon_key(32));
    }

    #[test]
    fn tooltip_lists_totals_and_accounts_with_mail() {
        let accounts = [account("Work", 2, 3), account("Empty", 0, 0), account("Home", 0, 2)];
        assert_eq!(
            ["MailMonitor: 2 new, 5 unread", "Work: 2 new / 3 unread", "Home: 2 unread"].join(NEW_LINE),
            tool_tip("MailMonitor", 2, 5, &accounts, false, &English)
        );
    }

    #[test]
    fn accounts_with_new_mail_are_listed_first_when_the_space_is_short() {
        let accounts = [
            account("Personal mailbox", 0, 11),
            account("Work mailbox", 0, 18),
            account("Shared archive mailbox", 0, 4),
            account("Large", 2, 170),
        ];
        let text = tool_tip("MailMonitor", 2, 203, &accounts, true, &English);
        assert_eq!("Large: 2 new / 170 unread", text.split(NEW_LINE).nth(1).unwrap());
        assert!(utf16_len(&text) <= MAX_TOOL_TIP_LENGTH);
    }

    #[test]
    fn tooltip_says_paused() {
        assert_eq!("MailMonitor: 0 new, 0 unread – Monitoring paused", tool_tip("MailMonitor", 0, 0, &[], true, &English));
    }

    #[test]
    fn tooltip_uses_the_plural_forms_of_the_language() {
        for (count, new, unread) in
            [(1, "1 nová", "1 nepřečtená"), (3, "3 nové", "3 nepřečtené"), (5, "5 nových", "5 nepřečtených")]
        {
            assert_eq!(format!("MailMonitor: {new}, {unread}"), tool_tip("MailMonitor", count, count, &[], false, &Czech));
        }
    }

    #[test]
    fn czech_tooltip_fits_four_typical_accounts() {
        let accounts = [account("Seznam", 0, 5), account("Gmail", 3, 7), account("Práce", 0, 0), account("Domů POP3", 0, 2)];
        let text = tool_tip("MailMonitor", 3, 14, &accounts, false, &Czech);
        assert!(utf16_len(&text) <= MAX_TOOL_TIP_LENGTH);
        assert_eq!(
            vec![
                "MailMonitor: 3 nové, 14 nepřečtených",
                "Gmail: 3 nové / 7 nepřečtených",
                "Seznam: 5 nepřečtených",
                "Domů POP3: 2 nepřečtené"
            ],
            text.split(NEW_LINE).collect::<Vec<_>>()
        );
    }

    #[test]
    fn tooltip_stays_within_the_windows_limit_and_shows_at_most_five_accounts() {
        let accounts: Vec<_> =
            (1..=8).map(|i| account(&format!("A very long account name number {i} that goes on"), 1000 + i, 20000 + i)).collect();
        let text = tool_tip("MailMonitor", 99999, 999999, &accounts, true, &English);
        assert!(utf16_len(&text) <= MAX_TOOL_TIP_LENGTH);
        assert!(text.starts_with("MailMonitor: 99999 new"));
        let lines: Vec<_> = text.split(NEW_LINE).collect();
        assert!((1..=1 + MAX_ACCOUNT_LINES).contains(&lines.len()));
        assert!(lines[1..].iter().all(|l| l.contains('…')));

        // Short lines: never more than five accounts, and whole lines only (no line is cut in the middle).
        let many: Vec<_> = (1..=8).map(|i| account(&format!("A{i}"), 1, 1)).collect();
        let short = tool_tip("M", 8, 8, &many, false, &English);
        let lines: Vec<_> = short.split(NEW_LINE).collect();
        assert!(utf16_len(&short) <= MAX_TOOL_TIP_LENGTH);
        assert!((5..=1 + MAX_ACCOUNT_LINES).contains(&lines.len()));
        for line in &lines[1..] {
            assert_eq!(format!("{}: 1 new / 1 unread", line.split(':').next().unwrap()), *line);
        }
    }

    #[test]
    fn tooltip_removes_control_characters_from_account_names() {
        let text = tool_tip("MailMonitor", 1, 1, &[account("Evil\nname\u{202E}", 1, 1)], false, &English);
        assert_eq!(2, text.split(NEW_LINE).count());
        assert!(!text.contains('\u{202E}'));
    }

    #[test]
    fn truncation_counts_utf16_units_and_never_splits_a_character() {
        assert_eq!("ab", truncate("ab", 2));
        assert_eq!("a…", truncate("a😀b", 3));
        assert_eq!("😀…", truncate("😀😀", 3));
    }
}
