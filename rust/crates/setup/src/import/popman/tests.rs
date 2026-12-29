use super::super::test_support::*;
use super::settings::{PopManKeyReader, decode_ansi_file, decode_rules_file, parse_ini, unescape};
use super::*;
use ImportNoticeCode::*;
use chrono::NaiveTime;
use mailmonitor_core::{
    accounts::*,
    configuration::GeneralSettings,
    rules::{evaluator, validator, *},
};
use std::{sync::atomic::Ordering, time::Duration};

// Formats

#[test]
fn ini_sections_are_case_insensitive_paths_and_the_first_duplicate_section_wins() {
    let mut notices = vec![];
    let text = crlf(
        "[Accounts\\Acc1]\nName=First\n[accounts\\ACC1]\nName=Second\n[Settings]\nUpdateInterval=5\nUpdateInterval=7\n\
         ;Comment=not a comment\n# no equals sign here\n=leading equals ignored\n  Indented=value with trailing spaces  \n\
         [] ignored header\nAfter=still settings\n",
    );
    let settings = parse_ini(&text, &mut notices);
    assert_eq!(settings.reader(r"ACCOUNTS\acc1").string("Name").as_deref(), Some("First"));
    assert_eq!(settings.root.find("Accounts").unwrap().children.len(), 2);
    let mut reader = settings.reader("Settings");
    assert_eq!(reader.uint("UpdateInterval"), Some(7));
    assert_eq!(reader.string(";Comment").as_deref(), Some("not a comment"));
    assert_eq!(reader.string("Indented").as_deref(), Some("value with trailing spaces  "));
    assert_eq!(reader.string("After").as_deref(), Some("still settings"));
    assert!(!has(&notices, SourceLineEndingsNotCrlf));
}

#[test]
fn ini_with_lf_only_line_endings_is_read_and_flagged() {
    let mut notices = vec![];
    let settings = parse_ini("[Settings]\nUpdateInterval=3\n", &mut notices);
    assert_eq!(settings.reader("Settings").uint("UpdateInterval"), Some(3));
    assert!(has(&notices, SourceLineEndingsNotCrlf));
}

#[test]
fn value_names_are_case_sensitive_for_ini_and_mismatches_are_reported() {
    let settings = parse_ini("[Settings]\r\nupdateinterval=3\r\n", &mut vec![]);
    let mut reader = settings.reader("Settings");
    assert_eq!(reader.uint("UpdateInterval"), None);
    assert_eq!(reader.case_mismatches, ["UpdateInterval"]);
    let mut reader = PopManKeyReader::new(settings.root.find("Settings"), false);
    assert_eq!(reader.uint("UpdateInterval"), Some(3));
}

#[test]
fn section_sign_escapes_follow_popman() {
    for (raw, expected) in [
        ("a§§b", "a§b"),
        ("line§rbreak§nend", "line\rbreak\nend"),
        ("keep§x", "keep§x"),
        ("trailing§", "trailing"),
        ("§§n", "§n"),
        ("plain", "plain"),
    ] {
        assert_eq!(unescape(raw), expected);
    }
}

#[test]
fn numbers_use_strtol_and_strtoul_semantics() {
    let read = |text: &str| parse_ini(&format!("[S]\r\nV={text}\r\n"), &mut vec![]);
    for (text, expected) in [
        ("42", 42),
        ("  -17xyz", -17),
        ("+5", 5),
        ("abc", 0),
        ("", 0),
        ("99999999999999", -1), // saturates to LONG_MAX, which PopMan maps to -1
        ("-99999999999999", i64::from(i32::MIN)),
    ] {
        assert_eq!(read(text).reader("S").int("V"), Some(expected), "{text}");
    }
    for (text, expected) in [("110", 110), ("-1", u32::MAX), ("99999999999", u32::MAX), ("x", 0)] {
        assert_eq!(read(text).reader("S").uint("V"), Some(expected), "{text}");
    }
}

#[test]
fn encodings_are_detected_or_chosen() {
    let marked = decode_ansi_file("\u{feff}[Settings]\r\nName=Žluťoučký\r\n".as_bytes(), None).unwrap();
    assert!(marked.text.starts_with('[') && marked.text.contains("Žluťoučký"));
    assert_eq!(marked.notice.code, SourceEncodingUtf8);

    let detected = decode_ansi_file("Name=Müller".as_bytes(), None).unwrap();
    assert_eq!(detected.text, "Name=Müller");
    assert_eq!(detected.notice, ImportNotice::warning(SourceEncodingUtf8Detected));

    let text = "Name=Příliš žluťoučký kůň";
    let chosen = decode_ansi_file(&encoding_rs::WINDOWS_1250.encode(text).0, Some(1250)).unwrap();
    assert_eq!(chosen.text, text);
    assert_eq!(chosen.encoding_name, "windows-1250");
    assert_eq!(chosen.notice.argument.as_deref(), Some("1250"));

    // Invalid as UTF-8; the code page of the host decides the rest.
    let legacy = decode_ansi_file(&[b'a', 0xE4, b'b'], None).unwrap();
    assert_eq!(legacy.notice.code, SourceEncodingCodePage);
    assert!(legacy.text.starts_with('a'));

    let error = decode_ansi_file(b"A", Some(65001)).err().unwrap();
    assert_eq!(error_code(&error), Some(SourceEncodingCodePage));
    for code_page in SUPPORTED_LEGACY_CODE_PAGES {
        assert_eq!(decode_ansi_file(b"A", Some(code_page)).unwrap().text, "A");
    }
}

#[test]
fn rules_file_without_bom_is_latin1_and_with_bom_is_utf8() {
    assert_eq!(decode_rules_file(&[0xE9]), "é");
    assert_eq!(decode_rules_file(&[0xEF, 0xBB, 0xBF, 0xC3, 0xA9]), "é");
}

