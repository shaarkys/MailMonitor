use super::run_state::WarningCollector;
use crate::internal::{utf16_len, utf16_prefix};
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    messages::{MessageKey, MessageSummary},
    providers::MessageOperationKind,
    rules::{
        MailRule, RuleActionKind, RuleAnnotation, RuleEvaluationResult, RuleEvaluationWarning, RuleWarningKind,
        fingerprint::{sha256_hex, to_upper_invariant},
    },
};

/// Prefix of the synthetic ledger message id of a content identity (a control character never occurs in provider ids).
pub(crate) const CONTENT_IDENTITY_PREFIX: &str = "\u{1}content:";
const MAX_RULE_NAME_LENGTH: usize = 200;
const MAX_SOUND_NAME_LENGTH: usize = 64;

/// Provider-independent identity of a message for the executed-action ledger: a hash of its Message-ID, sender address and
/// subject, which survive a move (new IMAP UID) and a UIDVALIDITY reset. `None` without a Message-ID. Two deliveries of an
/// identical message count as one. The hash is that of the .NET application, whose ledger entries stay valid.
pub fn content_identity(message: &MessageSummary) -> Option<MessageKey> {
    let message_id = message.internet_message_id.as_deref().map(str::trim).filter(|id| !id.is_empty())?;
    let sender = message.from.as_ref().map(|f| to_upper_invariant(f.address.trim())).unwrap_or_default();
    let hash = sha256_hex(&[message_id, &sender, &message.subject].join("\u{1f}"));
    Some(MessageKey::new(message.key.account_id, format!("{CONTENT_IDENTITY_PREFIX}{hash}")))
}

/// The server operation of a rule action; `None` for actions that do not change server state.
pub fn to_operation_kind(kind: RuleActionKind) -> Option<MessageOperationKind> {
    match kind {
        RuleActionKind::Flag => Some(MessageOperationKind::Flag),
        RuleActionKind::MarkRead => Some(MessageOperationKind::MarkRead),
        RuleActionKind::MoveToTrash => Some(MessageOperationKind::MoveToTrash),
        RuleActionKind::MoveToFolder => Some(MessageOperationKind::MoveToFolder),
        RuleActionKind::ReportSpam => Some(MessageOperationKind::ReportSpam),
        RuleActionKind::DeletePermanently => Some(MessageOperationKind::DeletePermanently),
        RuleActionKind::Highlight
        | RuleActionKind::AssignCategory
        | RuleActionKind::SuppressNotification
        | RuleActionKind::PlaySound
        | RuleActionKind::Protect
        | RuleActionKind::MarkForDeletion => None,
    }
}

/// Builds the local annotation from every matching rule, in evaluation order. Highlight and categories of simulation rules
/// are shown (a visible preview), but a rule in simulation never changes what is announced.
pub fn build_annotation(
    key: &MessageKey,
    result: &RuleEvaluationResult,
    rule_set_hash: &str,
    now: DateTime<Utc>,
) -> RuleAnnotation {
    build_annotation_with(key, result, rule_set_hash, now, &mut WarningCollector::default())
}

pub(crate) fn build_annotation_with(
    key: &MessageKey,
    result: &RuleEvaluationResult,
    rule_set_hash: &str,
    now: DateTime<Utc>,
    warnings: &mut WarningCollector,
) -> RuleAnnotation {
    let mut annotation = RuleAnnotation {
        key: key.clone(),
        rule_set_hash: rule_set_hash.to_owned(),
        evaluated_utc: now,
        highlight_color: None,
        categories: vec![],
        matched_rule_ids: vec![],
        matched_rule_names: vec![],
        suppress_notification: false,
        sound_requested: false,
        sound_name: None,
    };
    for rule_match in &result.matches {
        let rule = &rule_match.rule;
        if annotation.matched_rule_ids.len() < RuleAnnotation::MAX_MATCHED_RULES {
            annotation.matched_rule_ids.push(rule.id);
            annotation.matched_rule_names.push(clean_text(&rule.name, MAX_RULE_NAME_LENGTH).unwrap_or_default());
        }
        for action in &rule_match.actions {
            let argument = action.argument.as_deref();
            match action.kind {
                RuleActionKind::Highlight => match try_normalize_color(argument) {
                    Some(color) => {
                        annotation.highlight_color.get_or_insert(color);
                    }
                    None => warnings.add(warning(
                        rule,
                        RuleWarningKind::InvalidAction,
                        "Highlight colour is not in the #RRGGBB format and was ignored.",
                    )),
                },
                RuleActionKind::AssignCategory => {
                    let category = argument.and_then(|a| clean_text(a, RuleAnnotation::MAX_CATEGORY_LENGTH));
                    if let Some(category) = category
                        && annotation.categories.len() < RuleAnnotation::MAX_CATEGORIES
                        && !annotation.categories.iter().any(|c| to_upper_invariant(c) == to_upper_invariant(&category))
                    {
                        annotation.categories.push(category);
                    }
                }
                RuleActionKind::SuppressNotification if !rule_match.is_simulation => annotation.suppress_notification = true,
                RuleActionKind::PlaySound if !rule_match.is_simulation => {
                    annotation.sound_requested = true;
                    if annotation.sound_name.is_none() {
                        annotation.sound_name = argument.and_then(clean_sound_name);
                    }
                }
                _ => {}
            }
        }
    }
    annotation
}

