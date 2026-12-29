use mailmonitor_security::redaction::{MARKER, RedactionOptions, mask_email_address, redact, redact_with};

fn assert_hidden(cases: &[(&str, &str)], with_marker: bool) {
    for (input, secret) in cases {
        let result = redact(input);
        assert!(!result.contains(secret), "{input} -> {result}");
        assert!(!with_marker || result.contains(MARKER), "{input} -> {result}");
    }
}

#[test]
fn authorization_credentials_are_redacted() {
    assert_hidden(
        &[
            ("Authorization: Bearer ya29.A0ARrdaM-secretvalue", "ya29.A0ARrdaM-secretvalue"),
            ("Proxy-Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA=="),
            ("authorization=Bearer abcdef123456", "abcdef123456"),
            ("{\"Authorization\": \"Bearer tok_123456789\"}", "tok_123456789"),
            ("sending Bearer eyJ0eXAiOiJKV1QifQ.eyJzdWIiOiIxIn0.c2ln to graph", "eyJ0eXAiOiJKV1QifQ"),
            ("header Basic dXNlcjpwYXNz was sent", "dXNlcjpwYXNz"),
        ],
        true,
    );
}

#[test]
fn strings_that_look_like_a_jwt_are_redacted() {
    for input in [
        "eyJhbGciOiJSUzI1NiIsImtpZCI6IjEifQ.eyJhdWQiOiJodHRwczovL2dyYXBoIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c",
        "token: eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0.",
    ] {
        assert!(!redact(input).contains("eyJ"), "{input}");
    }
}

#[test]
fn url_form_and_key_value_parameters_are_redacted() {
    assert_hidden(
        &[
            ("http://127.0.0.1:5000/cb?code=SplxlOBeZQQYbYS6WxSbIA&state=xyz", "SplxlOBeZQQYbYS6WxSbIA"),
            ("grant_type=refresh_token&refresh_token=1//0gAbCdEf&client_id=abc", "1//0gAbCdEf"),
            ("client_secret=GOCSPX-abcdef&code_verifier=dBjftJeZ4CVP", "GOCSPX-abcdef"),
            ("client_secret=GOCSPX-abcdef&code_verifier=dBjftJeZ4CVP", "dBjftJeZ4CVP"),
            ("https://host/?ACCESS_TOKEN=xyz987&x=1", "xyz987"),
            ("password=hunter2", "hunter2"),
            ("pwd = 'hunter2'", "hunter2"),
            ("passwd=hunter2;user=bob", "hunter2"),
            ("assertion=abc.def.ghi", "abc.def.ghi"),
            ("token=0123456789abcdef", "0123456789abcdef"),
            ("secret=s3cr3t", "s3cr3t"),
            ("client_secret: s3cr3tvalue", "s3cr3tvalue"),
            ("Password: hunter2", "hunter2"),
        ],
        false,
    );
}

#[test]
fn cookies_api_keys_and_session_identifiers_are_redacted() {
    assert_hidden(
        &[
            ("Cookie: SESSIONID=abc123def; theme=dark", "abc123def"),
            ("Cookie: SESSIONID=abc123def; theme=dark", "theme=dark"),
            ("Set-Cookie: sid=abc123; HttpOnly; Expires=Wed, 21 Oct 2026 07:28:00 GMT", "abc123"),
            ("{\"Cookie\": \"sid=abc123\"}", "abc123"),
            ("x-api-token=abc987", "abc987"),
            ("X-Api-Token: abc987", "abc987"),
            ("x-goog-api-key: AIzaSyA-1234", "AIzaSyA-1234"),
            ("api_key=k3y-value", "k3y-value"),
            ("https://host/v1?apikey=k3y-value&x=1", "k3y-value"),
            ("api-key=k3y-value", "k3y-value"),
            ("Api-Key: k3y-value", "k3y-value"),
            ("session=s-123456", "s-123456"),
            ("sessionid=s-123456", "s-123456"),
            ("sid=s-123456", "s-123456"),
        ],
        true,
    );
}

#[test]
fn internationalized_addresses_are_masked() {
    for (input, personal) in [
        ("jan@příklad.cz", "příklad"),
        ("Mail from jiří@example.cz arrived", "jiří"),
        ("žofie.nováková@firma.cz", "nováková"),
        ("user@xn--pklad-zsa96e.cz", "xn--pklad-zsa96e"),
    ] {
        let result = redact(input);
        assert!(!result.contains(personal), "{result}");
        assert!(result.contains("***@"), "{result}");
    }
    assert_eq!(redact("Od jiří@příklad.cz"), "Od j***@p***.cz");
}

