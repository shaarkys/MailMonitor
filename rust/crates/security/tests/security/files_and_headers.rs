use mailmonitor_security::{
    content::{
        attachments::{
            FALLBACK_FILE_NAME, MAX_FILE_NAME_LENGTH, has_dangerous_extension, is_potentially_dangerous, sanitize_file_name,
            suggest_eml_file_name,
        },
        headers::{MAX_HEADERS, MAX_LINE_LENGTH, MAX_TOTAL_LENGTH, format_headers},
    },
    text::{clean_multiline, clean_multiline_checked, clean_single_line, escape_invisible, utf16_len},
};

#[test]
fn sanitize_produces_a_safe_component() {
    for (input, expected) in [
        ("report.pdf", "report.pdf"),
        ("../../etc/passwd", "passwd"),
        ("..\\..\\Windows\\System32\\evil.exe", "evil.exe"),
        ("C:\\Windows\\evil.exe", "evil.exe"),
        ("C:evil.exe", "evil.exe"),
        ("\\\\server\\share\\x.txt", "x.txt"),
        ("/absolute/unix/path.sh", "path.sh"),
        ("file.txt:Zone.Identifier", "file.txt"),
        ("file.txt::$DATA", "file.txt"),
        ("a<b>c|d?e*f\".txt", "a_b_c_d_e_f_.txt"),
        ("evil\u{202E}txt.exe", "eviltxt.exe"),
        ("zero\u{200B}width.txt", "zerowidth.txt"),
        ("a\u{0}b\u{7}c.txt", "abc.txt"),
        ("name. . .", "name"),
        ("trailing.txt   ", "trailing.txt"),
        ("multi    space.txt", "multi space.txt"),
        ("..", "attachment.bin"),
        ("...", "attachment.bin"),
        ("", "attachment.bin"),
        ("   ", "attachment.bin"),
        ("\u{202E}", "attachment.bin"),
        ("dir/", "attachment.bin"),
    ] {
        assert_eq!(sanitize_file_name(input), expected, "{input:?}");
    }
    assert_eq!(FALLBACK_FILE_NAME, "attachment.bin");
}

#[test]
fn sanitize_neutralizes_reserved_device_names() {
    for (input, expected) in [
        ("CON", "_CON"),
        ("con.txt", "_con.txt"),
        ("PRN.tar.gz", "_PRN.tar.gz"),
        ("aux", "_aux"),
        ("NUL.", "_NUL"),
        ("COM1.log", "_COM1.log"),
        ("com9", "_com9"),
        ("LPT1.txt", "_LPT1.txt"),
        ("lpt9.doc", "_lpt9.doc"),
        ("CONSOLE.txt", "CONSOLE.txt"),
        ("COM10.txt", "COM10.txt"),
        ("icon.png", "icon.png"),
    ] {
        assert_eq!(sanitize_file_name(input), expected);
    }
}

#[test]
fn sanitize_caps_the_length_and_keeps_the_extension() {
    let result = sanitize_file_name(&format!("{}.pdf", "a".repeat(300)));
    assert_eq!(result.len(), MAX_FILE_NAME_LENGTH);
    assert!(result.ends_with(".pdf"));
}

#[test]
fn sanitize_caps_the_length_between_characters_outside_the_basic_plane() {
    let result = sanitize_file_name(&format!("{}.txt", "\u{1F600}".repeat(100)));
    assert!(utf16_len(&result) <= MAX_FILE_NAME_LENGTH);
    assert!(result.ends_with("\u{1F600}.txt"));
}

#[test]
fn sanitized_names_never_contain_separators_or_colons() {
    for name in ["a/b\\c:d", "\\\\?\\C:\\x", "..\\..\\..", "x:/y", "\u{2215}fake\u{2044}slash.txt"] {
        let result = sanitize_file_name(name);
        assert!(!result.contains(['/', '\\', ':']), "{result}");
        assert_ne!(result, "..");
    }
}

