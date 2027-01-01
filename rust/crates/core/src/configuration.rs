//! Versioned `settings.json` model. Contains no secrets, only secret references.
use crate::{
    accounts::{AccountId, AccountSettings},
    agents::AgentSettings,
    authentication::OAuthProviderRegistration,
    rules::{MailRule, RuleExecutionSettings},
};
use async_trait::async_trait;
use chrono::{DateTime, NaiveTime, Utc};
use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ThemePreference {
    #[default]
    System = 0,
    Light = 1,
    Dark = 2,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum MessageOpenMode {
    #[default]
    DoubleClickOpensWindow = 0,
    SingleClickOpensWindow = 1,
    PreviewPaneOnly = 2,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum MessageListAccountColorStyle {
    #[default]
    Stripe = 0,
    RowTint = 1,
    LeftBorder = 2,
    None = 3,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum MarkReadOnViewMode {
    Never = 0,
    MessageWindow = 1,
    #[default]
    PreviewAndWindow = 2,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum TrayCountMode {
    None = 0,
    #[default]
    New = 1,
    Unread = 2,
    NewAndUnread = 3,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum NotificationPopupMode {
    None = 0,
    #[default]
    Desktop = 1,
    InWindow = 2,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum DeleteMode {
    #[default]
    Immediate = 0,
    MarkForDeletion = 1,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum NavigationLayout {
    #[default]
    SidePanel = 0,
    Tabs = 1,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct GeneralSettings {
    pub language: Option<String>,
    pub theme: ThemePreference,
    pub compact_mode: bool,
    pub account_color_style: MessageListAccountColorStyle,
    pub start_minimized: bool,
    pub minimize_to_tray: bool,
    pub close_to_tray: bool,
    pub start_with_operating_system: bool,
    pub notifications_enabled: bool,
    pub notification_popup: NotificationPopupMode,
    pub notification_popup_seconds: i32,
    pub notification_popup_respects_full_screen: bool,
    pub notification_popup_respects_system_do_not_disturb: bool,
    pub notification_popup_summary_afterwards: bool,
    pub hide_notification_details: bool,
    pub notify_on_initial_sync: bool,
    pub default_sound_name: Option<String>,
    #[serde(with = "crate::serde_util::time_only")]
    pub do_not_disturb_from: Option<NaiveTime>,
    #[serde(with = "crate::serde_util::time_only")]
    pub do_not_disturb_until: Option<NaiveTime>,
    pub max_concurrent_syncs: i32,
    pub cache_retention_days: i32,
    pub max_destructive_rule_actions_per_run: i32,
    pub message_open_mode: MessageOpenMode,
    pub mark_read_on_view: MarkReadOnViewMode,
    pub mark_read_on_server_on_view: bool,
    pub confirm_open_links: bool,
    pub show_formatted_messages: bool,
    pub load_remote_pictures: bool,
    pub group_all_accounts_by_account: bool,
    pub group_all_accounts_by_folder: bool,
    pub tray_count_mode: TrayCountMode,
    pub delete_mode: DeleteMode,
    pub confirm_move_to_trash: bool,
    pub confirm_permanent_delete: bool,
    pub navigation_layout: NavigationLayout,
    /// Program that "Open mail program" starts; `None` is the default one of the system. Written only when set.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub mail_client_path: Option<String>,
}
impl Default for GeneralSettings {
    fn default() -> Self {
        Self {
            language: Default::default(),
            theme: ThemePreference::System,
            compact_mode: true,
            account_color_style: MessageListAccountColorStyle::Stripe,
            start_minimized: Default::default(),
            minimize_to_tray: true,
            close_to_tray: true,
            start_with_operating_system: Default::default(),
            notifications_enabled: true,
            notification_popup: NotificationPopupMode::Desktop,
            notification_popup_seconds: 10,
            notification_popup_respects_full_screen: true,
            notification_popup_respects_system_do_not_disturb: true,
            notification_popup_summary_afterwards: true,
            hide_notification_details: Default::default(),
            notify_on_initial_sync: Default::default(),
            default_sound_name: Default::default(),
            do_not_disturb_from: Default::default(),
            do_not_disturb_until: Default::default(),
            max_concurrent_syncs: 4,
            cache_retention_days: 30,
            max_destructive_rule_actions_per_run: 25,
            message_open_mode: MessageOpenMode::DoubleClickOpensWindow,
            mark_read_on_view: MarkReadOnViewMode::PreviewAndWindow,
            mark_read_on_server_on_view: Default::default(),
            confirm_open_links: true,
            show_formatted_messages: Default::default(),
            load_remote_pictures: Default::default(),
            group_all_accounts_by_account: Default::default(),
            group_all_accounts_by_folder: Default::default(),
            tray_count_mode: TrayCountMode::New,
            delete_mode: DeleteMode::Immediate,
            confirm_move_to_trash: true,
            confirm_permanent_delete: true,
            navigation_layout: NavigationLayout::SidePanel,
            mail_client_path: Default::default(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct UpdateSettings {
    pub check_automatically: bool,
    pub include_prereleases: bool,
    pub source: String,
    #[serde(with = "crate::serde_util::date_time_offset")]
    pub last_automatic_check_utc: Option<DateTime<Utc>>,
}
impl Default for UpdateSettings {
    fn default() -> Self {
        Self {
            check_automatically: Default::default(),
            include_prereleases: Default::default(),
            source: GITHUB_RELEASES_SOURCE.to_owned(),
            last_automatic_check_utc: Default::default(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct UiPreferences {
    pub window_width: Option<f64>,
    pub window_height: Option<f64>,
    pub window_x: Option<f64>,
    pub window_y: Option<f64>,
    pub window_maximized: bool,
    pub navigation_pane_width: Option<f64>,
    pub preview_pane_height: Option<f64>,
    pub preview_pane_visible: bool,
    pub message_actions_visible: bool,
    pub columns: Vec<ColumnLayout>,
    pub sort_column: Option<String>,
    pub sort_descending: bool,
    pub message_window: Option<WindowPlacement>,
    pub unread_only: bool,
    pub selected_navigation: Option<NavigationSelection>,
    /// The rule history shows all rules instead of the selected one. Written only when used.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub rule_history_all: bool,
}
impl Default for UiPreferences {
    fn default() -> Self {
        Self {
            window_width: Default::default(),
            window_height: Default::default(),
            window_x: Default::default(),
            window_y: Default::default(),
            window_maximized: Default::default(),
            navigation_pane_width: Default::default(),
            preview_pane_height: Default::default(),
            preview_pane_visible: true,
            message_actions_visible: true,
            columns: Default::default(),
            sort_column: Default::default(),
            sort_descending: true,
            message_window: Default::default(),
            unread_only: Default::default(),
            selected_navigation: Default::default(),
            rule_history_all: Default::default(),
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct NavigationSelection {
    pub account_id: Option<AccountId>,
    pub folder_id: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct WindowPlacement {
    pub x: Option<f64>,
    pub y: Option<f64>,
    pub width: Option<f64>,
    pub height: Option<f64>,
    pub maximized: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AppConfiguration {
    pub schema_version: i32,
    pub general: GeneralSettings,
    pub ui: UiPreferences,
    pub accounts: Vec<AccountSettings>,
    pub rules: Vec<MailRule>,
    pub rule_execution: RuleExecutionSettings,
    pub updates: UpdateSettings,
    #[serde(rename = "customOAuthRegistrations")]
    pub custom_oauth_registrations: Vec<OAuthProviderRegistration>,
    /// Written only when used.
    #[serde(skip_serializing_if = "AgentSettings::is_default")]
    pub agents: AgentSettings,
}
impl Default for AppConfiguration {
    fn default() -> Self {
        Self {
            schema_version: CURRENT_SCHEMA_VERSION,
            general: Default::default(),
            ui: Default::default(),
            accounts: Default::default(),
            rules: Default::default(),
            rule_execution: Default::default(),
            updates: Default::default(),
            custom_oauth_registrations: Default::default(),
            agents: Default::default(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ColumnLayout {
    pub id: String,
    pub display_index: i32,
    pub width: f64,
    pub is_visible: bool,
}

pub const CURRENT_SCHEMA_VERSION: i32 = 1;
/// The only update source.
pub const GITHUB_RELEASES_SOURCE: &str = "GitHubReleases";

#[derive(Debug, thiserror::Error)]
pub enum ConfigurationError {
    #[error("Configuration schema version {found} is newer than the supported version {supported}.")]
    UnsupportedVersion { found: i64, supported: i32 },
    #[error("{0}")]
    Invalid(String),
    #[error("{0}")]
    Io(String),
}

/// Writes atomically, keeps a backup, migrates older versions and never overwrites a newer version's file.
#[async_trait]
pub trait ConfigurationStore: Send + Sync {
    /// Defaults when no file exists yet.
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError>;
    async fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError>;
}

/// Names of the operating system's notification sounds; never a file path. Empty = silent, `None` = not chosen here.
pub mod sounds {
    pub const ALL: [&str; 5] = ["mail", "message", "reminder", "general", "soft"];

    /// Unknown names give the standard sound; empty stays silent.
    pub fn resolve(name: Option<&str>) -> &'static str {
        match name {
            Some("") => "",
            Some(n) => ALL.into_iter().find(|s| s.eq_ignore_ascii_case(n)).unwrap_or("mail"),
            None => "mail",
        }
    }

    /// A rule's named sound wins; a rule asking for an unnamed sound is heard even when the account is silent.
    pub fn choose(requested_by_rule: bool, rule: Option<&str>, account: Option<&str>, default: Option<&str>) -> &'static str {
        if requested_by_rule && rule.is_some_and(|r| !r.is_empty()) {
            return resolve(rule);
        }
        let sound = resolve(account.or(default));
        if requested_by_rule && sound.is_empty() { "mail" } else { sound }
    }
}
