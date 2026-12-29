//! Hardened parser for the Thunderbird `clientConfig version="1.1"` format. The input is untrusted: DTDs are refused,
//! the size is limited, plaintext entries are dropped and the `oAuth2` element is ignored by design.
use mailmonitor_core::{
    account_setup::{DiscoveryStepDetail, email},
    accounts::{MailProtocol, TransportSecurity},
};
use roxmltree::{Document, Node};

pub const MAX_DOCUMENT_CHARACTERS: usize = 256 * 1024;
pub const MAX_SERVERS_INSPECTED: usize = 32;
const MAX_AUTHENTICATION_ENTRIES: usize = 16;
const MAX_TEMPLATE_LENGTH: usize = 256;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AutoconfigServer {
    pub protocol: MailProtocol,
    pub host: String,
    pub port: u16,
    pub security: TransportSecurity,
    /// `password-cleartext` or its old name `plain`; sent only inside TLS.
    pub password: bool,
    /// Usable only when the OAuth registry knows the host.
    pub oauth2: bool,
    pub user_name_template: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct AutoconfigDocument {
    pub servers: Vec<AutoconfigServer>,
    /// Without duplicates.
    pub warnings: Vec<DiscoveryStepDetail>,
}
impl AutoconfigDocument {
    fn warn(&mut self, warning: DiscoveryStepDetail) {
        if !self.warnings.contains(&warning) {
            self.warnings.push(warning);
        }
    }
}

/// `Err` holds the reason why the whole document is refused.
pub fn parse(xml: &str, email_domain: &str) -> Result<AutoconfigDocument, DiscoveryStepDetail> {
    // The parser refuses DTDs as well; this check gives the precise reason.
    let lower = xml.to_ascii_lowercase();
    if lower.contains("<!doctype") || lower.contains("<!entity") {
        return Err(DiscoveryStepDetail::DtdProhibited);
    }
    if xml.encode_utf16().count() > MAX_DOCUMENT_CHARACTERS {
        return Err(DiscoveryStepDetail::InvalidXml);
    }
    let document = Document::parse(xml).map_err(|_| DiscoveryStepDetail::InvalidXml)?;
    let root = document.root_element();
    if root.tag_name().name() != "clientConfig" {
        return Err(DiscoveryStepDetail::InvalidXml);
    }

    let mut result = AutoconfigDocument::default();
    let mut saw_provider = false;
    let mut inspected = 0;
    // Elements inside an inspected server are not visited again.
    let mut skip_until = 0;
    for node in root.descendants().skip(1).filter(Node::is_element) {
        if node.range().start < skip_until {
            continue;
        }
        match node.tag_name().name() {
            "emailProvider" => saw_provider = true,
            "oAuth2" => result.warn(DiscoveryStepDetail::DiscoveredOAuthIgnored),
            "incomingServer" if saw_provider => {
                inspected += 1;
                if inspected > MAX_SERVERS_INSPECTED {
                    break;
                }
                skip_until = node.range().end;
                let raw = RawServer::read(node).ok_or(DiscoveryStepDetail::InvalidXml)?;
                if let Some(server) = convert(node.attribute("type"), raw, email_domain, &mut result) {
                    result.servers.push(server);
                }
            }
            _ => {}
        }
    }
    if saw_provider { Ok(result) } else { Err(DiscoveryStepDetail::InvalidXml) }
}

#[derive(Default)]
struct RawServer {
    host_name: Option<String>,
    port: Option<String>,
    socket_type: Option<String>,
    user_name: Option<String>,
    authentication: Vec<String>,
}
impl RawServer {
    /// `None` when an element that must contain only text has child elements.
    fn read(server: Node) -> Option<Self> {
        let mut raw = Self::default();
        for child in server.children().filter(Node::is_element) {
            match child.tag_name().name() {
                "hostname" => raw.host_name = Some(text(child)?),
                "port" => raw.port = Some(text(child)?),
                "socketType" => raw.socket_type = Some(text(child)?),
                "username" => raw.user_name = Some(text(child)?),
                "authentication" if raw.authentication.len() < MAX_AUTHENTICATION_ENTRIES => {
                    raw.authentication.push(text(child)?);
                }
                _ => {}
            }
        }
        Some(raw)
    }
}

fn text(element: Node) -> Option<String> {
    if element.children().any(|c| c.is_element()) {
        return None;
    }
    let text: String = element.children().filter(Node::is_text).filter_map(|c| c.text()).collect();
    Some(text.trim().to_owned())
}

fn convert(kind: Option<&str>, raw: RawServer, domain: &str, result: &mut AutoconfigDocument) -> Option<AutoconfigServer> {
    let protocol = match kind.unwrap_or_default().trim().to_ascii_lowercase().as_str() {
        "imap" => MailProtocol::Imap,
        "pop3" => MailProtocol::Pop3,
        // Exchange, JMAP and other types are not supported; skipped silently.
        _ => return None,
    };
    let security = match raw.socket_type.unwrap_or_default().to_ascii_uppercase().as_str() {
        "SSL" => TransportSecurity::ImplicitTls,
        "STARTTLS" => TransportSecurity::StartTlsRequired,
        "PLAIN" => {
            result.warn(DiscoveryStepDetail::PlainSocketDropped);
            return None;
        }
        _ => {
            result.warn(DiscoveryStepDetail::InvalidServerDropped);
            return None;
        }
    };
    let host = raw.host_name.and_then(|h| email::normalize_host_name(&h.replace("%EMAILDOMAIN%", domain)));
    let port = raw.port.filter(|p| p.bytes().all(|b| b.is_ascii_digit())).and_then(|p| p.parse::<u16>().ok()).filter(|p| *p > 0);
    let (Some(host), Some(port)) = (host, port) else {
        result.warn(DiscoveryStepDetail::InvalidServerDropped);
        return None;
    };
    let (mut password, mut oauth2) = (false, false);
    for method in &raw.authentication {
        match method.to_ascii_lowercase().as_str() {
            "password-cleartext" | "plain" => password = true,
            "oauth2" => oauth2 = true,
            // password-encrypted, NTLM, GSSAPI, client-IP-address, TLS-client-cert, none.
            _ => result.warn(DiscoveryStepDetail::UnsupportedAuthenticationDropped),
        }
    }
    if !password && !oauth2 {
        result.warn(DiscoveryStepDetail::InvalidServerDropped);
        return None;
    }
    let user_name_template = raw
        .user_name
        .filter(|t| !t.is_empty() && t.encode_utf16().count() <= MAX_TEMPLATE_LENGTH && !t.chars().any(char::is_control));
    Some(AutoconfigServer { protocol, host, port, security, password, oauth2, user_name_template })
}

#[cfg(test)]
mod tests {
    use super::super::test_support::{document, server, server_with};
    use super::*;
    use DiscoveryStepDetail::*;

    #[test]
    fn parses_imap_and_pop3_entries() {
        let xml = document(&[
            server_with("imap", "imap.example.com", 993, "SSL", "password-cleartext", "%EMAILLOCALPART%"),
            server("pop3", "pop.example.com", 110, "STARTTLS"),
        ]);
        let result = parse(&xml, "example.com").unwrap();
        assert!(result.warnings.is_empty());
        assert_eq!(
            result.servers[0],
            AutoconfigServer {
                protocol: MailProtocol::Imap,
                host: "imap.example.com".into(),
                port: 993,
                security: TransportSecurity::ImplicitTls,
                password: true,
                oauth2: false,
                user_name_template: Some("%EMAILLOCALPART%".into()),
            }
        );
        assert_eq!(result.servers[1].protocol, MailProtocol::Pop3);
        assert_eq!(result.servers[1].security, TransportSecurity::StartTlsRequired);
        assert_eq!(result.servers.len(), 2);
    }

    #[test]
    fn plain_socket_entries_are_dropped_with_a_warning() {
        let xml = document(&[server("imap", "imap.example.com", 143, "plain"), server("imap", "imap.example.com", 993, "SSL")]);
        let result = parse(&xml, "example.com").unwrap();
        assert_eq!(result.servers.iter().map(|s| s.port).collect::<Vec<_>>(), [993]);
        assert!(result.warnings.contains(&PlainSocketDropped));
    }

    #[test]
    fn dtd_and_external_entities_are_rejected() {
        for xml in [
            r#"<?xml version="1.0"?><!DOCTYPE clientConfig [<!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">]><clientConfig><emailProvider><incomingServer type="imap"><hostname>&xxe;</hostname></incomingServer></emailProvider></clientConfig>"#,
            r#"<?xml version="1.0"?><!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;&lol;">]><clientConfig><emailProvider>&lol2;</emailProvider></clientConfig>"#,
            r#"<?xml version="1.0"?><!doctype clientConfig SYSTEM "https://attacker.example/x.dtd"><clientConfig/>"#,
        ] {
            assert_eq!(parse(xml, "example.com"), Err(DtdProhibited));
        }
    }

    #[test]
    fn oversized_documents_are_rejected() {
        let padding = format!("<domain>{}", " ".repeat(MAX_DOCUMENT_CHARACTERS));
        let xml = document(&[server("imap", "imap.example.com", 993, "SSL")]).replace("<domain>", &padding);
        assert_eq!(parse(&xml, "example.com"), Err(InvalidXml));
    }

    #[test]
    fn malformed_or_foreign_documents_are_invalid() {
        for xml in [
            "<clientConfig><emailProvider><incomingServer type=\"imap\">",
            "<html><body>not autoconfig</body></html>",
            "<clientConfig version=\"1.1\"></clientConfig>",
            "",
            "<clientConfig><emailProvider>&unknown;</emailProvider></clientConfig>",
        ] {
            assert_eq!(parse(xml, "example.com"), Err(InvalidXml), "{xml}");
        }
    }

    #[test]
    fn deeply_nested_documents_do_not_exhaust_the_stack() {
        let depth = 37_000;
        let xml = format!(
            "<clientConfig><emailProvider>{}{}</emailProvider></clientConfig>",
            "<a>".repeat(depth),
            "</a>".repeat(depth)
        );
        assert!(xml.len() <= MAX_DOCUMENT_CHARACTERS);
        // On a small stack, as a worker thread may have.
        std::thread::Builder::new()
            .stack_size(256 * 1024)
            .spawn(move || drop(parse(&xml, "example.com")))
            .unwrap()
            .join()
            .unwrap();
    }

    #[test]
    fn invalid_hosts_and_ports_are_dropped() {
        for (host, port) in [
            ("192.0.2.1", 993),
            ("[2001:db8::1]", 993),
            ("user@imap.example.com", 993),
            ("imap.example.com", 0),
            ("imap.example.com", 70000),
            ("localhost", 993),
        ] {
            let result = parse(&document(&[server("imap", host, port, "SSL")]), "example.com").unwrap();
            assert!(result.servers.is_empty(), "{host}:{port}");
            assert!(result.warnings.contains(&InvalidServerDropped));
        }
    }

    #[test]
    fn authentication_mapping_ignores_unsupported_methods_and_oauth_metadata() {
        let two = "OAuth2</authentication><authentication>password-encrypted";
        let xml = document(&[
            server_with("imap", "imap.example.com", 993, "SSL", two, "%EMAILADDRESS%"),
            server_with("pop3", "pop.example.com", 995, "SSL", "NTLM", "%EMAILADDRESS%"),
            "<oAuth2><issuer>attacker.example</issuer><scope>all</scope><authURL>https://attacker.example/a</authURL><tokenURL>https://attacker.example/t</tokenURL></oAuth2>".into(),
        ]);
        let result = parse(&xml, "example.com").unwrap();
        assert_eq!(result.servers.len(), 1);
        assert!(result.servers[0].oauth2 && !result.servers[0].password);
        assert!(result.warnings.contains(&UnsupportedAuthenticationDropped));
        assert!(result.warnings.contains(&DiscoveredOAuthIgnored));
    }

    #[test]
    fn email_domain_placeholder_in_host_is_resolved_and_validated() {
        let result = parse(&document(&[server("imap", "imap.%EMAILDOMAIN%", 993, "SSL")]), "example.com").unwrap();
        assert_eq!(result.servers.iter().map(|s| s.host.as_str()).collect::<Vec<_>>(), ["imap.example.com"]);
    }

    #[test]
    fn unsupported_server_types_are_skipped_silently() {
        let xml = document(&[server("exchange", "mail.example.com", 443, "SSL"), server("imap", "imap.example.com", 993, "SSL")]);
        let result = parse(&xml, "example.com").unwrap();
        assert_eq!(result.servers.len(), 1);
        assert!(result.warnings.is_empty());
    }
}
