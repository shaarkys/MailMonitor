//! Maps PopMan's settings to accounts and general settings (docs/migration/popman.md).
use super::{
    super::{
        account_builder::{ImportedServerAccount, clamp_poll_interval, default_port},
        limits,
        text::{clean, clean_name, contains_ignore_case, path_segments},
    },
    settings::{PopManKey, PopManKeyReader, PopManSettings},
};
use chrono::NaiveTime;
use fancy_regex::Regex;
use mailmonitor_core::{
    accounts::{MailProtocol, TransportSecurity},
    import::*,
};
use std::{
    collections::{BTreeMap, btree_map::Entry},
    sync::LazyLock,
    time::Duration,
};

/// Global values that influence accounts and rules.
pub struct PopManGlobals {
    pub default_interval: Duration,
    pub custom_intervals_allowed: bool,
    pub sound_enabled: bool,
    pub black_list_marks_only: bool,
    pub rules_file_name: String,
}
impl Default for PopManGlobals {
    fn default() -> Self {
        Self {
            default_interval: Duration::from_secs(600),
            custom_intervals_allowed: true,
            sound_enabled: true,
            black_list_marks_only: false,
            rules_file_name: "Rules.txt".into(),
        }
    }
}

const KNOWN_TOP_LEVEL_KEYS: &[&str] = &["Accounts", "Settings", "MainWindow", "MsgWindow", "View"];
#[rustfmt::skip]
const KNOWN_ACCOUNT_KEYS: &[&str] = &[
    "Name", "Protocol", "Server", "Port", "User", "Pass", "Active", "UseCustomColor", "CustomColor", "TrayColor",
    "TimeOutVal", "RetrieveMode", "Lines", "MaxSizeOfSmallMails", "LinesBigMails", "UseCustomInterval", "CustomInterval",
    "UIDLForDelete", "LimitMessages", "LimitMessagesCount", "TopSupported", "StrictHeaderCheck", "Parameters",
];
#[rustfmt::skip]
const MAPPED_SETTING_KEYS: &[&str] = &[
    "UpdateInterval", "Notification", "CustomAutoCheck", "SuspendAutoCheck", "SuspendFrom", "SuspendTo", "NotifyCode",
    "SoundNotify", "SoundFile", "NewMailTip", "DetailedTip", "MarkDelete", "MarkBlackListedMail", "RulesFileName",
    "Translation", "LastKW", "CurrPd",
];
#[rustfmt::skip]
const UNSUPPORTED_SETTING_KEYS: &[&str] = &[
    "AutoCheckMinimized", "KeyboardLight", "NewTipDuration", "NotifyProtectedOnly", "EmailClient", "ReplyOption",
    "ReplyParam", "HTMLReply", "EnforceAddress", "QuitOnEmailClient", "ActionLeftClick", "ActionMiddleClick",
    "ActionRightClick", "ActionDoubleClick", "RotateMailNum", "RotationInterval", "SaveFolder", "SaveAs", "FileTemplate",
    "NumMailsInTray", "NumMails", "MarkUnread", "ConfirmDeleteMain", "ConfirmDeleteMsg", "StartCheckDelay",
    "CheckMailOnStartup", "ShowMainWnd", "RulesLoggingEnabled", "RulesMaxLogSize",
];
#[rustfmt::skip]
const OBSOLETE_SETTING_KEYS: &[&str] = &[
    "DUN", "BallonTip", "HighColorTray", "AdvancedTrayInfo", "DoubleClickDelay", "LoggingEnabled", "MaxLogSize",
    "CompactLogging", "CheckForUpdates", "LastUpdateCheck", "LatestVersion", "LatestBetaVersion", "ShowMarkDeleteInfo",
    "ShowEmptyTrashWarning", "LastRulesDestList", "Theme",
];

fn key_argument(prefix: &str, name: &str) -> String {
    format!("{prefix}\\{}", clean(name, 64).unwrap_or_default())
}
fn case_mismatches(reader: &PopManKeyReader, path: &str, notices: &mut Vec<ImportNotice>) {
    notices.extend(
        reader
            .case_mismatches
            .iter()
            .map(|name| ImportNotice::info(ImportNoticeCode::SourceValueNameCaseMismatch).arg(format!("{path}\\{name}"))),
    );
}