pub(crate) fn warning(rule: &MailRule, kind: RuleWarningKind, message: impl Into<String>) -> RuleEvaluationWarning {
    RuleEvaluationWarning { rule_id: rule.id, rule_name: rule.name.clone(), kind, message: message.into() }
}

/// Accepts "#RRGGBB" or "RRGGBB" and returns "#RRGGBB" in upper case.
pub fn try_normalize_color(value: Option<&str>) -> Option<String> {
    let text = value?.trim();
    let digits = text.strip_prefix('#').unwrap_or(text);
    (digits.len() == 6 && digits.bytes().all(|b| b.is_ascii_hexdigit())).then(|| format!("#{}", digits.to_ascii_uppercase()))
}

/// A sound is referenced by a plain name (letters, digits, space, '.', '_', '-'); paths are never accepted.
fn clean_sound_name(value: &str) -> Option<String> {
    let text = value.trim();
    let valid = !text.is_empty()
        && utf16_len(text) <= MAX_SOUND_NAME_LENGTH
        && text.chars().all(|c| c.is_alphanumeric() || matches!(c, ' ' | '.' | '_' | '-'))
        && !text.contains("..");
    valid.then(|| text.to_owned())
}

/// Replaces control characters, so the text is one line, and truncates to `max_length` UTF-16 units. `None` when blank.
pub(crate) fn clean_text(value: &str, max_length: usize) -> Option<String> {
    let text: String = utf16_prefix(value, max_length).chars().map(|c| if c.is_control() { ' ' } else { c }).collect();
    let text = text.trim();
    (!text.is_empty()).then(|| text.to_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::{accounts::AccountId, messages::MailAddress};

    /// The expected values were computed by the .NET implementation.
    #[test]
    fn content_identity_is_byte_identical_to_the_dotnet_application() {
        let account = AccountId::new_random();
        for (id, sender, subject, hash) in [
            (
                " <id@x> ",
                Some(" Žluť.straße@x.org "),
                "Předmět 😀",
                "37d945524c344fec69714f62994db4391db4889cab38885d5ad5f0e63a0b8b7c",
            ),
            ("<id@x>", None, "", "51aa6b6395eb3709db9c23a7553f79f3b7312174cc178d48c6b6f8b0cbda3bce"),
            ("<id@x>", Some("ıſŉǆ𐐨ΐ@x.org"), "s", "8ac243ae813461ec069ab4d8270ba86ca0f399c384bfafcfbfa2a0aa4067ed8e"),
        ] {
            let mut message = MessageSummary::new(MessageKey::new(account, "1"));
            message.internet_message_id = Some(id.to_owned());
            message.from = sender.map(|a| MailAddress { display_name: None, address: a.to_owned() });
            message.subject = subject.to_owned();
            assert_eq!(content_identity(&message), Some(MessageKey::new(account, format!("\u{1}content:{hash}"))));
            message.internet_message_id = Some("  ".to_owned());
            assert_eq!(content_identity(&message), None);
        }
    }

    #[test]
    fn colors_and_sound_names_are_validated() {
        assert_eq!(try_normalize_color(Some(" ff00aa ")).as_deref(), Some("#FF00AA"));
        assert_eq!(try_normalize_color(Some("#12ab34")).as_deref(), Some("#12AB34"));
        for bad in [None, Some(""), Some("red"), Some("#12345"), Some("##123456"), Some("#GG0000")] {
            assert_eq!(try_normalize_color(bad), None);
        }
        assert_eq!(clean_sound_name(" soft ").as_deref(), Some("soft"));
        for bad in ["", "..", "a..b", "C:\\x.wav", "a/b", &"x".repeat(65)] {
            assert_eq!(clean_sound_name(bad), None);
        }
    }

    #[test]
    fn clean_text_is_one_bounded_line() {
        assert_eq!(clean_text(" a\r\nb ", 10).as_deref(), Some("a  b"));
        assert_eq!(clean_text("ab😀", 3).as_deref(), Some("ab"));
        assert_eq!(clean_text("\u{1}\t", 10), None);
    }
}
