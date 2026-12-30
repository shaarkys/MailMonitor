//! The edited settings: what the controls show, validation, and what is written into the current configuration.

use crate::{
    account_form::sound_options,
    strings::{Language, count, tr, trf},
    ui::{SettingsFields, SettingsView},
};
use chrono::{NaiveTime, Timelike};
use mailmonitor_core::{
    configuration::{
        AppConfiguration, DeleteMode, GITHUB_RELEASES_SOURCE, GeneralSettings, MarkReadOnViewMode, MessageListAccountColorStyle,
        MessageOpenMode, NavigationLayout, NotificationPopupMode, ThemePreference, TrayCountMode, UpdateSettings, sounds,
    },
    platform::{AutoStartState, AutoStartStatus},
};
use mailmonitor_platform::external_launcher::is_program;
use std::path::Path;

const MAX_CONCURRENT_SYNCS: i32 = 16;
const MAX_RETENTION_DAYS: i32 = 3650;

// The options in the order of the boxes; the first one stands for unknown stored values.
/// The language of Windows first, then English and the others by their own names.
const LANGUAGES: [Option<Language>; 10] = [
    None,
    Some(Language::English),
    Some(Language::Czech),
    Some(Language::German),
    Some(Language::Spanish),
    Some(Language::French),
    Some(Language::Italian),
    Some(Language::Dutch),
    Some(Language::Polish),
    Some(Language::Russian),
];
const THEMES: [ThemePreference; 3] = [ThemePreference::System, ThemePreference::Light, ThemePreference::Dark];
const COLOR_STYLES: [MessageListAccountColorStyle; 4] = [
    MessageListAccountColorStyle::Stripe,
    MessageListAccountColorStyle::RowTint,
    MessageListAccountColorStyle::LeftBorder,
    MessageListAccountColorStyle::None,
];
const LAYOUTS: [NavigationLayout; 2] = [NavigationLayout::SidePanel, NavigationLayout::Tabs];
const OPEN_MODES: [MessageOpenMode; 3] =
    [MessageOpenMode::DoubleClickOpensWindow, MessageOpenMode::SingleClickOpensWindow, MessageOpenMode::PreviewPaneOnly];
const MARK_READ: [MarkReadOnViewMode; 3] =
    [MarkReadOnViewMode::PreviewAndWindow, MarkReadOnViewMode::MessageWindow, MarkReadOnViewMode::Never];
const DELETE_MODES: [DeleteMode; 2] = [DeleteMode::Immediate, DeleteMode::MarkForDeletion];
const POPUPS: [NotificationPopupMode; 3] =
    [NotificationPopupMode::Desktop, NotificationPopupMode::InWindow, NotificationPopupMode::None];
const TRAY_COUNTS: [TrayCountMode; 4] =
    [TrayCountMode::New, TrayCountMode::Unread, TrayCountMode::NewAndUnread, TrayCountMode::None];

