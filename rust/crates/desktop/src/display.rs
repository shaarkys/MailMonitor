//! Localized texts for domain values (port of `DisplayFormat`).

use crate::{
    locale,
    strings::{find, tr, trf},
};
use chrono::{DateTime, Utc};
use mailmonitor_application::sync::try_parse_last_error;
use mailmonitor_core::{
    accounts::{AccessMode, AccountConnectionState, AuthenticationKind, AuthenticationStatus, MailProtocol, TransportSecurity},
    providers::{MessageOperationKind, OperationState, ProviderErrorCategory},
};
use mailmonitor_security::text::clean_single_line;

/// Size in the largest fitting unit, with a "~" when it is only approximate.
pub fn size(bytes: Option<i64>, approximate: bool) -> String {
    size_with(bytes, approximate, locale::decimal_separator())
}

fn size_with(bytes: Option<i64>, approximate: bool, separator: &str) -> String {
    const KB: f64 = 1024.0;
    let Some(value) = bytes.filter(|b| *b >= 0) else { return String::new() };
    let number = |divisor: f64, decimals: usize| {
        let scale = 10f64.powi(decimals as i32);
        // Banker's rounding, as Math.Round does.
        locale::number((value as f64 / divisor * scale).round_ties_even() / scale, decimals, separator)
    };
    let text = match value {
        0..1024 => trf("Size_Bytes", &[&value.to_string()]),
        1024..1_048_576 => trf("Size_Kilobytes", &[&number(KB, usize::from(value < 10 * 1024))]),
        1_048_576..1_073_741_824 => trf("Size_Megabytes", &[&number(KB * KB, 1)]),
        _ => trf("Size_Gigabytes", &[&number(KB * KB * KB, 1)]),
    }
    .replace(' ', "\u{a0}");
    if approximate { format!("~{text}") } else { text }
}

pub fn date_time(utc: Option<DateTime<Utc>>) -> String {
    utc.map(locale::date_time).unwrap_or_default()
}

pub fn date_time_or_never(utc: Option<DateTime<Utc>>) -> String {
    utc.map(locale::date_time).unwrap_or_else(|| tr("Common_Never").into())
}

pub fn protocol(value: MailProtocol) -> &'static str {
    tr(match value {
        MailProtocol::Imap => "Protocol_Imap",
        MailProtocol::Pop3 => "Protocol_Pop3",
        MailProtocol::MicrosoftGraph => "Protocol_MicrosoftGraph",
        MailProtocol::GmailApi => "Protocol_GmailApi",
        MailProtocol::Mock => "Protocol_Mock",
    })
}

pub fn transport_security(value: TransportSecurity) -> &'static str {
    tr(match value {
        TransportSecurity::ImplicitTls => "Security_ImplicitTls",
        TransportSecurity::StartTlsRequired => "Security_StartTls",
    })
}

pub fn authentication_kind(value: AuthenticationKind) -> &'static str {
    tr(match value {
        AuthenticationKind::Password => "AuthKind_Password",
        AuthenticationKind::AppPassword => "AuthKind_AppPassword",
        AuthenticationKind::OAuth2 => "AuthKind_OAuth2",
        AuthenticationKind::None => "AuthKind_None",
    })
}

pub fn connection_state(value: AccountConnectionState) -> &'static str {
    tr(match value {
        AccountConnectionState::Idle => "State_Idle",
        AccountConnectionState::Synchronizing => "State_Synchronizing",
        AccountConnectionState::Error => "State_Error",
        AccountConnectionState::Paused => "State_Paused",
        AccountConnectionState::Disabled => "State_Disabled",
        AccountConnectionState::Unknown => "State_Unknown",
    })
}

pub fn authentication(value: AuthenticationStatus) -> &'static str {
    tr(match value {
        AuthenticationStatus::Valid => "Auth_Valid",
        AuthenticationStatus::InteractionRequired => "Auth_InteractionRequired",
        AuthenticationStatus::BlockedByPolicy => "Auth_BlockedByPolicy",
        AuthenticationStatus::CredentialStoreUnavailable => "Auth_CredentialStoreUnavailable",
        AuthenticationStatus::Unknown => "Auth_Unknown",
    })
}

pub fn access_mode(value: AccessMode) -> &'static str {
    tr(if value == AccessMode::Manage { "AccessMode_Manage" } else { "AccessMode_ReadOnly" })
}