#[test]
fn other_url_parameters_are_kept() {
    let result = redact("GET /callback?code=abc123def&state=opaque-state HTTP/1.1");
    assert!(result.contains("code=[REDACTED]"), "{result}");
    assert!(result.contains("state=opaque-state"), "{result}");
}

#[test]
fn json_properties_are_redacted() {
    assert_hidden(
        &[
            ("{\"access_token\":\"ya29.a0AfH6SM\",\"expires_in\":3599,\"token_type\":\"Bearer\"}", "ya29.a0AfH6SM"),
            ("{ \"refresh_token\" : \"1//09abc\" }", "1//09abc"),
            ("{\"id_token\":\"eyJ0eXAi.x.y\"}", "eyJ0eXAi"),
            ("{\"Password\":\"p\\\"ss\"}", "p\\\"ss"),
            ("{\"code\":12345678}", "12345678"),
        ],
        false,
    );
}

#[test]
fn cookie_values_are_redacted_completely() {
    assert_hidden(
        &[
            ("Cookie: theme=\"dark mode\"; sid=abc123secret", "abc123secret"),
            ("Cookie: pref=\"a\"; SESSIONID=abc123secret; csrftoken=zz9secret", "abc123secret"),
            ("Cookie: pref=\"a\"; SESSIONID=abc123secret; csrftoken=zz9secret", "zz9secret"),
            ("Set-Cookie: auth=\"tok en\"; Path=/; HttpOnly", "tok en"),
            ("Set-Cookie: a=1, b=abc123secret; Secure", "abc123secret"),
            ("request cookie=sid=abc123secret; other=1", "abc123secret"),
            ("{\"Cookie\": \"pref=\\\"x\\\"; sid=abc123secret\", \"status\": 200}", "abc123secret"),
            ("{\"Set-Cookie\": [\"sid=abc123secret; HttpOnly\", \"b=zz9secret\"]}", "abc123secret"),
            ("{\"Set-Cookie\": [\"sid=abc123secret; HttpOnly\", \"b=zz9secret\"]}", "zz9secret"),
            ("\"{\\\"Cookie\\\":\\\"sid=abc123secret\\\"}\"", "abc123secret"),
        ],
        true,
    );
}

#[test]
fn cookie_redaction_stops_at_the_end_of_the_line_and_keeps_other_json_properties() {
    assert_eq!(redact("Cookie: a=\"1\"; sid=abc\r\nHost: imap.example.com"), "Cookie: [REDACTED]\r\nHost: imap.example.com");
    assert_eq!(
        redact("{\"cookie\": \"a=\\\"1\\\"; sid=abc\", \"status\": 200}"),
        "{\"cookie\": \"[REDACTED]\", \"status\": 200}"
    );
}

#[test]
fn camel_case_secret_names_are_redacted_in_every_form() {
    assert_hidden(
        &[
            ("accessToken=ya29.secretvalue", "ya29.secretvalue"),
            ("refreshToken = 1//0gsecret", "1//0gsecret"),
            ("idToken=abc.def.secret", "abc.def.secret"),
            ("clientSecret=GOCSPX-secret", "GOCSPX-secret"),
            ("sessionId=s-123456secret", "s-123456secret"),
            ("apiKey=k3y-secret", "k3y-secret"),
            ("codeVerifier=dBjftJeZ4secret", "dBjftJeZ4secret"),
            ("AccessToken: ya29.secretvalue", "ya29.secretvalue"),
            ("refreshToken: 1//0gsecret", "1//0gsecret"),
            ("idToken: abc.def.secret", "abc.def.secret"),
            ("clientSecret: GOCSPX-secret", "GOCSPX-secret"),
            ("sessionId: s-123456secret", "s-123456secret"),
            ("session_id: s-123456secret", "s-123456secret"),
            ("Session-Id: s-123456secret", "s-123456secret"),
            ("apiKey: k3y-secret", "k3y-secret"),
            ("codeVerifier: dBjftJeZ4secret", "dBjftJeZ4secret"),
            ("{\"accessToken\":\"ya29.secretvalue\",\"expiresIn\":3599}", "ya29.secretvalue"),
            ("{\"refreshToken\": \"1//0gsecret\"}", "1//0gsecret"),
            ("{\"idToken\":\"abc.def.secret\"}", "abc.def.secret"),
            ("{\"clientSecret\":\"GOCSPX-secret\"}", "GOCSPX-secret"),
            ("{\"sessionId\":\"s-123456secret\"}", "s-123456secret"),
            ("{\"apiKey\":\"k3y-secret\"}", "k3y-secret"),
            ("{\"codeVerifier\":\"dBjftJeZ4secret\"}", "dBjftJeZ4secret"),
        ],
        true,
    );
}