/// Texts of the boxes that never change while the window is open.
pub struct OptionTexts {
    pub languages: [&'static str; 10],
    pub themes: [&'static str; 3],
    pub color_styles: [&'static str; 4],
    pub layouts: [&'static str; 2],
    pub open_modes: [&'static str; 3],
    pub mark_read: [&'static str; 3],
    pub mail_clients: [&'static str; 2],
    pub delete_modes: [&'static str; 2],
    pub popups: [&'static str; 3],
    pub tray_counts: [&'static str; 4],
    pub sounds: Vec<&'static str>,
}

pub fn option_texts() -> OptionTexts {
    OptionTexts {
        languages: LANGUAGES.map(|l| l.map_or_else(|| tr("Settings_Language_System"), Language::name)),
        themes: [tr("Settings_Theme_System"), tr("Settings_Theme_Light"), tr("Settings_Theme_Dark")],
        color_styles: [
            tr("Settings_AccountColorStyle_Stripe"),
            tr("Settings_AccountColorStyle_RowTint"),
            tr("Settings_AccountColorStyle_LeftBorder"),
            tr("Settings_AccountColorStyle_None"),
        ],
        layouts: [tr("Settings_NavigationLayout_SidePanel"), tr("Settings_NavigationLayout_Tabs")],
        open_modes: [
            tr("Settings_OpenMode_DoubleClick"),
            tr("Settings_OpenMode_SingleClick"),
            tr("Settings_OpenMode_PreviewOnly"),
        ],
        mark_read: [
            tr("Settings_MarkReadOnView_PreviewAndWindow"),
            tr("Settings_MarkReadOnView_MessageWindow"),
            tr("Settings_MarkReadOnView_Never"),
        ],
        mail_clients: [tr("Settings_MailClient_Default"), tr("Settings_MailClient_Other")],
        delete_modes: [tr("Settings_DeleteMode_Immediate"), tr("Settings_DeleteMode_Mark")],
        popups: [
            tr("Settings_NotificationPopup_Desktop"),
            tr("Settings_NotificationPopup_InWindow"),
            tr("Settings_NotificationPopup_None"),
        ],
        tray_counts: [
            tr("Settings_TrayCount_New"),
            tr("Settings_TrayCount_Unread"),
            tr("Settings_TrayCount_NewAndUnread"),
            tr("Settings_TrayCount_None"),
        ],
        sounds: sound_names().map(|(_, text)| text).collect(),
    }
}

/// "As in Settings" makes no sense here.
fn sound_names() -> impl Iterator<Item = (&'static str, &'static str)> {
    sound_options().into_iter().filter_map(|(name, text)| Some((name?, text)))
}

fn index<T: PartialEq>(options: &[T], value: &T) -> i32 {
    options.iter().position(|o| o == value).unwrap_or(0) as i32
}

fn at<T: Copy>(options: &[T], index: i32) -> T {
    options.get(index as usize).copied().unwrap_or(options[0])
}

fn time_text(time: Option<NaiveTime>, default: &str) -> String {
    time.map_or_else(|| default.to_owned(), |t| format!("{:02}:{:02}", t.hour(), t.minute()))
}

/// A time of the day such as "22:30", "7.05" or "7".
fn parse_time(text: &str) -> Option<NaiveTime> {
    let (hour, minute) = text.trim().split_once([':', '.']).unwrap_or((text.trim(), "0"));
    let number = |t: &str| t.bytes().all(|b| b.is_ascii_digit()).then(|| t.parse().ok()).flatten();
    NaiveTime::from_hms_opt(number(hour)?, number(minute)?, 0)
}

/// What the program around the window can do.
#[derive(Clone, Copy, Debug)]
pub struct Abilities {
    pub sound: bool,
    pub system_do_not_disturb: bool,
    pub auto_start: bool,
}

#[derive(Clone)]
pub struct SettingsForm {
    pub fields: SettingsFields,
    abilities: Abilities,
    loaded: GeneralSettings,
    loaded_updates: UpdateSettings,
    /// What the controls stood for right after loading.
    baseline: GeneralSettings,
    updates_baseline: UpdateSettings,
    /// Last loaded or saved here or elsewhere. The layout is written only when the user picked another one here, so a stale
    /// value never reverts the choice of the View menu.
    loaded_layout: NavigationLayout,
    popup_seconds: Vec<i32>,
    /// The registration read from the operating system (enabled, minimized); `None` while it is unknown.
    auto_start: Option<(bool, bool)>,
    pub auto_start_note: String,
    /// The user's applied choice until the configuration is saved.
    auto_start_to_store: Option<bool>,
}

impl SettingsForm {
    pub fn new(configuration: &AppConfiguration, abilities: Abilities, auto_start: Result<AutoStartStatus, String>) -> Self {
        let g = &configuration.general;
        let seconds = g.notification_popup_seconds.max(0);
        let mut popup_seconds = vec![5, 10, 20, 30];
        if seconds > 0 && !popup_seconds.contains(&seconds) {
            popup_seconds.push(seconds);
            popup_seconds.sort_unstable();
        }
        popup_seconds.push(0);
        let language = LANGUAGES.iter().position(|l| match (l, &g.language) {
            (Some(l), Some(stored)) => l.code().eq_ignore_ascii_case(stored),
            _ => false,
        });
        let sound = sounds::resolve(g.default_sound_name.as_deref());
        let mail_client = g.mail_client_path.as_deref().unwrap_or_default().trim();
        let fields = SettingsFields {
            language: language.unwrap_or(0) as i32,
            theme: index(&THEMES, &g.theme),
            compact: g.compact_mode,
            color_style: index(&COLOR_STYLES, &g.account_color_style),
            layout: index(&LAYOUTS, &g.navigation_layout),
            open_mode: index(&OPEN_MODES, &g.message_open_mode),
            mark_read: index(&MARK_READ, &g.mark_read_on_view),
            mark_on_server: g.mark_read_on_server_on_view,
            confirm_links: g.confirm_open_links,
            formatted: g.show_formatted_messages,
            remote_pictures: g.load_remote_pictures,
            mail_client: i32::from(!mail_client.is_empty()),
            mail_client_path: mail_client.into(),
            delete_mode: index(&DELETE_MODES, &g.delete_mode),
            confirm_trash: g.confirm_move_to_trash,
            confirm_permanent: g.confirm_permanent_delete,
            auto_start: false,
            auto_start_minimized: true,
            start_minimized: g.start_minimized,
            minimize_to_tray: g.minimize_to_tray,
            close_to_tray: g.close_to_tray,
            notifications: g.notifications_enabled,
            hide_details: g.hide_notification_details,
            notify_initial: g.notify_on_initial_sync,
            popup: index(&POPUPS, &g.notification_popup),
            popup_seconds: index(&popup_seconds, &seconds),
            sound: sound_names().position(|(name, _)| name == sound).unwrap_or(0) as i32,
            popup_full_screen: g.notification_popup_respects_full_screen,
            popup_system_dnd: g.notification_popup_respects_system_do_not_disturb,
            popup_summary: g.notification_popup_summary_afterwards,
            dnd: g.do_not_disturb_from.is_some() && g.do_not_disturb_until.is_some(),
            dnd_from: time_text(g.do_not_disturb_from, "22:00").into(),
            dnd_until: time_text(g.do_not_disturb_until, "07:00").into(),
            tray_count: index(&TRAY_COUNTS, &g.tray_count_mode),
            concurrent: g.max_concurrent_syncs,
            retention: g.cache_retention_days,
            check_updates: configuration.updates.check_automatically,
            prereleases: configuration.updates.include_prereleases,
        };
        let mut form = Self {
            loaded_layout: at(&LAYOUTS, fields.layout),
            fields,
            abilities,
            loaded: g.clone(),
            loaded_updates: configuration.updates.clone(),
            baseline: g.clone(),
            updates_baseline: configuration.updates.clone(),
            popup_seconds,
            auto_start: None,
            auto_start_note: String::new(),
            auto_start_to_store: None,
        };
        if abilities.auto_start {
            form.show_auto_start(auto_start);
        }
        form.baseline = form.general(g);
        form.updates_baseline = form.updates(&configuration.updates);
        form
    }

    pub fn popup_seconds_texts(&self) -> Vec<String> {
        let text = |s: &i32| match s {
            0 => tr("Settings_PopupSeconds_UntilClosed").to_owned(),
            s => count("Settings_PopupSeconds", *s as u64, &[]),
        };
        self.popup_seconds.iter().map(text).collect()
    }

    pub fn popup(&self) -> NotificationPopupMode {
        at(&POPUPS, self.fields.popup)
    }

    pub fn seconds(&self) -> i32 {
        at(&self.popup_seconds, self.fields.popup_seconds)
    }

    pub fn sound(&self) -> &'static str {
        sound_names().nth(self.fields.sound as usize).map_or("", |(name, _)| name)
    }

    /// Shows the real registration; an unknown one locks the option.
    pub fn show_auto_start(&mut self, status: Result<AutoStartStatus, String>) {
        let Ok(status) = status else {
            self.auto_start = None;
            self.auto_start_note = tr("Settings_AutoStart_ReadFailed").into();
            return;
        };
        let registered = matches!(status.state, AutoStartState::On | AutoStartState::DisabledBySystem);
        // Minimized is the suggestion for a new entry.
        let minimized = !registered || status.starts_minimized;
        self.auto_start = Some((registered, minimized));
        self.fields.auto_start = registered;
        self.fields.auto_start_minimized = minimized;
        self.auto_start_note = match status.state {
            AutoStartState::DisabledBySystem => tr("Settings_AutoStart_DisabledBySystem").into(),
            AutoStartState::OtherExecutable => {
                trf("Settings_AutoStart_OtherCopy", &[status.registered_executable.as_deref().unwrap_or_default()])
            }
            _ => String::new(),
        };
    }

    /// The registration to make, when the user changed it: enabled and minimized.
    pub fn auto_start_edit(&self) -> Option<(bool, bool)> {
        let (on, minimized) = (self.fields.auto_start, self.fields.auto_start_minimized);
        self.auto_start
            .filter(|(was_on, was_minimized)| on != *was_on || (on && minimized != *was_minimized))
            .map(|_| (on, minimized))
    }

    pub fn auto_start_applied(&mut self, enabled: bool) {
        self.auto_start_to_store = Some(enabled);
    }

    pub fn view(&self) -> SettingsView {
        let f = &self.fields;
        let seconds = f.notifications && self.popup() == NotificationPopupMode::Desktop;
        let dnd = self.abilities.system_do_not_disturb;
        let style = at(&COLOR_STYLES, f.color_style);
        let sound = f.notifications && self.abilities.sound;
        SettingsView {
            restart: at(&LANGUAGES, f.language).map(Language::code).unwrap_or_default()
                != self.loaded.language.as_deref().unwrap_or_default().to_lowercase(),
            can_mark_on_server: at(&MARK_READ, f.mark_read) != MarkReadOnViewMode::Never,
            preview_stripe: matches!(style, MessageListAccountColorStyle::Stripe | MessageListAccountColorStyle::RowTint),
            preview_tint: style == MessageListAccountColorStyle::RowTint,
            preview_edge: style == MessageListAccountColorStyle::LeftBorder,
            auto_start_supported: self.abilities.auto_start,
            can_auto_start: self.auto_start.is_some(),
            auto_start_note: self.auto_start_note.as_str().into(),
            can_seconds: seconds,
            can_test: f.notifications && self.popup() != NotificationPopupMode::None,
            can_sound: sound,
            can_play: sound && !self.sound().is_empty(),
            system_dnd_supported: dnd,
            // Something can hold the popup back.
            can_summary: seconds && (f.popup_full_screen || (dnd && f.popup_system_dnd)),
        }
    }

    pub fn is_dirty(&self) -> bool {
        // An unreadable time cannot be compared but is an edit.
        self.general(&self.loaded) != self.baseline
            || self.updates(&self.loaded_updates) != self.updates_baseline
            || self.auto_start_edit().is_some()
            || (self.fields.dnd && self.do_not_disturb().is_none())
    }

    /// The chosen mail program; empty while none was picked. Windows copies paths in quotes.
    fn mail_client(&self) -> Option<&str> {
        (self.fields.mail_client == 1).then(|| self.fields.mail_client_path.trim().trim_matches('"').trim())
    }

    pub fn choose_mail_client(&mut self, path: &str) {
        self.fields.mail_client = 1;
        self.fields.mail_client_path = path.into();
    }

    fn do_not_disturb(&self) -> Option<(NaiveTime, NaiveTime)> {
        Some((parse_time(&self.fields.dnd_from)?, parse_time(&self.fields.dnd_until)?))
    }

    pub fn validate(&self) -> Result<(), String> {
        for (value, max, text) in [
            (self.fields.concurrent, MAX_CONCURRENT_SYNCS, "Settings_Error_ConcurrentSyncs"),
            (self.fields.retention, MAX_RETENTION_DAYS, "Settings_Error_Retention"),
        ] {
            if !(1..=max).contains(&value) {
                return Err(trf(text, &["1", &max.to_string()]));
            }
        }
        // A program that was removed later does not keep the other settings from being saved.
        if let Some(program) = self.mail_client()
            && self.loaded.mail_client_path.as_deref() != Some(program)
            && !is_program(Path::new(program))
        {
            return Err(tr("Settings_Error_MailClient").into());
        }
        match self.do_not_disturb() {
            None if self.fields.dnd => Err(tr("Settings_Error_DndMissing").into()),
            Some((from, until)) if self.fields.dnd && from == until => Err(tr("Settings_Error_DndEqual").into()),
            _ => Ok(()),
        }
    }

    /// `current` with the settings of this window; everything else stays.
    pub fn general(&self, current: &GeneralSettings) -> GeneralSettings {
        let f = &self.fields;
        let layout = at(&LAYOUTS, f.layout);
        let quiet = self.do_not_disturb().filter(|_| f.dnd);
        GeneralSettings {
            language: at(&LANGUAGES, f.language).map(|l| l.code().to_owned()),
            theme: at(&THEMES, f.theme),
            compact_mode: f.compact,
            account_color_style: at(&COLOR_STYLES, f.color_style),
            navigation_layout: if layout == self.loaded_layout { current.navigation_layout } else { layout },
            message_open_mode: at(&OPEN_MODES, f.open_mode),
            mark_read_on_view: at(&MARK_READ, f.mark_read),
            mark_read_on_server_on_view: f.mark_on_server,
            confirm_open_links: f.confirm_links,
            show_formatted_messages: f.formatted,
            load_remote_pictures: f.remote_pictures,
            delete_mode: at(&DELETE_MODES, f.delete_mode),
            confirm_move_to_trash: f.confirm_trash,
            confirm_permanent_delete: f.confirm_permanent,
            start_with_operating_system: self.auto_start_to_store.unwrap_or(current.start_with_operating_system),
            start_minimized: f.start_minimized,
            minimize_to_tray: f.minimize_to_tray,
            close_to_tray: f.close_to_tray,
            notifications_enabled: f.notifications,
            hide_notification_details: f.hide_details,
            notify_on_initial_sync: f.notify_initial,
            notification_popup: self.popup(),
            notification_popup_seconds: self.seconds(),
            default_sound_name: Some(self.sound().to_owned()),
            notification_popup_respects_full_screen: f.popup_full_screen,
            notification_popup_respects_system_do_not_disturb: f.popup_system_dnd,
            notification_popup_summary_afterwards: f.popup_summary,
            do_not_disturb_from: quiet.map(|q| q.0),
            do_not_disturb_until: quiet.map(|q| q.1),
            tray_count_mode: at(&TRAY_COUNTS, f.tray_count),
            max_concurrent_syncs: f.concurrent,
            cache_retention_days: f.retention,
            mail_client_path: self.mail_client().map(str::to_owned),
            ..current.clone()
        }
    }

    pub fn updates(&self, current: &UpdateSettings) -> UpdateSettings {
        UpdateSettings {
            check_automatically: self.fields.check_updates,
            include_prereleases: self.fields.prereleases,
            source: GITHUB_RELEASES_SOURCE.into(),
            ..current.clone()
        }
    }

    pub fn saved(&mut self, general: GeneralSettings, updates: UpdateSettings) {
        self.auto_start_to_store = None;
        self.loaded_layout = general.navigation_layout;
        self.fields.layout = index(&LAYOUTS, &general.navigation_layout);
        self.baseline = self.general(&general);
        self.updates_baseline = self.updates(&updates);
        self.loaded = general;
        self.loaded_updates = updates;
    }

    /// Settings that can also be changed elsewhere (the View menu, the question before a link, the switch in the preview) were
    /// saved: the controls follow unless the user changed the same setting here.
    pub fn saved_elsewhere(&mut self, saved: &GeneralSettings) {
        if self.fields.confirm_links == self.baseline.confirm_open_links {
            self.fields.confirm_links = saved.confirm_open_links;
            self.baseline.confirm_open_links = saved.confirm_open_links;
        }
        if self.fields.formatted == self.baseline.show_formatted_messages {
            self.fields.formatted = saved.show_formatted_messages;
            self.baseline.show_formatted_messages = saved.show_formatted_messages;
        }
        if at(&LAYOUTS, self.fields.layout) == self.loaded_layout {
            self.fields.layout = index(&LAYOUTS, &saved.navigation_layout);
            self.loaded_layout = saved.navigation_layout;
            self.loaded.navigation_layout = saved.navigation_layout;
            self.baseline.navigation_layout = saved.navigation_layout;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    pub const ALL: Abilities = Abilities { sound: true, system_do_not_disturb: true, auto_start: true };

    fn form(change: impl FnOnce(&mut GeneralSettings)) -> SettingsForm {
        form_with(change, ALL)
    }
    fn form_with(change: impl FnOnce(&mut GeneralSettings), abilities: Abilities) -> SettingsForm {
        let mut configuration = AppConfiguration::default();
        change(&mut configuration.general);
        SettingsForm::new(&configuration, abilities, Ok(AutoStartStatus::default()))
    }

    #[test]
    fn every_setting_makes_a_change_and_survives_a_round_trip() {
        let changed = GeneralSettings {
            language: Some("cs".into()),
            theme: ThemePreference::Dark,
            compact_mode: false,
            account_color_style: MessageListAccountColorStyle::LeftBorder,
            navigation_layout: NavigationLayout::Tabs,
            message_open_mode: MessageOpenMode::PreviewPaneOnly,
            mark_read_on_view: MarkReadOnViewMode::Never,
            mark_read_on_server_on_view: true,
            confirm_open_links: false,
            show_formatted_messages: true,
            load_remote_pictures: true,
            delete_mode: DeleteMode::MarkForDeletion,
            confirm_move_to_trash: false,
            confirm_permanent_delete: false,
            start_minimized: true,
            minimize_to_tray: false,
            close_to_tray: false,
            notifications_enabled: false,
            hide_notification_details: true,
            notify_on_initial_sync: true,
            notification_popup: NotificationPopupMode::InWindow,
            notification_popup_seconds: 0,
            default_sound_name: Some(String::new()),
            notification_popup_respects_full_screen: false,
            notification_popup_respects_system_do_not_disturb: false,
            notification_popup_summary_afterwards: false,
            do_not_disturb_from: NaiveTime::from_hms_opt(22, 30, 0),
            do_not_disturb_until: NaiveTime::from_hms_opt(6, 0, 0),
            tray_count_mode: TrayCountMode::None,
            max_concurrent_syncs: 2,
            cache_retention_days: 90,
            mail_client_path: Some(r"C:\Mail\mail.exe".into()),
            ..Default::default()
        };
        let edited = form(|g| *g = changed.clone());
        assert!(!edited.is_dirty());
        assert_eq!(edited.general(&changed), changed);
        // The same controls over the defaults change all of them.
        let mut other = form(|_| {});
        assert!(!other.is_dirty());
        other.fields = edited.fields.clone();
        other.fields.popup_seconds = other.popup_seconds.len() as i32 - 1;
        assert!(other.is_dirty());
        assert_eq!(other.general(&GeneralSettings::default()), changed);
    }

    #[test]
    fn every_language_can_be_chosen() {
        for language in Language::ALL {
            let form = form(|g| g.language = Some(language.code().into()));
            assert_eq!(option_texts().languages[form.fields.language as usize], language.name());
            assert_eq!(form.general(&form.loaded).language.as_deref(), Some(language.code()));
        }
    }

    #[test]
    fn a_change_of_the_language_tells_about_the_restart() {
        let mut form = form(|_| {});
        assert!(!form.view().restart);
        form.fields.language = 2;
        assert!(form.view().restart);
        let stored = form_with(|g| g.language = Some("CS".into()), ALL);
        assert!(!stored.view().restart);
        assert_eq!(stored.fields.language, 2);
    }

    #[test]
    fn a_custom_display_time_from_the_file_is_offered() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        let form = form(|g| g.notification_popup_seconds = 15);
        assert_eq!(form.popup_seconds, [5, 10, 15, 20, 30, 0]);
        assert_eq!(form.seconds(), 15);
        assert!(!form.is_dirty());
        assert_eq!(form.popup_seconds_texts()[2], "15 seconds");
    }

    #[test]
    fn notification_options_follow_each_other() {
        let mut form = form(|_| {});
        let view = form.view();
        assert!(view.can_seconds && view.can_test && view.can_sound && view.can_play && view.can_summary);
        form.fields.popup_full_screen = false;
        assert!(form.view().can_summary);
        form.fields.popup_system_dnd = false;
        assert!(!form.view().can_summary);
        form.fields.popup = 1;
        assert!(!form.view().can_seconds && form.view().can_test);
        form.fields.popup = 2;
        assert!(!form.view().can_test);
        form.fields.sound = sounds::ALL.len() as i32;
        assert!(form.view().can_sound && !form.view().can_play);
        form.fields.notifications = false;
        assert!(!form.view().can_sound);
    }

    #[test]
    fn without_system_support_the_option_has_no_effect_and_keeps_its_value() {
        let mut form = form_with(|_| {}, Abilities { system_do_not_disturb: false, ..ALL });
        form.fields.popup_full_screen = false;
        assert!(!form.view().system_dnd_supported && !form.view().can_summary);
        assert!(form.general(&GeneralSettings::default()).notification_popup_respects_system_do_not_disturb);
    }

    #[test]
    fn the_preview_follows_the_colour_style() {
        let mut form = form(|_| {});
        for (style, expected) in
            [(true, false, false), (true, true, false), (false, false, true), (false, false, false)].iter().enumerate()
        {
            form.fields.color_style = style as i32;
            let view = form.view();
            assert_eq!((view.preview_stripe, view.preview_tint, view.preview_edge), *expected, "{style}");
        }
    }

    #[test]
    fn marking_on_the_server_needs_marking_at_all() {
        let mut form = form(|_| {});
        assert!(form.view().can_mark_on_server);
        form.fields.mark_read = 2;
        assert!(!form.view().can_mark_on_server);
    }

    #[test]
    fn invalid_numbers_and_times_are_rejected() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        for (concurrent, retention, valid) in
            [(1, 1, true), (16, 3650, true), (0, 30, false), (17, 30, false), (4, 0, false), (4, 4000, false)]
        {
            let mut form = form(|_| {});
            form.fields.concurrent = concurrent;
            form.fields.retention = retention;
            assert_eq!(form.validate().is_ok(), valid, "{concurrent} {retention}");
        }
        let mut form = form(|_| {});
        form.fields.dnd_from = "nonsense".into();
        assert!(form.validate().is_ok() && !form.is_dirty(), "the times do not matter while the option is off");
        form.fields.dnd = true;
        assert!(form.is_dirty());
        assert_eq!(form.validate().unwrap_err(), tr("Settings_Error_DndMissing"));
        form.fields.dnd_from = "7".into();
        assert_eq!(form.validate().unwrap_err(), tr("Settings_Error_DndEqual"));
        form.fields.dnd_from = "22.30".into();
        assert!(form.validate().is_ok());
        assert_eq!(form.general(&form.loaded).do_not_disturb_from, NaiveTime::from_hms_opt(22, 30, 0));
        for text in ["", "24:00", "12:60", "-1:00", "1:2:3", "+7", ":"] {
            assert_eq!(parse_time(text), None, "{text}");
        }
    }

    #[test]
    fn another_mail_program_has_to_exist() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        let mut form = form(|_| {});
        let stored = |form: &SettingsForm| form.general(&form.loaded).mail_client_path;
        form.fields.mail_client = 1;
        for path in ["", "mail.exe", r"C:\missing\mail.exe"] {
            form.fields.mail_client_path = path.into();
            assert!(form.is_dirty());
            assert_eq!(form.validate().unwrap_err(), tr("Settings_Error_MailClient"), "{path}");
        }
        let program = std::env::current_exe().unwrap().to_str().unwrap().to_owned();
        form.fields.mail_client_path = format!(" \"{program}\" ").into();
        assert!(form.validate().is_ok());
        assert_eq!(stored(&form), Some(program));
        // Back to the default: the path does not matter any more.
        form.fields.mail_client = 0;
        form.fields.mail_client_path = "nonsense".into();
        assert!(form.validate().is_ok() && !form.is_dirty());
        assert_eq!(stored(&form), None);
        form.choose_mail_client(r"D:\picked.exe");
        assert_eq!(stored(&form).as_deref(), Some(r"D:\picked.exe"));

        let removed = form_with(|g| g.mail_client_path = Some(r"C:\missing\mail.exe".into()), ALL);
        assert!(removed.fields.mail_client == 1 && removed.validate().is_ok() && !removed.is_dirty());
    }

    #[test]
    fn a_layout_chosen_in_the_view_menu_is_not_reverted() {
        let mut form = form(|_| {});
        let tabs = GeneralSettings { navigation_layout: NavigationLayout::Tabs, ..Default::default() };
        form.fields.compact = false;
        assert_eq!(form.general(&tabs).navigation_layout, NavigationLayout::Tabs);

        form.saved_elsewhere(&tabs);
        assert_eq!(form.fields.layout, 1);
        assert!(form.is_dirty(), "the other edit is kept");
        form.fields.compact = true;
        assert!(!form.is_dirty());

        // Picking the side panel here again is a real change.
        form.fields.layout = 0;
        form.saved_elsewhere(&tabs);
        assert_eq!(form.fields.layout, 0);
        assert_eq!(form.general(&tabs).navigation_layout, NavigationLayout::SidePanel);
    }

    #[test]
    fn reading_options_saved_elsewhere_are_followed_unless_edited_here() {
        let mut form = form(|_| {});
        let saved = GeneralSettings { confirm_open_links: false, show_formatted_messages: true, ..Default::default() };
        form.saved_elsewhere(&saved);
        assert!(!form.fields.confirm_links && form.fields.formatted && !form.is_dirty());
        form.fields.formatted = false;
        form.saved_elsewhere(&saved);
        assert!(!form.fields.formatted && form.is_dirty());
    }

    #[test]
    fn the_autostart_option_shows_the_registration() {
        let _language = crate::strings::test_language(crate::strings::Language::English);
        let with = |status| SettingsForm::new(&AppConfiguration::default(), ALL, status);
        let status = |state, starts_minimized, exe: Option<&str>| {
            Ok(AutoStartStatus { state, starts_minimized, registered_executable: exe.map(str::to_owned) })
        };
        let on = with(status(AutoStartState::On, false, None));
        assert!(on.fields.auto_start && !on.fields.auto_start_minimized && !on.is_dirty());
        let off = with(status(AutoStartState::Off, false, None));
        assert!(!off.fields.auto_start && off.fields.auto_start_minimized && !off.is_dirty());
        let other = with(status(AutoStartState::OtherExecutable, true, Some(r"D:\other\MailMonitor.exe")));
        assert!(!other.fields.auto_start && other.auto_start_note.contains(r"D:\other\MailMonitor.exe"));
        let mut unknown = with(Err("no access".into()));
        assert!(!unknown.view().can_auto_start && !unknown.is_dirty());
        assert_eq!(unknown.auto_start_note, tr("Settings_AutoStart_ReadFailed"));
        unknown.fields.auto_start = true;
        assert_eq!(unknown.auto_start_edit(), None);
    }
}