pub fn operation_kind(value: MessageOperationKind) -> &'static str {
    tr(match value {
        MessageOperationKind::MarkRead => "Operation_MarkRead",
        MessageOperationKind::MarkUnread => "Operation_MarkUnread",
        MessageOperationKind::Flag => "Operation_Flag",
        MessageOperationKind::Unflag => "Operation_Unflag",
        MessageOperationKind::MoveToTrash => "Operation_MoveToTrash",
        MessageOperationKind::DeletePermanently => "Operation_DeletePermanently",
        MessageOperationKind::RestoreFromTrash => "Operation_RestoreFromTrash",
        MessageOperationKind::Archive => "Operation_Archive",
        MessageOperationKind::ReportSpam => "Operation_ReportSpam",
        MessageOperationKind::MoveToFolder => "Operation_MoveToFolder",
    })
}

pub fn operation_state(value: OperationState) -> &'static str {
    tr(match value {
        OperationState::Pending => "OperationState_Pending",
        OperationState::Confirmed => "OperationState_Confirmed",
        OperationState::Failed => "OperationState_Failed",
        OperationState::Ambiguous => "OperationState_Ambiguous",
        OperationState::Rejected => "OperationState_Rejected",
    })
}

pub fn operation_status(kind: Option<MessageOperationKind>, state: Option<OperationState>) -> String {
    match (kind, state) {
        (_, None) => String::new(),
        (None, Some(state)) => operation_state(state).into(),
        (Some(kind), Some(state)) => format!("{}: {}", operation_kind(kind), operation_state(state)),
    }
}

pub fn error_category(value: ProviderErrorCategory) -> &'static str {
    find(&format!("Error_Category_{value:?}")).unwrap_or_else(|| tr("Error_Category_Unknown"))
}

/// Short text for the stored error of an account ("Category: detail").
pub fn account_error(last_error: Option<&str>) -> &'static str {
    match last_error.filter(|e| !e.trim().is_empty()) {
        None => "",
        Some(error) => {
            error_category(try_parse_last_error(Some(error)).map_or(ProviderErrorCategory::Unknown, |(category, _)| category))
        }
    }
}

pub fn account_error_with_detail(last_error: Option<&str>) -> String {
    let summary = account_error(last_error);
    let Some(error) = last_error.filter(|_| !summary.is_empty()) else { return String::new() };
    let detail = try_parse_last_error(Some(error)).map_or_else(|| error.to_owned(), |(_, detail)| detail);
    let detail = clean_single_line(&detail, 300);
    if detail.is_empty() { summary.into() } else { trf("Error_WithDetail", &[summary, &detail]) }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};

    #[test]
    fn sizes_use_the_largest_fitting_unit() {
        let _guard = test_language(Language::English);
        for (bytes, expected) in [
            (0, "0\u{a0}B"),
            (1023, "1023\u{a0}B"),
            (1536, "1.5\u{a0}kB"),
            (20 * 1024, "20\u{a0}kB"),
            (5 * 1024 * 1024 + 300 * 1024, "5.3\u{a0}MB"),
            (3 * 1024 * 1024 * 1024, "3\u{a0}GB"),
        ] {
            let text = size_with(Some(bytes), false, ".");
            assert_eq!(text.to_lowercase(), expected.to_lowercase(), "{bytes}");
        }
        assert_eq!(size(None, true), "");
        assert_eq!(size(Some(-1), false), "");
        assert!(size(Some(5), true).starts_with('~'));
    }

    #[test]
    fn stored_errors_show_their_category() {
        let _guard = test_language(Language::English);
        assert_eq!(account_error(None), "");
        assert_eq!(account_error(Some("something else")), tr("Error_Category_Unknown"));
        assert_eq!(account_error(Some("TlsFailure: bad certificate")), tr("Error_Category_TlsFailure"));
        assert!(account_error_with_detail(Some("TlsFailure: bad certificate")).contains("bad certificate"));
        assert_eq!(operation_status(None, None), "");
        assert!(operation_status(Some(MessageOperationKind::Flag), Some(OperationState::Failed)).contains(": "));
    }

    #[test]
    fn every_error_category_has_a_text() {
        use ProviderErrorCategory::*;
        for category in
            [Network, TlsFailure, AuthenticationFailed, PolicyBlocked, Throttled, Protocol, NotFound, NotSupported, LimitExceeded]
        {
            assert!(find(&format!("Error_Category_{category:?}")).is_some(), "{category:?}");
        }
    }
}