#[test]
fn prose_that_mentions_secret_names_is_unchanged() {
    for text in [
        "The session ended after 30 minutes.",
        "Session: ended by the server",
        "token count: 1200",
        "The access token expired; requesting a new one.",
        "Refresh token rotation is enabled.",
        "tokenCount=12 sessionCount=3 apiVersion=2",
        "{\"tokenType\":\"Bearer\",\"expiresIn\":3599,\"sessionState\":\"active\"}",
        "The client secret is not used by public clients.",
        "Accept cookies? The cookie banner was dismissed.",
    ] {
        assert_eq!(redact(text), text);
    }
}

#[test]
fn json_redaction_keeps_other_properties() {
    let result = redact("{\"access_token\":\"abc\",\"expires_in\":3599,\"scope\":\"IMAP.AccessAsUser.All\"}");
    for part in ["\"access_token\":\"[REDACTED]\"", "\"expires_in\":3599", "IMAP.AccessAsUser.All"] {
        assert!(result.contains(part), "{result}");
    }
}

#[test]
fn mail_protocol_credentials_are_redacted() {
    assert_hidden(
        &[
            ("A001 LOGIN jdoe hunter2", "hunter2"),
            ("C: A001 LOGIN \"jdoe\" \"p a s s\"", "p a s s"),
            ("PASS hunter2", "hunter2"),
            ("C: PASS my secret pass", "my secret pass"),
            ("A002 AUTHENTICATE XOAUTH2 dXNlcj1qb2huQGV4YW1wbGUuY29tAWF1dGg9QmVhcmVyIHlhMjkAAQ==", "dXNlcj1qb2hu"),
            ("AUTH PLAIN AGpkb2UAaHVudGVyMg==", "AGpkb2UAaHVudGVyMg=="),
            ("C: dXNlcj1qb2huQGV4YW1wbGUuY29tAWF1dGg9QmVhcmVyIHlhMjk=", "dXNlcj1qb2hu"),
            ("APOP mrose c4c9334bac560ecc979e58001b3e22fb", "c4c9334bac560ecc979e58001b3e22fb"),
        ],
        false,
    );
}

#[test]
fn user_information_in_an_address_is_redacted() {
    let result = redact("connecting to imaps://bob:s3cret@imap.example.com:993/");
    assert!(!result.contains("s3cret"), "{result}");
    assert!(result.contains("imap.example.com:993"), "{result}");
}

#[test]
fn a_protocol_log_only_loses_its_credentials() {
    let log = "S: * OK IMAP4rev1 ready\r\nC: A1 LOGIN bob hunter2\r\nS: A1 OK LOGIN completed\r\nC: A2 SELECT INBOX";
    let result = redact(log);
    assert!(!result.contains("hunter2"), "{result}");
    assert!(result.contains("S: * OK IMAP4rev1 ready"), "{result}");
    assert!(result.contains("C: A2 SELECT INBOX"), "{result}");
}

#[test]
fn mask_email_address_masks_local_part_and_domain() {
    for (input, expected) in [
        ("john.doe@example.com", "j***@e***.com"),
        ("a@b.org", "a***@b***.org"),
        ("x@localhost", "x***@l***"),
        ("not-an-address", "***"),
        ("@example.com", "***"),
        ("", ""),
    ] {
        assert_eq!(mask_email_address(input), expected);
    }
}

#[test]
fn addresses_are_masked_unless_allowed() {
    let text = "Synced account john.doe@example.com successfully";
    let allowed = RedactionOptions { allow_email_addresses: true };
    assert_eq!(redact(text), "Synced account j***@e***.com successfully");
    assert_eq!(redact_with(text, allowed), text);

    let result = redact_with("user=john@example.com password=hunter2", allowed);
    assert!(result.contains("john@example.com"));
    assert!(!result.contains("hunter2"));
}

#[test]
fn normal_text_is_unchanged() {
    for text in [
        "Sync of folder INBOX finished: 12 new, 3 deleted.",
        "The error code: 42 was returned by the server.",
        "error_code=42 status=retry",
        "Please login to continue.",
        "The bearer of bad news.",
        "Basic authentication is disabled for this tenant.",
        "tokenizer=fast mode=strict",
        "Connected to imap.example.com:993 using TLS 1.3",
        "The password field is required.",
        "Version 1.2.3 released",
        "http://example.com/path?page=2&sort=asc",
        "Accept cookies? session_count=3 primary-key: id",
        "Přijato 12 zpráv ve složce Doručená pošta.",
    ] {
        assert_eq!(redact(text), text);
    }
    assert_eq!(redact(""), "");
}

#[test]
fn huge_and_pathological_input_never_leaks_a_secret() {
    let huge = format!("{} password=hunter2 {}", "a".repeat(500_000), "a@b.".repeat(50_000));
    assert!(!redact(&huge).contains("hunter2"));
}