pub fn map_general(settings: &PopManSettings, notices: &mut Vec<ImportNotice>) -> (ImportedGeneralSettings, PopManGlobals) {
    use ImportNoticeCode::*;
    for key in settings.root.children.iter().filter(|k| !contains_ignore_case(KNOWN_TOP_LEVEL_KEYS, &k.name)) {
        notices.push(ImportNotice::info(SourceUnknownSection).maybe_arg(clean(&key.name, 64)));
    }
    let mut reader = settings.reader("Settings");
    let mut general = vec![];
    for (name, _) in reader.values() {
        if contains_ignore_case(UNSUPPORTED_SETTING_KEYS, name) {
            general.push(ImportNotice::info(SettingNotSupported).arg(name));
        } else if contains_ignore_case(OBSOLETE_SETTING_KEYS, name) {
            general.push(ImportNotice::info(SettingObsolete).arg(name));
        } else if !contains_ignore_case(MAPPED_SETTING_KEYS, name) {
            notices.push(ImportNotice::info(SourceUnknownKey).arg(key_argument("Settings", name)));
        }
    }

    let mut interval = reader.uint("UpdateInterval").unwrap_or(10);
    if !(1..=1440).contains(&interval) {
        general.push(ImportNotice::warning(SettingValueOutOfRange).arg("UpdateInterval"));
        interval = 10;
    }
    if reader.bool("Notification") == Some(false) {
        general.push(ImportNotice::warning(SettingAutoCheckDisabled));
    }
    if reader.uint("NotifyCode").is_some_and(|code| code != 3) {
        general.push(ImportNotice::info(SettingNotifyPolicyDiffers));
    }
    if reader.string("SoundFile").is_some_and(|file| !file.is_empty()) {
        general.push(ImportNotice::info(SettingSoundFileNotImported));
    }
    if reader.bool("MarkDelete") == Some(false) {
        general.push(ImportNotice::info(SettingDeleteAlwaysSafe));
    }
    // Presence only; the obfuscated value is never decoded.
    if reader.bool("LastKW") == Some(true) || reader.is_set("CurrPd") == Some(true) {
        general.push(ImportNotice::warning(SettingStartupPasswordPresent));
    }

    let mut do_not_disturb = (None, None);
    if reader.bool("SuspendAutoCheck") == Some(true) {
        let time = |seconds| NaiveTime::from_num_seconds_from_midnight_opt(seconds, 0);
        let from = time(reader.uint("SuspendFrom").unwrap_or(72_000));
        let until = time(reader.uint("SuspendTo").unwrap_or(28_800));
        if from.is_some() && until.is_some() {
            do_not_disturb = (from, until);
        } else {
            general.push(ImportNotice::warning(SettingValueOutOfRange).arg("SuspendFrom"));
        }
    }

    let translation = reader.string("Translation").unwrap_or_default();
    let mut language = None;
    if !translation.trim().is_empty() {
        let file = path_segments(translation.trim()).last().unwrap_or_default();
        let stem = file.rsplit_once('.').map_or(file, |(stem, _)| stem);
        match stem.to_ascii_lowercase().as_str() {
            "english" => language = Some("en".to_owned()),
            "czech" => language = Some("cs".to_owned()),
            _ => general.push(ImportNotice::info(SettingLanguageUnsupported).maybe_arg(clean(stem, 40))),
        }
    }

    let mut window = settings.reader("MainWindow");
    if ["MainWindow", "MsgWindow", "View"].iter().any(|key| settings.root.find(key).is_some()) {
        general.push(ImportNotice::info(SettingLayoutNotImported));
    }
    let result = ImportedGeneralSettings {
        notifications_enabled: reader.bool("NewMailTip"),
        hide_notification_details: reader.bool("DetailedTip").map(|detailed| !detailed),
        do_not_disturb_from: do_not_disturb.0,
        do_not_disturb_until: do_not_disturb.1,
        close_to_tray: window.bool("XHide"),
        minimize_to_tray: window.bool("MinHide"),
        language,
        notices: general,
    };
    let globals = PopManGlobals {
        default_interval: minutes(interval),
        custom_intervals_allowed: reader.bool("CustomAutoCheck").unwrap_or(true),
        sound_enabled: reader.bool("SoundNotify").unwrap_or(true),
        black_list_marks_only: reader.bool("MarkBlackListedMail").unwrap_or(false),
        rules_file_name: reader.string("RulesFileName").filter(|f| !f.is_empty()).unwrap_or_else(|| "Rules.txt".into()),
    };
    case_mismatches(&reader, "Settings", notices);
    case_mismatches(&window, "MainWindow", notices);
    (result, globals)
}

fn minutes(count: u32) -> Duration {
    Duration::from_secs(u64::from(count) * 60)
}

/// The number of an `Acc<n>` section.
fn account_number(name: &str) -> Option<u32> {
    let (prefix, digits) = name.split_at_checked(3)?;
    let valid =
        prefix.eq_ignore_ascii_case("Acc") && (1..=9).contains(&digits.len()) && digits.bytes().all(|b| b.is_ascii_digit());
    if valid { digits.parse().ok() } else { None }
}