#[test]
fn suggest_eml_file_name_produces_a_safe_name() {
    for (subject, expected) in [
        ("Quarterly report", "Quarterly report.eml"),
        ("Re: Report 1/2", "Re_ Report 1_2.eml"),
        ("CON", "_CON.eml"),
        ("  ", "message.eml"),
        ("", "message.eml"),
        ("Invoice \u{202E}fdp.exe", "Invoice fdp.exe.eml"),
        ("multi\r\nline\tsubject", "multi line subject.eml"),
    ] {
        assert_eq!(suggest_eml_file_name(subject), expected);
    }
    let long = suggest_eml_file_name(&"x".repeat(1000));
    assert!(long.len() <= MAX_FILE_NAME_LENGTH);
    assert!(long.ends_with(".eml"));
}

#[test]
fn dangerous_extensions_are_detected() {
    for name in [
        "setup.exe",
        "screen.SCR",
        "run.js",
        "macro.vbs",
        "go.bat",
        "go.cmd",
        "script.ps1",
        "installer.msi",
        "shortcut.lnk",
        "app.hta",
        "tool.jar",
        "disk.iso",
        "disk.img",
        "letter.docm",
        "sheet.xlsm",
    ] {
        assert!(has_dangerous_extension(name), "{name}");
        assert!(is_potentially_dangerous(name, name), "{name}");
    }
    for name in ["invoice.pdf.exe", "photo.jpg.scr"] {
        assert!(is_potentially_dangerous(name, name), "{name}");
    }
}

#[test]
fn ordinary_files_are_not_dangerous() {
    for name in ["report.pdf", "photo.jpeg", "notes.txt", "archive.tar.gz", "v1.2.docx"] {
        assert!(!is_potentially_dangerous(name, name), "{name}");
    }
}

#[test]
fn an_original_name_disguised_with_a_direction_override_is_dangerous() {
    let original = "invoice\u{202E}fdp.exe";
    assert!(is_potentially_dangerous(&sanitize_file_name(original), original));
}

#[test]
fn headers_are_unfolded_and_control_and_bidi_characters_escaped() {
    let result = format_headers([
        ("Subject", "Hello\r\n world"),
        ("X-Evil", "a\u{7}b\u{202E}c\0d"),
        ("X-Injected", "value\r\nFake-Header: yes"),
    ]);
    let lines: Vec<_> = result.lines().collect();
    assert_eq!(lines.len(), 3);
    assert_eq!(lines[0], "Subject: Hello world");
    assert_eq!(lines[1], "X-Evil: a\\u0007b\\u202Ec\\u0000d");
    assert!(lines[2].starts_with("X-Injected: value\\u000AFake-Header"), "{}", lines[2]);
}

#[test]
fn header_lines_and_their_number_are_limited() {
    let value = "v".repeat(5000);
    let names: Vec<_> = (0..MAX_HEADERS + 10).map(|i| format!("X-H{i}")).collect();
    let result = format_headers(names.iter().map(|name| (name.as_str(), value.as_str())));
    assert!(result.lines().all(|line| utf16_len(line) <= MAX_LINE_LENGTH));
    assert!(utf16_len(&result) <= MAX_TOTAL_LENGTH + 100);
    assert!(result.contains("[further headers omitted]"));
}

#[test]
fn a_header_without_name_and_value_is_shown() {
    assert_eq!(format_headers([("", "")]), "(empty): \n");
}

#[test]
fn clean_multiline_removes_hidden_characters_and_keeps_tabs_and_line_breaks() {
    let input = "a\u{202A}b\u{202E}c\u{2066}d\u{2069}e\u{200B}f\u{200F}g\u{FEFF}h\u{1}i\tj\r\nk\rl\u{7F}";
    assert_eq!(clean_multiline(input, usize::MAX), "abcdefghi\tj\nk\nl");
}

#[test]
fn clean_single_line_collapses_whitespace() {
    assert_eq!(clean_single_line("  a\r\n\tb   c  ", usize::MAX), "a b c");
}

#[test]
fn clean_multiline_reports_truncation_without_splitting_characters() {
    assert_eq!(clean_multiline_checked("ab\u{1F600}cd", 3), ("ab".to_owned(), true));
}

#[test]
fn escape_invisible_makes_hidden_characters_visible() {
    assert_eq!(escape_invisible("a\u{202E}b\nc", usize::MAX), "a\\u202Eb\\u000Ac");
}