#[cfg(windows)]
#[test]
fn auto_start_command_yields_the_portable_folder() {
    for (command, expected) in [
        (r"C:\Tools\PopMan\PopMan.exe -minimize", Some(r"C:\Tools\PopMan")),
        (r"C:\Program Files\Pop Man\PopMan.exe -minimize", Some(r"C:\Program Files\Pop Man")),
        (r#""C:\Program Files\Pop Man\PopMan.exe" -minimize"#, Some(r"C:\Program Files\Pop Man")),
        (r"C:\Tools\Other.exe -minimize", None),
        (r"\\server\share\PopMan.exe -minimize", None),
        (r"C:\Tools\..\PopMan.exe", None),
        ("PopMan.exe -minimize", None),
    ] {
        assert_eq!(portable_folder(command), expected.map(PathBuf::from), "{command}");
    }
}

#[test]
fn rules_file_name_is_confined_to_the_data_folder() {
    let folder = path_of(&["PopMan", "Data"]);
    for name in ["Rules.txt", r"sub\MyRules.txt", "sub/MyRules.txt"] {
        assert!(resolve_rules_file(&folder, name).unwrap().starts_with(&folder), "{name}");
    }
    for name in [
        r"..\..\Windows\win.ini",
        r"sub\..\..\x.txt",
        r"C:\Windows\win.ini",
        r"\\server\share\rules.txt",
        "/etc/passwd",
        "C:rules.txt",
        "MailCache.dat",
        "PopManLogFile.log",
        "anything.log",
        "BlackList.dat",
        "MailCache.dat.",
        "MailCache.dat ",
        r"sub.\MailCache.dat",
        "PopManLogFile.log. .",
        "MAILCA~1.DAT",
        r"sub\\Rules.txt",
        "",
    ] {
        assert_eq!(resolve_rules_file(&folder, name), None, "{name}");
    }
}

// Import source

pub fn portable_folder_path() -> PathBuf {
    path_of(&["PortablePopMan"])
}
pub fn ini_path() -> PathBuf {
    portable_folder_path().join("PopMan.ini")
}
pub fn data_file(name: &str) -> PathBuf {
    portable_folder_path().join("Data").join(name)
}
fn portable() -> ImportSourceLocation {
    ImportSourceLocation::pop_man_ini_file(ini_path())
}
fn starttls(host: &str, port: i32) -> Option<ServerEndpoint> {
    Some(ServerEndpoint { host: host.into(), port, security: TransportSecurity::StartTlsRequired })
}
fn implicit_tls(host: &str, port: i32) -> Option<ServerEndpoint> {
    Some(ServerEndpoint { host: host.into(), port, security: TransportSecurity::ImplicitTls })
}
async fn read_ini(harness: &ImportHarness, text: &str) -> ImportSourceReadResult {
    harness.files.add(&ini_path(), encoding_rs::WINDOWS_1252.encode(&crlf(text)).0);
    harness.read_pop_man(&portable()).await.unwrap()
}

pub fn basic_ini() -> String {
    crlf(&format!(
        r#"[Accounts\Acc1]
        Name=Home POP
        Server=pop.example.com
        Port=110
        User=alice@example.com
        Pass={PASS_CANARY}
        Active=1
        UseCustomColor=1
        CustomColor=255
        UseCustomInterval=1
        CustomInterval=15
        RetrieveMode=1
        Lines=50
        TimeOutVal=30

        [Accounts\Acc2]
        Name=Work POP TLS
        Protocol=POP3 TLS
        Server=mail.example.net
        Port=995
        User=bob
        Pass=
        Active=0

        [Accounts\Acc3]
        Name=Office IMAP
        Protocol=IMAP4rev1 (SSL)
        Server=imap.example.org
        Port=993
        User=carol@example.org
        Pass=
        Parameters=Mailbox = "Lists/Important"; UseSearchCmd = "1"; Expunge = "1"; TLS = "0"

        [Settings]
        UpdateInterval=20
        CustomAutoCheck=1
        NewMailTip=1
        DetailedTip=0
        SoundNotify=0
        SuspendAutoCheck=1
        SuspendFrom=79200
        SuspendTo=25200
        Translation=Czech.lng
        KeyboardLight=2
        DUN=0
        LastKW=1
        CurrPd={PASS_CANARY}
        FancyNewKey=1

        [MainWindow]
        XHide=1
        MinHide=0
        Width=800
        "#
    ))
}

#[tokio::test]
async fn basic_ini_maps_accounts_without_credentials_and_upgrades_plaintext() {
    let result = read_ini(&ImportHarness::new(), &basic_ini()).await;
    assert_eq!(result.accounts.len(), 3);

    let pop = account(&result.accounts, "Acc1");
    let settings = &pop.settings;
    assert_eq!((settings.display_name.as_str(), settings.protocol), ("Home POP", MailProtocol::Pop3));
    assert_eq!(settings.server, starttls("pop.example.com", 110));
    assert!(pop.security_upgraded && has(&pop.notices, AccountSecurityUpgraded));
    assert_eq!(pop.alternative.as_ref().unwrap().server, implicit_tls("pop.example.com", 995));
    assert_eq!(settings.authentication.kind, AuthenticationKind::Password);
    assert_eq!(settings.authentication.password_reference, None);
    assert!(pop.requires_password);
    assert_eq!(pop.source_had_saved_password, Some(true));
    assert_eq!(settings.email_address.as_deref(), Some("alice@example.com"));
    assert_eq!(settings.user_name.as_deref(), Some("alice@example.com"));
    assert_eq!(settings.color.as_deref(), Some("#FF0000"));
    assert_eq!(settings.poll_interval, Duration::from_secs(15 * 60));
    assert_eq!(settings.notifications.sound_name.as_deref(), Some(""));
    assert_eq!(settings.access_mode, AccessMode::ReadOnly);
    assert!(has(&pop.notices, AccountRetrievalPolicyNotMapped) && has(&pop.notices, AccountTimeoutNotMapped));

    let tls = account(&result.accounts, "Acc2");
    assert_eq!(tls.settings.server, implicit_tls("mail.example.net", 995));
    assert!(!tls.security_upgraded && !tls.settings.is_enabled);
    assert_eq!(tls.source_had_saved_password, Some(false));
    assert_eq!(tls.settings.email_address, None);
    assert_eq!(tls.settings.poll_interval, Duration::from_secs(20 * 60));

    let imap = account(&result.accounts, "Acc3");
    assert_eq!(imap.settings.protocol, MailProtocol::Imap);
    assert_eq!(imap.settings.server, implicit_tls("imap.example.org", 993));
    assert_eq!(imap.settings.monitored_folders, ["Lists/Important"]);
    assert!(has(&imap.notices, AccountExpungeNotImported));
    assert!(has_arg(&imap.notices, AccountParameterNotImported, "UseSearchCmd"));

    assert_eq!(result.encoding_name.as_deref(), Some("windows-1252"));
    assert_eq!(result.fingerprints.iter().map(|f| f.logical_name.as_str()).collect::<Vec<_>>(), ["PopMan.ini"]);
}

#[tokio::test]
async fn global_settings_map_where_equivalents_exist_and_report_the_rest() {
    let result = read_ini(&ImportHarness::new(), &basic_ini()).await;
    let general = result.general_settings.unwrap();
    let time = |hour| NaiveTime::from_hms_opt(hour, 0, 0);
    assert_eq!(general.notifications_enabled, Some(true));
    assert_eq!(general.hide_notification_details, Some(true));
    assert_eq!((general.do_not_disturb_from, general.do_not_disturb_until), (time(22), time(7)));
    assert_eq!(general.language.as_deref(), Some("cs"));
    assert_eq!((general.close_to_tray, general.minimize_to_tray), (Some(true), Some(false)));
    assert!(has_arg(&general.notices, SettingNotSupported, "KeyboardLight"));
    assert!(has_arg(&general.notices, SettingObsolete, "DUN"));
    assert!(has(&general.notices, SettingStartupPasswordPresent) && has(&general.notices, SettingLayoutNotImported));
    assert!(has_arg(&result.notices, SourceUnknownKey, r"Settings\FancyNewKey"));

    let applied = general.apply_to(&GeneralSettings::default());
    assert_eq!(applied.do_not_disturb_from, time(22));
    assert!(applied.hide_notification_details);
}

#[tokio::test]
async fn plan_and_logs_never_contain_the_password_or_account_data() {
    crate::test_log::start();
    let harness = ImportHarness::new();
    harness.files.add(&ini_path(), basic_ini());
    let cancel = CancellationToken::new();
    let plan = harness.service().read(&portable(), &ImportReadOptions::default(), &cancel).await.unwrap();
    assert_eq!(plan.accounts.len(), 3);
    assert!(!format!("{plan:?}").contains(PASS_CANARY));
    let log = crate::test_log::lines_of("mailmonitor_setup::import");
    assert!(log.contains("PopMan import read") && log.contains("Import preview created"), "{log}");
    for secret in [PASS_CANARY, "example.com", "alice"] {
        assert!(!log.contains(secret), "{log}");
    }
}

#[tokio::test]
async fn protocol_table_maps_plugins_and_rejects_unknown_protocols() {
    let ini = r"
        [Accounts\Acc1]
        Name=Apop
        Protocol=POP3 APOP
        Server=pop.example.com
        Port=110
        User=u1
        Pass=
        [Accounts\Acc2]
        Name=Lower
        Protocol=pop3
        Server=pop2.example.com
        Port=110
        User=u2
        Pass=
        [Accounts\Acc3]
        Name=Plugin
        Protocol=Exotic Plugin 2000
        Server=x.example.com
        Port=1
        User=u3
        Pass=
        [Accounts\Acc4]
        Name=Imap plain
        Protocol=imap4rev1
        Server=imap.example.com
        Port=143
        User=u4
        Pass=
        [Accounts\Acc5]
        Name=Pop ssl
        Protocol=POP3 SSL
        Server=pops.example.com
        User=u5
        Pass=
        Port=995
        [Accounts\Acc6]
        Name=Pop on 995
        Server=pop6.example.com
        Port=995
        User=u6
        Pass=";
    let result = read_ini(&ImportHarness::new(), ini).await;
    let find = |id| account(&result.accounts, id);
    assert_eq!(find("Acc1").settings.server, starttls("pop.example.com", 110));
    assert!(has(&find("Acc1").notices, AccountApopNotSupported));
    assert_eq!(find("Acc2").status, ImportItemStatus::NeedsReview);
    assert!(has(&find("Acc2").notices, AccountProtocolCaseMismatch));

    assert_eq!(result.unsupported.len(), 1);
    assert_eq!(result.unsupported[0].name, "Plugin");
    assert_eq!(result.unsupported[0].reason, ImportNotice::error(AccountProtocolUnsupported).arg("Exotic Plugin 2000"));

    let imap = find("Acc4");
    assert_eq!(imap.settings.server, starttls("imap.example.com", 143));
    assert!(imap.security_upgraded);
    assert_eq!(imap.alternative.as_ref().unwrap().server, implicit_tls("imap.example.com", 993));
    assert_eq!(find("Acc5").settings.server, implicit_tls("pops.example.com", 995));
    // Plaintext in PopMan on 995 can only have worked with TLS.
    assert_eq!(find("Acc6").settings.server, implicit_tls("pop6.example.com", 995));
    assert!(find("Acc6").security_upgraded);
}

#[tokio::test]
async fn gmail_and_outlook_accounts_bind_to_application_oauth_registrations() {
    let ini = format!(
        r"
        [Accounts\Acc1]
        Name=Gmail
        Protocol=POP3 TLS
        Server=pop.gmail.com
        Port=995
        User=someone@gmail.com
        Pass={PASS_CANARY}
        [Accounts\Acc2]
        Name=Outlook
        Server=pop-mail.outlook.com
        Port=110
        User=someone@outlook.com
        Pass=
        [Accounts\Acc3]
        Name=Work 365
        Protocol=IMAP4rev1 (SSL)
        Server=outlook.office365.com
        Port=993
        User=someone@contoso.example
        Pass="
    );
    let result = read_ini(&ImportHarness::new(), &ini).await;
    let gmail = account(&result.accounts, "Acc1");
    assert_eq!((gmail.settings.protocol, &gmail.settings.server), (MailProtocol::GmailApi, &None));
    assert_eq!(gmail.settings.preset_id.as_deref(), Some("gmail"));
    assert_eq!(gmail.settings.authentication.kind, AuthenticationKind::OAuth2);
    let oauth = gmail.settings.authentication.oauth.as_ref().unwrap();
    assert_eq!((oauth.registration_id.as_str(), oauth.mode), ("google", OAuthConfigurationMode::Standard));
    assert_eq!(oauth.provider_account_id, None);
    assert!(gmail.requires_sign_in && !gmail.requires_password);
    let alternative = gmail.alternative.as_ref().unwrap();
    assert_eq!(alternative.authentication.kind, AuthenticationKind::AppPassword);
    assert_eq!(alternative.server, implicit_tls("pop.gmail.com", 995));
    assert_eq!(alternative.id, gmail.settings.id);

    let outlook = account(&result.accounts, "Acc2");
    assert_eq!(outlook.settings.protocol, MailProtocol::Pop3);
    assert_eq!(outlook.settings.server, implicit_tls("outlook.office365.com", 995));
    assert_eq!(outlook.settings.preset_id.as_deref(), Some("outlook-com"));
    let authentication = &outlook.settings.authentication;
    assert_eq!((authentication.kind, &authentication.password_reference), (AuthenticationKind::OAuth2, &None));
    let oauth = authentication.oauth.as_ref().unwrap();
    assert_eq!((oauth.registration_id.as_str(), &oauth.provider_account_id), ("microsoft", &None));
    assert_eq!(outlook.alternative, None);
    assert!(outlook.requires_sign_in);

    let work = &account(&result.accounts, "Acc3").settings;
    assert_eq!(work.preset_id.as_deref(), Some("microsoft-365"));
    assert_eq!((work.protocol, work.server.as_ref().unwrap().port), (MailProtocol::Imap, 993));
}

#[tokio::test]
async fn missing_oauth_registration_is_reported() {
    let registry = crate::discovery::test_support::FakeRegistry::new([]);
    let harness = ImportHarness { builder: ImportAccountBuilder::new(None, Some(Arc::new(registry))), ..ImportHarness::new() };
    let ini = "[Accounts\\Acc1]\nName=G\nServer=imap.gmail.com\nProtocol=IMAP4rev1 (SSL)\nUser=x@gmail.com\nPass=\nPort=993\n";
    let result = read_ini(&harness, ini).await;
    assert_eq!(result.accounts.len(), 1);
    assert_eq!(result.accounts[0].status, ImportItemStatus::NeedsReview);
    assert!(has_arg(&result.accounts[0].notices, AccountOAuthRegistrationUnavailable, "google"));
}

#[tokio::test]
async fn gaps_duplicates_and_missing_keys_are_imported_for_review() {
    let ini = r"
        [Accounts\Acc1]
        Name=One
        Server=one.example.com
        Port=110
        User=one
        Pass=
        [Accounts\Acc3]
        Name=Three
        Server=three.example.com
        Port=110
        User=three
        [Accounts\Acc1]
        Name=One duplicate
        Server=dup.example.com
        [Accounts\Bogus]
        Name=Not an account
        [Accounts\Acc4]
        Name=Bad host
        Server=http://bad host/
        Port=110
        User=x
        Pass=
        [Accounts\Acc5]
        Name=Bad port
        Server=five.example.com
        Port=70000
        User=x
        Pass=";
    let result = read_ini(&ImportHarness::new(), ini).await;
    assert_eq!(result.accounts.iter().map(|a| a.item_id.as_str()).collect::<Vec<_>>(), ["Acc1", "Acc3", "Acc5"]);
    assert_eq!(result.accounts[0].settings.display_name, "One");
    assert!(has_arg(&result.notices, AccountDuplicateInSource, "Acc1"));
    assert!(has_arg(&result.notices, SourceUnknownSection, r"Accounts\Bogus"));

    let three = &result.accounts[1];
    assert_eq!(three.status, ImportItemStatus::NeedsReview);
    assert!(has_arg(&three.notices, AccountMissingRequiredKey, "Pass") && has(&three.notices, AccountNumberingGap));
    assert_eq!(three.source_had_saved_password, None);
    assert!(result.unsupported.iter().any(|u| u.name == "Bad host" && u.reason.code == AccountHostInvalid));
    let bad_port = &result.accounts[2];
    assert_eq!(bad_port.settings.server.as_ref().unwrap().port, 110);
    assert!(has(&bad_port.notices, AccountPortInvalid));
}

#[tokio::test]
async fn registry_mode_reads_dwords_and_case_insensitive_names_and_never_uses_password_values() {
    let harness = ImportHarness::new();
    let acc1 = r"Accounts\Acc1";
    harness
        .registry
        .text(acc1, "name", "Registry POP")
        .text(acc1, "Server", "pop.example.com")
        .dword(acc1, "Port", 995)
        .text(acc1, "Protocol", "POP3 TLS")
        .text(acc1, "User", "reg@example.com")
        .text(acc1, "Pass", PASS_CANARY)
        .dword(acc1, "Active", 1)
        .set(acc1, "Blob", PopManData::UnsupportedType)
        .dword("Settings", "UpdateInterval", 7);
    let data_folder = path_of(&["AppData", "Roaming", "PopMan"]);
    harness.files.add_directory(&data_folder);

    let discovery = harness.pop_man().discover(&CancellationToken::new()).await.unwrap();
    assert_eq!(discovery.candidates.len(), 1);
    let location = &discovery.candidates[0];
    assert_eq!(location.kind, ImportLocationKind::PopManRegistry);
    assert_eq!(location.data_folder.as_ref(), Some(&data_folder));

    let result = harness.read_pop_man(location).await.unwrap();
    assert_eq!(result.accounts.len(), 1);
    let account = &result.accounts[0];
    assert_eq!(account.settings.display_name, "Registry POP");
    assert_eq!(account.settings.server, implicit_tls("pop.example.com", 995));
    assert_eq!(account.settings.poll_interval, Duration::from_secs(7 * 60));
    assert_eq!(account.source_had_saved_password, Some(true));
    assert_eq!(result.fingerprints.len(), 1);
    assert_eq!(result.fingerprints[0].logical_name, "registry");
    assert!(!format!("{result:?}").contains(PASS_CANARY));
}

#[tokio::test]
async fn registry_fingerprint_ignores_password_values_but_tracks_other_changes() {
    let harness = ImportHarness::new();
    let acc1 = r"Accounts\Acc1";
    harness.registry.text(acc1, "Name", "A").text(acc1, "Server", "a.example.com").text(acc1, "Pass", "x");
    let location = ImportSourceLocation::new(ImportSourceKind::PopMan, ImportLocationKind::PopManRegistry, None);
    let first = harness.read_pop_man(&location).await.unwrap();
    harness.registry.text(acc1, "Pass", "y");
    let second = harness.read_pop_man(&location).await.unwrap();
    harness.registry.text(acc1, "Server", "b.example.com");
    let third = harness.read_pop_man(&location).await.unwrap();
    assert_eq!(first.fingerprints, second.fingerprints);
    assert_ne!(first.fingerprints, third.fingerprints);
}

#[tokio::test]
async fn empty_ini_yields_no_accounts_and_points_to_the_registry() {
    let harness = ImportHarness::new();
    harness.registry.dword("Settings", "UpdateInterval", 5);
    let result = read_ini(&harness, "").await;
    assert!(result.accounts.is_empty());
    assert!(has_arg(&result.notices, SourceEmptyIniUseRegistry, "registry"));
}

#[tokio::test]
async fn oversized_and_binary_ini_files_are_rejected() {
    let harness = ImportHarness::new();
    for (content, expected) in
        [(vec![0; 4 * 1024 * 1024 + 1], SourceFileTooLarge), (vec![0x5B, 0x00, 0x41, 0x00, 0xFF, 0xFE], SourceBinaryContent)]
    {
        harness.files.add(&ini_path(), content);
        assert_eq!(error_code(&harness.read_pop_man(&portable()).await.unwrap_err()), Some(expected));
    }
}

#[tokio::test]
async fn random_garbage_never_fails() {
    let mut noise = Noise(12345);
    for _ in 0..50 {
        let harness = ImportHarness::new();
        // Mostly printable noise with structure characters, no NUL.
        let text = noise.text("[]=\\\r\nAcc1ServerPortName§~\"'#{}->,;: abc", 4000);
        harness.files.add(&data_file("Rules.txt"), text.clone());
        harness.files.add(&data_file("BlackList.dat"), text.clone());
        read_ini(&harness, &format!("[Accounts\\Acc1]\n{text}")).await;
    }
}

#[tokio::test]
async fn only_the_documented_files_are_opened() {
    let harness = ImportHarness::new();
    harness.files.add(&ini_path(), basic_ini());
    harness.files.add(&data_file("Rules.txt"), "Subject contains \"x\" -> NotNew\r\n");
    harness.files.add(&data_file("BlackList.dat"), "spam@example.com\r\n");
    harness.files.add(&data_file("WhiteList.dat"), "example.org\r\n");
    harness.files.add(&data_file("MailCache.dat"), "cache");
    harness.files.add(&data_file("PopManLogFile.log"), "PASS secret");
    harness.files.add(&data_file("RuleLogFile.log"), "log");
    let location = ImportSourceLocation::pop_man_program_folder(portable_folder_path());
    harness.read_pop_man(&location).await.unwrap();
    assert_eq!(file_names(&harness.files.opened()), ["BlackList.dat", "PopMan.ini", "Rules.txt", "WhiteList.dat"]);
}

#[tokio::test]
async fn traversing_rules_file_name_is_rejected_and_not_opened() {
    let harness = ImportHarness::new();
    harness.files.add(&path_of(&["secret.txt"]), "Subject contains \"x\" -> NotNew");
    harness.files.add_directory(&portable_folder_path().join("Data"));
    let result = read_ini(&harness, "[Settings]\nRulesFileName=..\\..\\secret.txt\n").await;
    assert!(has(&result.notices, SourceRulesFileNameRejected));
    assert_eq!(file_names(&harness.files.opened()), ["PopMan.ini"]);
    assert!(result.rules.is_empty());
}

#[tokio::test]
async fn data_files_become_white_list_rules_and_black_list_in_safe_order() {
    let harness = ImportHarness::new();
    harness.files.add(&data_file("Rules.txt"), "[Name=\"Quiet\"] Subject contains \"newsletter\" -> NotNew\r\n");
    let black_list = "spam@example.com\r\nexample.net\r\n*@wild.example\r\nnot an entry\r\n\r\n@example.org\r\n";
    harness.files.add(&data_file("BlackList.dat"), black_list);
    harness.files.add(&data_file("WhiteList.dat"), "friend@example.org\r\n");
    let result = read_ini(&harness, &basic_ini()).await;
    let ids: Vec<_> = result.rules.iter().map(|r| r.item_id.as_str()).collect();
    assert_eq!(ids, ["whitelist", "rule@1", "blacklist"]);
    for draft in &result.rules {
        assert_eq!(draft.rule.mode, RuleExecutionMode::Simulation);
        assert!(!draft.rule.destructive_actions_authorized);
        assert!(draft.content_hash.is_some());
    }
    assert_eq!(kinds(&result.rules[0].rule), [RuleActionKind::Protect]);
    let black = &result.rules[2];
    assert_eq!(kinds(&black.rule), [RuleActionKind::MoveToTrash]);
    assert!(has(&black.notices, RuleBlackListWasDelete));
    assert_eq!(black.rule.conditions.mode, RuleGroupMode::Any);
    for (field, operator, value) in [
        (RuleField::SenderAddress, RuleOperator::Equals, "spam@example.com"),
        (RuleField::SenderDomain, RuleOperator::EndsWith, ".example.net"),
        (RuleField::SenderDomain, RuleOperator::Equals, "example.org"),
    ] {
        let mut conditions = black.rule.conditions.conditions.iter();
        assert!(conditions.any(|c| c.field == field && c.operator == operator && c.value == value), "{value}");
    }
    assert_eq!(result.unsupported.iter().filter(|u| u.reason.code == RuleListEntryInvalid).count(), 2);
    assert!(validator::validate(&result.rules[1].rule, &Default::default()).is_empty());
}

#[tokio::test]
async fn data_folder_without_settings_imports_rules_only() {
    let harness = ImportHarness::new();
    harness.registry.supported.store(false, Ordering::Relaxed);
    let rules = path_of(&["AppData", "Roaming", "PopMan", "Rules.txt"]);
    harness.files.add(&rules, "Subject contains \"x\" -> NotNew\r\n");
    let discovery = harness.pop_man().discover(&CancellationToken::new()).await.unwrap();
    assert_eq!(discovery.candidates.len(), 1);
    assert_eq!(discovery.candidates[0].kind, ImportLocationKind::PopManDataFolder);
    let result = harness.read_pop_man(&discovery.candidates[0]).await.unwrap();
    assert!(result.accounts.is_empty() && result.general_settings.is_none());
    assert_eq!(result.rules.len(), 1);
}

#[cfg(windows)]
#[tokio::test]
async fn discovery_offers_the_portable_folder_from_the_auto_start_entry_and_warns_when_running() {
    let environment = FakeEnvironment { windows: true, macos: false, pop_man_running: true };
    let harness = ImportHarness::with_environment(environment);
    harness.files.add(&ini_path(), basic_ini());
    let command = format!("{} -minimize", portable_folder_path().join("PopMan.exe").display());
    *harness.registry.auto_start_command.lock().unwrap() = Some(command);
    let discovery = harness.pop_man().discover(&CancellationToken::new()).await.unwrap();
    assert_eq!(discovery.candidates.len(), 1);
    let location = &discovery.candidates[0];
    assert_eq!((location.kind, location.path.clone()), (ImportLocationKind::PopManIniFile, Some(ini_path())));
    assert!(has(&location.notices, SourceAppMayBeRunning));
    assert!(harness.files.opened().is_empty());
}

#[tokio::test]
async fn double_escaped_values_are_flagged_not_repaired() {
    let ini = "[Accounts\\Acc1]\nName=Two§§nLines\nServer=pop.example.com\nPort=995\nProtocol=POP3 TLS\nUser=u\nPass=\n";
    let result = read_ini(&ImportHarness::new(), ini).await;
    assert_eq!(result.accounts.len(), 1);
    assert_eq!(result.accounts[0].source_name, "Two§nLines");
    assert!(has_arg(&result.accounts[0].notices, SourcePossiblyDoubleEscaped, "Name"));
}

// Rules

fn home() -> AccountSettings {
    let id = AccountId::parse("11111111111111111111111111111111").unwrap();
    AccountSettings::new(id, "Home POP", MailProtocol::Pop3)
}
fn convert(text: &str) -> PopManRuleConversion {
    PopManRuleTextConverter.convert_popman_rules(text, &[home()])
}
/// The only rule of a text without unsupported items.
fn single(text: &str) -> ImportedRuleDraft {
    let mut result = convert(text);
    assert!(result.unsupported.is_empty(), "{:?}", result.unsupported);
    assert_eq!(result.rules.len(), 1);
    result.rules.remove(0)
}
fn kinds(rule: &MailRule) -> Vec<RuleActionKind> {
    rule.actions.iter().map(|a| a.kind).collect()
}

#[test]
fn or_binds_more_strongly_than_and() {
    let draft = single(r#"Subject contains "a" or Subject contains "b" and From contains "c" or To contains "d" -> NotNew"#);
    let root = &draft.rule.conditions;
    assert_eq!(root.mode, RuleGroupMode::All);
    assert!(root.conditions.is_empty());
    let [first, second] = &root.groups[..] else { panic!("{root:?}") };
    assert_eq!((first.mode, second.mode), (RuleGroupMode::Any, RuleGroupMode::Any));
    assert_eq!(first.conditions.iter().map(|c| c.value.as_str()).collect::<Vec<_>>(), ["a", "b"]);
    // From expands to address or display name, flattened into the group.
    let fields: Vec<_> = second.conditions.iter().map(|c| c.field).collect();
    assert_eq!(fields, [RuleField::SenderAddress, RuleField::SenderDisplayName, RuleField::Recipient]);
}

#[test]
fn quoting_escapes_comments_and_forward_references_are_supported() {
    let text = r##"# A comment line
        [Name="Rumor ~"mill~"", Account={"Home POP"}]
        Subject contains any of $Words  # trailing comment
          -> Color(#00ff80), PrependSubject("[x]")

        define list Words = { "free", 'Ru~'mor', regex:"^win+er$" }"##;
    assert!(convert(text).notices.is_empty());
    let draft = single(text);
    assert_eq!(draft.rule.name, "Rumor \"mill\"");
    assert_eq!(draft.rule.account_scope, [home().id]);
    assert_eq!((draft.line, draft.item_id.as_str()), (Some(2), "rule@2"));
    let group = &draft.rule.conditions;
    assert_eq!(group.mode, RuleGroupMode::Any);
    let [free, word, regex] = &group.conditions[..] else { panic!("{group:?}") };
    assert_eq!((free.operator, free.value.as_str()), (RuleOperator::Contains, "free"));
    assert_eq!((word.operator, word.case_sensitive), (RuleOperator::Regex, false));
    // The text of the .NET application, so that both recognize the rule.
    assert!(word.value.starts_with(r"(?<=\A|[\s.?!,:;@<>'$&|´`") && word.value.contains(")Ru'mor(?="));
    let compiled = fancy_regex::Regex::new(&format!("(?i){}", word.value)).unwrap();
    for (subject, expected) in [("a ru'mor here", true), ("(Ru'mor)", true), ("xRu'mors", false)] {
        assert_eq!(compiled.is_match(subject).unwrap(), expected, "{subject}");
    }
    assert_eq!((regex.operator, regex.case_sensitive), (RuleOperator::Regex, true));
    assert_eq!(regex.value, "^win+er$");
    assert!(has(&draft.notices, RuleRegexVerify) && has(&draft.notices, RulePrependSubjectAsCategory));
    let action = |kind, argument: &str| RuleAction { kind, argument: Some(argument.into()) };
    let expected = [action(RuleActionKind::Highlight, "#00FF80"), action(RuleActionKind::AssignCategory, "[x]")];
    assert_eq!(draft.rule.actions, expected);
}

#[test]
fn word_patterns_with_special_characters_are_accepted_by_the_evaluator() {
    for predicate in ["contains", "begins with", "ends with"] {
        let draft = single(&format!("Subject {predicate} 'a b#c.d (e) [f] {{g}} | ^$*+?\\' -> NotNew"));
        assert!(validator::validate(&draft.rule, &Default::default()).is_empty(), "{predicate}");
        let pattern = &draft.rule.conditions.conditions[0].value;
        assert!(pattern.contains(r"a\ b\#c\.d\ \(e\)\ \[f]\ \{g}\ \|\ \^\$\*\+\?\\"), "{pattern}");
    }
}

#[test]
fn destructive_actions_are_imported_as_move_to_trash_in_simulation() {
    let result = convert("Subject contains \"spam\" -> Delete\n\nFrom equals \"x@example.com\" -> MarkForDelete, Delete");
    assert_eq!(result.rules.len(), 2);
    for (draft, name) in result.rules.iter().zip(["Rule #1", "Rule #2"]) {
        assert_eq!(kinds(&draft.rule), [RuleActionKind::MoveToTrash]);
        assert_eq!(draft.rule.mode, RuleExecutionMode::Simulation);
        assert!(!draft.rule.destructive_actions_authorized && draft.rule.is_enabled);
        assert_eq!(draft.rule.name, name);
    }
    assert!(has(&result.rules[0].notices, RuleDeleteWasImmediate));
}

#[test]
fn mark_for_delete_alone_is_imported_as_a_local_mark() {
    let draft = single(r#"From equals "x@example.com" -> MarkForDelete, NotNew"#);
    assert_eq!(kinds(&draft.rule), [RuleActionKind::MarkForDeletion, RuleActionKind::SuppressNotification]);
    assert!(!draft.rule.has_destructive_actions());
    assert!(!has(&draft.notices, RuleDeleteWasImmediate));
    assert_eq!(draft.rule.mode, RuleExecutionMode::Simulation);
}

#[test]
fn the_black_list_marks_only_when_popman_only_marked() {
    let entries = [ListEntry::Address("spam@example.com".into())];
    for (marks_only, expected) in [(true, RuleActionKind::MarkForDeletion), (false, RuleActionKind::MoveToTrash)] {
        let draft = rule_mapper::map_black_list(&entries, marks_only).unwrap();
        assert_eq!(kinds(&draft.rule), [expected]);
        assert!(!draft.rule.destructive_actions_authorized);
        assert_eq!(draft.rule.mode, RuleExecutionMode::Simulation);
    }
}

#[test]
fn open_and_print_actions_disable_the_rule_and_are_dropped() {
    let draft = single(r#"Subject contains "invoice" -> Open("C:\Windows\System32\calc.exe", "-x"), NotNew, Print"#);
    assert!(!draft.rule.is_enabled);
    assert_eq!(kinds(&draft.rule), [RuleActionKind::SuppressNotification]);
    assert_eq!(draft.notices.iter().filter(|n| n.code == RuleActionUnsupported).count(), 2);
    assert!(draft.rule.actions.iter().all(|a| a.argument.is_none()));
}

#[test]
fn rule_with_only_unsupported_actions_is_reported_not_imported() {
    let result = convert(r#"Subject contains "x" -> Print"#);
    assert!(result.rules.is_empty());
    assert_eq!(result.unsupported.len(), 1);
    assert_eq!(result.unsupported[0].reason.code, RuleNoSupportedActions);
}

#[test]
fn syntax_errors_are_isolated_per_item_with_line_numbers() {
    let result = convert(
        "Subject contains \"ok\" -> NotNew\n\nSubject frobnicates \"bad\" -> NotNew\r\n\r\n\
         Subject contains \"unterminated -> NotNew\n\nSubject contains \"ok2\" -> Read",
    );
    assert_eq!(result.rules.len(), 2);
    assert_eq!(result.unsupported.iter().map(|u| u.reason.line).collect::<Vec<_>>(), [Some(3), Some(5)]);
    assert!(result.unsupported.iter().all(|u| u.reason.code == RuleSyntaxError));
    assert!(has(&result.notices, RuleFileWouldBeRejectedByPopMan));
    assert!(has(&result.rules[1].notices, RuleMarkReadChangesServer));
}

#[test]
fn undefined_reference_and_unknown_action_make_the_rule_unsupported() {
    let result = convert("Subject contains any of Missing -> NotNew\n\nSubject contains \"x\" -> Explode");
    assert!(result.rules.is_empty());
    let reasons: Vec<_> = result.unsupported.iter().map(|u| u.reason.clone()).collect();
    assert!(has_arg(&reasons, RuleUndefinedReference, "Missing") && has(&reasons, RuleSyntaxError));
    assert!(has(&result.notices, RuleFileWouldBeRejectedByPopMan));
}

#[test]
fn references_that_never_end_are_refused() {
    let result = convert("define list A = { $B, $B }\n\ndefine list B = { $A, $A }\n\nSubject contains any of A -> NotNew");
    assert!(result.rules.is_empty());
    assert_eq!(result.unsupported[0].reason.code, RuleUndefinedReference);
}

#[test]
fn conditions_without_equivalent_make_the_rule_unsupported() {
    for (rule, expected) in [
        (r#"Header contains "x" -> NotNew"#, RuleAreaUnsupported),
        (r#"Mail contains "x" -> NotNew"#, RuleAreaUnsupported),
        (r#"HTML contains "x" -> NotNew"#, RuleAreaUnsupported),
        (r#"<X-Raw> contains "x" -> NotNew"#, RuleAreaUnsupported),
        (r#"Subject+From contains all of {"a", "b"} -> NotNew"#, RuleConcatenationUnsupported),
        (r#"Subject contains regex:"(unclosed" -> NotNew"#, RuleRegexInvalid),
        (r#"Subject contains any of "a" -> NotNew"#, RuleSyntaxError),
        (r#"Subject + From and To contains "a" -> NotNew"#, RuleSyntaxError),
        (r#"Subject + From equals "a" -> NotNew"#, RuleSyntaxError),
    ] {
        let result = convert(rule);
        assert!(result.rules.is_empty(), "{rule}");
        assert_eq!(result.unsupported.iter().map(|u| u.reason.code).collect::<Vec<_>>(), [expected], "{rule}");
    }
}

#[test]
fn quantors_negation_and_area_joins_map_to_groups() {
    let draft = single(
        r#"Subject not contains none of {"a","b"} and X-Spam-Flag equals "YES" and Message+Subject contains none of {"c"} and Subject is empty and Subject and From not begins with "z" -> NotNew"#,
    );
    let root = &draft.rule.conditions;
    assert_eq!(root.mode, RuleGroupMode::All);
    // "not none of" is "any of".
    let any_of = root.groups.iter().find(|g| g.conditions.iter().any(|c| c.value == "a")).unwrap();
    assert!(any_of.mode == RuleGroupMode::Any && !any_of.negate);
    let has_condition = |field, header: Option<&str>, value: &str| {
        root.conditions.iter().any(|c| {
            c.field == field && c.header_name.as_deref() == header && c.operator == RuleOperator::Equals && c.value == value
        })
    };
    assert!(has_condition(RuleField::Header, Some("X-Spam-Flag"), "YES"));
    assert!(has_condition(RuleField::Subject, None, ""));
    assert!(has(&draft.notices, RuleRequiresBody));
    // Negated AND over the subject and (address or display name).
    assert!(root.groups.iter().any(|g| g.negate && g.mode == RuleGroupMode::All));
    let problems = validator::validate(&draft.rule, &Default::default());
    assert!(problems.iter().all(|p| p.to_lowercase().contains("destructive")), "{problems:?}");
}

#[test]
fn unmatched_account_names_disable_the_rule() {
    let draft = single(r#"[Account="Nope"] Subject contains "x" -> NotNew"#);
    assert!(!draft.rule.is_enabled);
    assert!(has_arg(&draft.notices, RuleAccountUnmatched, "Nope"));
}

#[test]
fn invalid_colors_disable_the_rule() {
    for action in ["Color(zz0000)", "Color(12345)", "Color()"] {
        let draft = single(&format!("Subject contains \"x\" -> NotNew, {action}"));
        assert!(!draft.rule.is_enabled, "{action}");
        assert!(has(&draft.notices, RuleColorInvalid));
    }
}

#[test]
fn same_rule_text_has_the_same_content_hash() {
    let hash = |text: &str| single(text).content_hash.unwrap();
    let first = hash("Subject contains \"x\"   ->   NotNew");
    assert_eq!(first, hash("Subject contains \"x\" -> NotNew"));
    assert_ne!(first, hash("Subject contains \"y\" -> NotNew"));
}

#[test]
fn oversized_items_and_token_floods_are_bounded() {
    let list = |count: usize| (0..count).map(|i| format!("\"{i}\"")).collect::<Vec<_>>().join(",");
    let result = convert(&format!("Subject contains any of {{{}}} -> NotNew", list(30_000)));
    assert!(result.rules.is_empty());
    assert_eq!(result.unsupported[0].reason.code, RuleTooLarge);
    let result = convert(&format!("Subject contains any of {{{}}} -> NotNew", list(6_000)));
    assert!(result.rules.is_empty());
    assert_eq!(result.unsupported[0].reason.argument.as_deref(), Some("list too long"));
}

#[test]
fn pasted_text_converts_with_safe_defaults() {
    let text = r##"define list Spam = { "viagra", 'casino' }

        [Name="Boss", Account="home pop"]
        From contains "boss@example.com" -> Color(#FF8800), NotNew

        [Name="Junk"]
        Subject or Message contains any of $Spam -> MarkForDelete

        [Name="Run"]
        Subject contains "x" -> Open("calc.exe")"##;
    let result = convert(text);
    assert!(result.notices.iter().all(|n| n.severity != ImportNoticeSeverity::Error));
    let find = |name| &result.rules.iter().find(|r| r.rule.name == name).unwrap().rule;
    let boss = find("Boss");
    assert_eq!(boss.account_scope, [home().id]);
    assert_eq!(kinds(boss), [RuleActionKind::Highlight, RuleActionKind::SuppressNotification]);
    assert_eq!(boss.actions[0].argument.as_deref(), Some("#FF8800"));
    let junk = find("Junk");
    assert_eq!(kinds(junk), [RuleActionKind::MarkForDeletion]);
    assert!(evaluator::needs_body(junk));
    for draft in &result.rules {
        assert_eq!(draft.rule.mode, RuleExecutionMode::Simulation);
        assert!(!draft.rule.destructive_actions_authorized);
    }
    // A rule that would start a program is never imported as executable.
    assert!(result.unsupported.iter().any(|u| u.name == "Run"));
}

#[test]
fn pasted_text_over_the_size_limit_is_refused() {
    let result = PopManRuleTextConverter.convert_popman_rules(&"x".repeat(MAX_RULE_TEXT_LENGTH + 1), &[]);
    assert!(result.rules.is_empty());
    assert_eq!(result.notices.iter().map(|n| n.code).collect::<Vec<_>>(), [SourceFileTooLarge]);
}