pub fn map_accounts(
    settings: &PopManSettings,
    globals: &PopManGlobals,
    notices: &mut Vec<ImportNotice>,
    unsupported: &mut Vec<ImportUnsupportedItem>,
) -> Vec<ImportedServerAccount> {
    use ImportNoticeCode::*;
    let mut numbered: BTreeMap<u32, &PopManKey> = BTreeMap::new();
    for child in settings.root.find("Accounts").map_or(&[][..], |k| &k.children) {
        let Some(number) = account_number(&child.name) else {
            notices.push(ImportNotice::info(SourceUnknownSection).arg(key_argument("Accounts", &child.name)));
            continue;
        };
        // PopMan reads the first of duplicate sections.
        match numbered.entry(number) {
            Entry::Occupied(_) => {
                notices.push(ImportNotice::warning(AccountDuplicateInSource).arg(format!("Acc{number}")));
            }
            Entry::Vacant(entry) => {
                entry.insert(child);
            }
        }
    }

    let mut result = vec![];
    let count = numbered.len();
    let mut expected = 1;
    for (number, key) in numbered {
        if result.len() >= limits::MAX_ACCOUNTS {
            notices.push(ImportNotice::warning(SourceLimitExceeded).arg("accounts"));
            break;
        }
        let gap = number != expected;
        expected = number + 1;
        let reader = PopManKeyReader::new(Some(key), settings.value_names_case_sensitive);
        match map_account(reader, format!("Acc{number}"), globals, notices) {
            Ok(mut account) => {
                // PopMan loads Acc1..AccN (N = number of sections) and silently ignores accounts beyond a gap.
                if gap || number as usize > count {
                    account.needs_review = true;
                    account.notices.push(ImportNotice::warning(AccountNumberingGap).arg(&account.item_id));
                }
                result.push(account);
            }
            Err(item) => unsupported.push(item),
        }
    }
    result
}

fn map_account(
    mut reader: PopManKeyReader,
    item_id: String,
    globals: &PopManGlobals,
    file_notices: &mut Vec<ImportNotice>,
) -> Result<ImportedServerAccount, ImportUnsupportedItem> {
    use ImportNoticeCode::*;
    let mut notices = vec![];
    let mut needs_review = false;
    let path = format!("Accounts\\{item_id}");
    for required in ["Name", "User", "Server", "Port", "Pass"] {
        if !reader.has(required) {
            notices.push(ImportNotice::warning(AccountMissingRequiredKey).arg(required));
            needs_review = true;
        }
    }
    for (name, _) in reader.values().iter().filter(|(name, _)| !contains_ignore_case(KNOWN_ACCOUNT_KEYS, name)) {
        file_notices.push(ImportNotice::info(SourceUnknownKey).arg(key_argument(&path, name)));
    }
    let source_name = reader.string("Name").and_then(|n| clean_name(&n)).unwrap_or_else(|| item_id.clone());
    for key in ["Name", "Server", "User", "Parameters"] {
        if reader.string(key).is_some_and(|text| text.contains("§r") || text.contains("§n")) {
            notices.push(ImportNotice::info(SourcePossiblyDoubleEscaped).arg(key));
        }
    }

    let protocol_name = reader.string("Protocol");
    let Some(protocol) = map_protocol(protocol_name.as_deref().unwrap_or("POP3"), &mut notices) else {
        let argument = protocol_name.and_then(|p| clean(&p, 64));
        return Err(ImportUnsupportedItem {
            category: ImportItemCategory::Account,
            name: source_name,
            reason: ImportNotice::error(AccountProtocolUnsupported).maybe_arg(argument),
        });
    };
    needs_review |= protocol.needs_review;
    let (mail_protocol, mut security) = (protocol.protocol, protocol.security);
    let upgraded = security == TransportSecurity::StartTlsRequired;
    let mut port = i64::from(default_port(mail_protocol, security));
    if let Some(configured) = reader.uint("Port") {
        if (1..=65535).contains(&configured) {
            port = configured.into();
        } else {
            notices.push(ImportNotice::warning(AccountPortInvalid).arg(configured.to_string()));
            needs_review = true;
        }
    }
    // A "plaintext" protocol on the port of implicit TLS can only have worked with TLS.
    if port == i64::from(default_port(mail_protocol, TransportSecurity::ImplicitTls)) {
        security = TransportSecurity::ImplicitTls;
    }

    let mut poll_interval = globals.default_interval;
    if globals.custom_intervals_allowed && reader.bool("UseCustomInterval") == Some(true) {
        poll_interval = minutes(reader.uint("CustomInterval").unwrap_or(10));
    }
    let poll_interval = clamp_poll_interval(poll_interval, &mut notices);
    let mut color = None;
    if reader.bool("UseCustomColor") == Some(true) {
        // COLORREF is 0x00BBGGRR.
        color = reader.uint("CustomColor").map(|c| {
            let [r, g, b, _] = c.to_le_bytes();
            format!("#{r:02X}{g:02X}{b:02X}")
        });
    }
    if ["RetrieveMode", "Lines", "MaxSizeOfSmallMails", "LinesBigMails"].into_iter().any(|key| reader.has(key)) {
        notices.push(ImportNotice::info(AccountRetrievalPolicyNotMapped));
    }
    if reader.has("TimeOutVal") {
        notices.push(ImportNotice::info(AccountTimeoutNotMapped));
    }
    if reader.bool("LimitMessages") == Some(true) {
        notices.push(ImportNotice::info(AccountMessageLimitNotMapped));
    }
    if reader.bool("UIDLForDelete") == Some(false) {
        notices.push(ImportNotice::info(AccountUidlSettingIgnored));
    }
    let parameters = reader.string("Parameters").unwrap_or_default();
    let monitored_folders = map_parameters(&parameters, mail_protocol, &mut notices);
    let account = ImportedServerAccount {
        source_name,
        protocol: mail_protocol,
        host: reader.string("Server"),
        port,
        security,
        security_upgraded: upgraded,
        user_name: reader.string("User"),
        email_address: None,
        is_enabled: reader.bool("Active").unwrap_or(true),
        poll_interval,
        color,
        monitored_folders,
        sound_name: (!globals.sound_enabled).then(String::new),
        source_uses_oauth: false,
        // Presence only; the password is never decoded.
        source_had_saved_password: reader.is_set("Pass"),
        notices,
        needs_review,
        item_id,
    };
    case_mismatches(&reader, &path, file_notices);
    Ok(account)
}

struct MappedProtocol {
    protocol: MailProtocol,
    /// STARTTLS stands for a plaintext connection in the source.
    security: TransportSecurity,
    needs_review: bool,
}

/// Built-in protocol names are case-sensitive in PopMan, plugin names are not. `None` for unsupported protocols.
fn map_protocol(name: &str, notices: &mut Vec<ImportNotice>) -> Option<MappedProtocol> {
    use ImportNoticeCode::*;
    use MailProtocol::{Imap, Pop3};
    use TransportSecurity::{ImplicitTls, StartTlsRequired};
    let plugin = |name: &str| Some(ImportNotice::info(AccountPluginProtocol).arg(name));
    let apop = Some(ImportNotice::warning(AccountApopNotSupported));
    let (canonical, protocol, security, notice) = [
        ("POP3", Pop3, StartTlsRequired, None),
        ("POP3 TLS", Pop3, ImplicitTls, None),
        ("POP3 SSL", Pop3, ImplicitTls, plugin("POP3 SSL")),
        ("POP3 APOP", Pop3, StartTlsRequired, apop.clone()),
        ("POP3 SSL+APOP", Pop3, ImplicitTls, apop),
        ("IMAP4rev1", Imap, StartTlsRequired, plugin("IMAP4rev1")),
        ("IMAP4rev1 (SSL)", Imap, ImplicitTls, plugin("IMAP4rev1 (SSL)")),
    ]
    .into_iter()
    .find(|(known, ..)| known.eq_ignore_ascii_case(name))?;
    // PopMan would not have loaded a built-in name in another case.
    let needs_review = notice.is_none() && canonical != name;
    notices.extend(notice);
    if needs_review {
        notices.push(ImportNotice::warning(AccountProtocolCaseMismatch).maybe_arg(clean(name, 32)));
    }
    Some(MappedProtocol { protocol, security, needs_review })
}

/// Parameters of the IMAP plugin: `name = "value"` pairs.
fn map_parameters(parameters: &str, protocol: MailProtocol, notices: &mut Vec<ImportNotice>) -> Vec<String> {
    use ImportNoticeCode::*;
    #[allow(clippy::expect_used)]
    static PAIR: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r#"([A-Za-z][A-Za-z0-9_]*)\s*=\s*"([^"]*)""#).expect("constant pattern"));
    if parameters.trim().is_empty() {
        return vec![];
    }
    if protocol != MailProtocol::Imap {
        notices.push(ImportNotice::info(AccountParameterNotImported).arg("Parameters"));
        return vec![];
    }
    let mut folders = vec![];
    for pair in PAIR.captures_iter(parameters).filter_map(Result::ok) {
        let (name, value) = (&pair[1], &pair[2]);
        if name.eq_ignore_ascii_case("Mailbox") {
            if let Some(folder) = clean(value, 255).filter(|f| !f.eq_ignore_ascii_case("INBOX")) {
                notices.push(ImportNotice::warning(AccountFolderFromParameters).arg(&folder));
                folders.push(folder);
            }
        } else if name.eq_ignore_ascii_case("Expunge") {
            notices.push(ImportNotice::info(AccountExpungeNotImported));
        } else if !name.eq_ignore_ascii_case("TLS") {
            notices.push(ImportNotice::info(AccountParameterNotImported).maybe_arg(clean(name, 40)));
        }
    }
    folders
}
