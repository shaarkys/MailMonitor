use super::{
    AttachmentInfo, BodySource, ExtractedLink, FormattedMessage, LinkOrigin, MessageReadError, MessageWarning, SafeMessageView,
    SafeReadOptions,
    attachments::{is_potentially_dangerous, sanitize_file_name, suggest_eml_file_name},
    budget::{Budget, Stop},
    css::{count_remote_references, is_remote_reference},
    html_text::{ConversionLimit, html_to_text},
    html_tokens::{HtmlToken, Tag, attribute, tokenize},
    sanitizer::sanitize,
};
use crate::{
    links::{LinkInspector, MAX_URL_LENGTH, plain_text_urls},
    text::{clean_multiline_checked, clean_single_line, contains_bidi_or_invisible, escape_invisible, truncate_utf16, utf16_len},
};
use mail_parser::{Address, Charset, Encoding, HeaderName, Headers, Mailbox, Message, MessageParser, MessagePart, PartFlags};
use mailmonitor_core::{CancellationToken, agents::*, rules::MessageBodyTextExtractor};
use regex::bytes::Regex;
use std::{
    borrow::Cow,
    collections::{HashMap, HashSet},
    sync::LazyLock,
    time::Duration,
};
use tokio::io::{AsyncRead, AsyncReadExt};
use unicode_properties::{GeneralCategory, UnicodeGeneralCategory};

const MAX_ANCHOR_TEXT_CHARS: usize = 512;
/// A message built to make the formatted page slow must not cost the text as well.
const FORMATTING_TIMEOUT: Duration = Duration::from_secs(3);

/// Turns an untrusted raw message into a display-safe [`SafeMessageView`] (threat model T-MAIL-1 to T-MAIL-5). Plain text is
/// preferred, otherwise the HTML is converted to text. The HTML itself is only handed out rebuilt from an allowlist. Remote
/// resources are counted but never fetched. Size, depth, part count, header length and time are bounded.
#[derive(Clone, Copy, Debug, Default)]
pub struct SafeMessageReader;

impl SafeMessageReader {
    pub fn new() -> Self {
        Self
    }

    /// Blocks for as long as the message takes. Malformed input yields a view with warnings, not an error.
    pub fn read(
        &self,
        raw: &[u8],
        options: &SafeReadOptions,
        cancel: &CancellationToken,
    ) -> Result<SafeMessageView, MessageReadError> {
        self.read_parts(raw, options, cancel, false)
    }

    /// Reads at most `max_input_bytes` from `source` and builds the view on a thread for blocking work. The time limit covers
    /// both.
    pub async fn read_from(
        &self,
        source: impl AsyncRead + Unpin,
        options: SafeReadOptions,
        cancel: &CancellationToken,
    ) -> Result<SafeMessageView, MessageReadError> {
        options.validate()?;
        let started = tokio::time::Instant::now();
        let mut raw = Vec::new();
        let receive = async {
            // One byte more shows that there is more.
            let mut source = source.take((options.max_input_bytes as u64).saturating_add(1));
            source.read_to_end(&mut raw).await.map_err(|error| MessageReadError::Io(error.kind()))
        };
        let receive = async {
            match options.timeout {
                Some(timeout) => tokio::time::timeout(timeout, receive).await.unwrap_or(Err(MessageReadError::TimedOut)),
                None => receive.await,
            }
        };
        tokio::select! {
            biased;
            () = cancel.cancelled() => return Err(MessageReadError::Cancelled),
            result = receive => result?,
        };
        let mut options = options;
        if let Some(timeout) = &mut options.timeout {
            *timeout = timeout.saturating_sub(started.elapsed());
            if timeout.is_zero() {
                return Err(MessageReadError::TimedOut);
            }
        }
        let (reader, cancel) = (*self, cancel.clone());
        tokio::task::spawn_blocking(move || reader.read(&raw, &options, &cancel))
            .await
            .unwrap_or(Err(MessageReadError::Io(std::io::ErrorKind::Other)))
    }

    fn read_parts(
        &self,
        raw: &[u8],
        options: &SafeReadOptions,
        cancel: &CancellationToken,
        text_only: bool,
    ) -> Result<SafeMessageView, MessageReadError> {
        options.validate()?;
        let budget = Budget::new(cancel, options.timeout);
        let purpose = Purpose { text_only, ..Purpose::default() };
        let result = read_view(raw, options, budget, purpose).map(|(view, _)| view);
        let view = result.map_err(|stop| match stop {
            Stop::Cancelled => MessageReadError::Cancelled,
            Stop::TimedOut | Stop::Limit => {
                tracing::warn!(timeout = ?options.timeout, "Message processing exceeded its time limit and was stopped");
                MessageReadError::TimedOut
            }
        })?;
        tracing::debug!(
            body_source = ?view.body_source,
            links = view.links.len(),
            attachments = view.attachments.len(),
            blocked_remote = view.blocked_remote_resources,
            truncated = view.truncated,
            warnings = view.warnings.len(),
            "Message read"
        );
        Ok(view)
    }
}

/// For agents that read a message (ADR 0023). Links and the formatted page are left out.
impl HandoffMessageParser for SafeMessageReader {
    fn body(&self, raw: &[u8], text: bool, attachments: bool) -> Option<HandoffBody> {
        let (cancel, options) = (CancellationToken::new(), handoff_options());
        let budget = Budget::new(&cancel, options.timeout);
        let (view, _) = read_view(raw, &options, budget, Purpose { text_only: true, agent: true, wanted: None }).ok()?;
        if view.warnings.contains(&MessageWarning::Malformed) {
            return None;
        }
        let access = |attachment: &AttachmentInfo| {
            if attachment.is_potentially_dangerous {
                AttachmentAccess::DangerousType
            } else if attachment.approximate_size_bytes.is_some_and(|size| size > MAX_ATTACHMENT_BYTES as u64) {
                AttachmentAccess::TooLarge
            } else {
                AttachmentAccess::Available
            }
        };
        let list = view.attachments.iter().map(|attachment| HandoffAttachment {
            name: attachment.sanitized_file_name.clone(),
            content_type: attachment.content_type.clone(),
            size: attachment.approximate_size_bytes,
            access: access(attachment),
        });
        let more = MessageWarning::TooManyAttachments { max: MAX_ATTACHMENTS };
        Some(HandoffBody {
            text_truncated: text && view.truncated,
            attachments: attachments.then(|| list.collect()),
            attachments_truncated: attachments && view.warnings.contains(&more),
            text: text.then_some(view.plain_text),
        })
    }

    fn attachment(&self, raw: &[u8], index: usize) -> Option<AttachmentFile> {
        let (cancel, options) = (CancellationToken::new(), handoff_options());
        let budget = Budget::new(&cancel, options.timeout);
        let (view, data) =
            read_view(raw, &options, budget, Purpose { text_only: true, agent: true, wanted: Some(index) }).ok()?;
        let attachment = view.attachments.get(index).filter(|a| !a.is_potentially_dangerous)?;
        Some(AttachmentFile {
            name: attachment.sanitized_file_name.clone(),
            content_type: attachment.content_type.clone(),
            data: data?,
        })
    }

    fn message_id(&self, raw: &[u8]) -> Option<String> {
        let message = MessageParser::new().max_depth(1).max_parts(1).parse(raw)?;
        let id = message.headers().all(HeaderName::MessageId).next()?;
        // Some programs encode long ones; read like a text field, as the mail protocols do.
        let field = [b"Subject: ", id.raw_value().trim_ascii(), b"\r\n\r\n"].concat();
        let decoded = MessageParser::new().max_depth(1).max_parts(1).parse(&field)?;
        Some(first_subject(decoded.headers()).to_owned())
    }
}

fn handoff_options() -> SafeReadOptions {
    SafeReadOptions {
        max_input_bytes: MAX_MESSAGE_BYTES,
        max_text_chars: MAX_TEXT_CHARS,
        max_links: 0,
        max_attachments: MAX_ATTACHMENTS,
        ..SafeReadOptions::default()
    }
}

/// Whatever its name says. Larger attachments are not passed on anyway.
fn is_windows_program(part: &MessagePart<'_>) -> bool {
    part.decoded_len() <= MAX_ATTACHMENT_BYTES && {
        let data = part.decoded();
        data.starts_with(b"MZ") && data.contains(&0)
    }
}

/// The type is recognized by the content; what the sender calls it is not trusted. `None` when it is too large.
fn attachment_data(part: &MessagePart<'_>) -> Option<AttachmentData> {
    if part.decoded_len() > MAX_ATTACHMENT_BYTES {
        return None;
    }
    let data = part.decoded();
    let media_type = match &*data {
        [0x89, b'P', b'N', b'G', b'\r', b'\n', 0x1A, b'\n', ..] => Some("image/png"),
        [0xFF, 0xD8, 0xFF, ..] => Some("image/jpeg"),
        [b'G', b'I', b'F', b'8', b'7' | b'9', b'a', ..] => Some("image/gif"),
        [b'R', b'I', b'F', b'F', _, _, _, _, b'W', b'E', b'B', b'P', ..] => Some("image/webp"),
        _ => None,
    };
    if let Some(media_type) = media_type {
        return Some(AttachmentData::Image { media_type, data: data.into_owned() });
    }
    let has_mark = data.starts_with(&[0xFF, 0xFE]) || data.starts_with(&[0xFE, 0xFF]);
    let is_text = part.content_type().is_some_and(|value| value.ctype().eq_ignore_ascii_case("text"));
    let has_charset = part.content_type().is_some_and(|value| value.attribute("charset").is_some());
    // Logs and data files often come as "application/octet-stream".
    let readable = !data.contains(&0) && (is_text || std::str::from_utf8(&data).is_ok());
    if has_mark || readable || (is_text && has_charset) {
        let (text, truncated) = clean_multiline_checked(&text_of(part, false), MAX_TEXT_CHARS);
        return Some(AttachmentData::Text { text, truncated });
    }
    Some(AttachmentData::Other(data.into_owned()))
}

/// The text of a message for rules. Links, attachments and the formatted page are left out.
impl MessageBodyTextExtractor for SafeMessageReader {
    fn extract_plain_text(&self, raw: &[u8], max_chars: usize) -> Option<String> {
        if max_chars == 0 {
            return Some(String::new());
        }
        let options = SafeReadOptions {
            max_input_bytes: raw.len().max(1),
            max_text_chars: max_chars,
            max_links: 0,
            max_attachments: 0,
            timeout: Some(Duration::from_secs(5)),
            ..SafeReadOptions::default()
        };
        self.read_parts(raw, &options, &CancellationToken::new(), true).ok().map(|view| view.plain_text)
    }
}

/// Where a part is in relation to `multipart/alternative`.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Place {
    Outside,
    /// Itself one of several forms of the same content.
    Form,
    /// Belongs to a form that has several parts.
    WithinForm,
}

#[derive(Clone, Copy, Default)]
struct Purpose {
    /// Without links and the formatted page.
    text_only: bool,
    /// For an agent, which may be allowed to get attachments but no text: text of the message is never listed as an attachment.
    agent: bool,
    /// Position of the attachment whose data is needed.
    wanted: Option<usize>,
}

fn read_view(
    raw: &[u8],
    options: &SafeReadOptions,
    budget: Budget<'_>,
    purpose: Purpose,
) -> Result<(SafeMessageView, Option<AttachmentData>), Stop> {
    budget.check()?;
    let truncated = raw.len() > options.max_input_bytes;
    let raw = &raw[..raw.len().min(options.max_input_bytes)];
    let mut view = SafeMessageView { truncated, ..SafeMessageView::default() };
    if truncated {
        view.warnings.push(MessageWarning::InputTruncated { max_bytes: options.max_input_bytes });
    }
    let raw = &*with_utf8_headers(raw);
    let message = MessageParser::new()
        // The message itself counts as a level there.
        .max_depth(options.max_mime_depth.saturating_add(1))
        // One more shows that there are more.
        .max_parts(options.max_parts.saturating_add(1))
        .max_header_size(options.max_header_length.saturating_mul(16))
        .parse(raw);
    let Some(message) = message.filter(|message| has_valid_headers(message, options.max_header_length)) else {
        tracing::info!("Message could not be parsed");
        view.warnings.push(MessageWarning::Malformed);
        return Ok((view, None));
    };
    let (link_keys, pictures) = (HashSet::new(), HashMap::new());
    let mut builder = ViewBuilder { options, budget, view, link_keys, pictures, purpose, more_text: vec![], data: None };
    builder.build(&message)?;
    Ok((builder.view, builder.data))
}

/// Older programs write header fields in their local charset without encoding them. Without any information about it,
/// Windows-1252 at least keeps every character visible.
fn with_utf8_headers(raw: &[u8]) -> Cow<'_, [u8]> {
    static END: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?-u)\r?\n\r?\n").expect("valid pattern"));
    let (headers, body) = raw.split_at(END.find(raw).map_or(raw.len(), |end| end.start()));
    if std::str::from_utf8(headers).is_ok() {
        return Cow::Borrowed(raw);
    }
    let decode = |line: &[u8]| match std::str::from_utf8(line) {
        Ok(line) => line.to_owned(),
        Err(_) => Charset::from_label(b"windows-1252").unwrap_or_default().decode(line).into_owned(),
    };
    let mut converted = headers.split_inclusive(|b| *b == b'\n').map(decode).collect::<String>().into_bytes();
    converted.extend_from_slice(body);
    Cow::Owned(converted)
}

fn date_of(header: mail_parser::Header<'_>) -> Option<chrono::DateTime<chrono::Utc>> {
    if let Some(date) = header.value().as_datetime().filter(mail_parser::DateTime::is_valid) {
        return chrono::DateTime::from_timestamp(date.to_timestamp(), 0);
    }
    // "8 Dec 2026 10:15 GMT": the parser expects seconds before a zone name.
    let text = std::str::from_utf8(header.raw_value()).ok()?;
    chrono::DateTime::parse_from_rfc2822(text.trim()).ok().map(|date| date.to_utc())
}

fn has_valid_headers(message: &Message<'_>, max_length: usize) -> bool {
    message.parts().all(|part| {
        !part.flags().contains(PartFlags::HEADER_LIMIT)
            && part.headers().iter().all(|header| header.raw_name().len() + 1 + header.raw_value().len() <= max_length)
    })
}

struct ViewBuilder<'o, 'm> {
    options: &'o SafeReadOptions,
    budget: Budget<'o>,
    view: SafeMessageView,
    link_keys: HashSet<(String, String)>,
    /// Parts by Content-ID.
    pictures: HashMap<String, MessagePart<'m>>,
    purpose: Purpose,
    /// For an agent: every HTML part and further text without a name.
    more_text: Vec<(MessagePart<'m>, Place)>,
    data: Option<AttachmentData>,
}

impl<'m> ViewBuilder<'_, 'm> {
    fn build(&mut self, message: &'m Message<'m>) -> Result<(), Stop> {
        let headers = message.headers();
        self.view.from = self.addresses(headers, HeaderName::From, MessageWarning::InvisibleCharactersInSender);
        self.view.to = self.addresses(headers, HeaderName::To, MessageWarning::InvisibleCharactersInRecipient);
        self.view.cc = self.addresses(headers, HeaderName::Cc, MessageWarning::InvisibleCharactersInCopyRecipient);
        self.view.subject = self.header(first_subject(headers), MessageWarning::InvisibleCharactersInSubject);
        self.check_sender_name(headers);
        self.view.date_utc = headers.all(HeaderName::Date).next().and_then(date_of);

        let (mut plain_parts, html_part) = self.walk(message)?;
        if self.purpose.agent {
            // An agent cannot see that only the formatted text says something.
            plain_parts.retain(|part| !text_of(part, false).trim().is_empty());
        }
        let html = html_part.map(|part| {
            let html = text_of(&part, true);
            let cut = truncate_utf16(&html, self.options.max_html_chars);
            if cut.len() < html.len() {
                self.view.truncated = true;
                self.warn(MessageWarning::HtmlTruncated);
            }
            cut.to_owned()
        });

        if !plain_parts.is_empty() {
            let text = plain_parts.iter().map(|part| text_of(part, false)).collect::<Vec<_>>().join("\n\n");
            self.body(&text, BodySource::PlainTextPart);
        } else if let Some(html) = &html {
            let converted = html_to_text(html, self.options.max_text_chars.saturating_add(1), self.budget)?;
            if let Some(limit) = converted.stopped {
                self.view.truncated = true;
                self.warn(match limit {
                    ConversionLimit::Length => MessageWarning::TextTruncated,
                    ConversionLimit::Depth => MessageWarning::HtmlTooComplex,
                });
            }
            self.body(&converted.text, BodySource::ConvertedFromHtml);
        }

        self.add_more_text(!plain_parts.is_empty())?;

        self.view.has_html = html.is_some();
        if self.purpose.text_only {
            return Ok(());
        }
        if let Some(html) = &html {
            self.scan_html(html)?;
        }
        self.plain_text_links()?;
        if let Some(html) = &html {
            self.view.formatted = self.format(html)?;
        }
        Ok(())
    }

    /// Appends for an agent what the preview lists as a part without a name, for example the text below a picture.
    fn add_more_text(&mut self, has_plain_text: bool) -> Result<(), Stop> {
        let mut text = std::mem::take(&mut self.view.plain_text);
        let mut added = false;
        let mut is_first_html = true;
        for (part, place) in std::mem::take(&mut self.more_text) {
            let is = |name: &str| {
                part.content_type().and_then(|value| value.subtype()).is_some_and(|sub| sub.eq_ignore_ascii_case(name))
            };
            let is_html = is("html");
            let is_body = is_html && !has_plain_text && std::mem::take(&mut is_first_html);
            let is_repeated = if is_html { place != Place::Outside && has_plain_text } else { place == Place::Form };
            // An invitation says more than the text next to it.
            if is_body || (is_repeated && !is("calendar")) {
                continue;
            }
            if text.len() > self.options.max_text_chars.saturating_mul(4) {
                self.view.truncated = true;
                break;
            }
            let more = text_of(&part, is_html);
            let more = if is_html {
                let html = truncate_utf16(&more, self.options.max_html_chars);
                let converted = html_to_text(html, self.options.max_text_chars.saturating_add(1), self.budget)?;
                self.view.truncated |= converted.stopped.is_some() || html.len() < more.len();
                converted.text
            } else {
                more.into()
            };
            separate_lines(&mut text);
            text.push_str(&more);
            added = true;
        }
        if added {
            self.body(&text, self.view.body_source);
        } else {
            self.view.plain_text = text;
        }
        Ok(())
    }

    fn warn(&mut self, warning: MessageWarning) {
        if !self.view.warnings.contains(&warning) {
            self.view.warnings.push(warning);
        }
    }

    fn header(&mut self, value: &str, warning: MessageWarning) -> String {
        if contains_bidi_or_invisible(value) {
            self.warn(warning);
        }
        clean_single_line(value, self.options.max_header_display_chars)
    }

    /// All fields with this name: a second one cannot hide behind the first.
    fn addresses(&mut self, headers: Headers<'_>, name: HeaderName<'static>, warning: MessageWarning) -> String {
        let mut out = String::new();
        let lists = headers.all(name).filter_map(|header| header.value().as_address());
        for address in lists.flat_map(|list| list.iter()) {
            // Enough for the display, whatever is removed from it.
            if out.len() > self.options.max_header_display_chars.saturating_mul(8) {
                break;
            }
            separate(&mut out);
            match address {
                Address::Mailbox(mailbox) => push_mailbox(&mut out, mailbox),
                Address::Group(group) => {
                    out.push_str(group.name().unwrap_or_default());
                    out.push_str(": ");
                    for mailbox in group.mailboxes().take(self.options.max_header_display_chars) {
                        separate(&mut out);
                        push_mailbox(&mut out, mailbox);
                    }
                    out.push(';');
                }
            }
        }
        self.header(&out, warning)
    }

    fn check_sender_name(&mut self, headers: Headers<'_>) {
        let lists = headers.all(HeaderName::From).filter_map(|header| header.value().as_address());
        let misleading = |mailbox: Mailbox<'_>| {
            let name = mailbox.name().unwrap_or_default().to_lowercase();
            name.contains('@') && !name.contains(&mailbox.address().unwrap_or_default().to_lowercase())
        };
        if lists.flat_map(|list| list.mailboxes()).any(misleading) {
            self.warn(MessageWarning::SenderNameShowsAnotherAddress);
        }
    }

    /// Collects the plain text parts, the first HTML part, the attachments and the pictures.
    fn walk(&mut self, message: &'m Message<'m>) -> Result<(Vec<MessagePart<'m>>, Option<MessagePart<'m>>), Stop> {
        let max_parts = self.options.max_parts;
        let mut plain_parts = Vec::new();
        let mut html_part = None;
        let mut seen = 0;
        let mut stack = vec![(message.root_part(), Place::Outside)];
        while let Some((part, place)) = stack.pop() {
            self.budget.check()?;
            seen += 1;
            if seen > max_parts {
                break;
            }
            let content_type = part.content_type();
            let kind = content_type
                .map(|value| (value.ctype().to_ascii_lowercase(), value.subtype().unwrap_or_default().to_ascii_lowercase()));
            let is_attachment = part.content_disposition().is_some_and(|value| value.is_attachment());
            let kind = kind.as_ref().map(|(main, sub)| (main.as_str(), sub.as_str()));
            match kind {
                _ if part.is_multipart() => {
                    let place = match kind {
                        Some((_, "alternative")) => Place::Form,
                        _ if place == Place::Outside => Place::Outside,
                        _ => Place::WithinForm,
                    };
                    stack.extend(part.children().rev().map(|child| (child, place)));
                }
                _ if part.is_message() => self.add_message(&part),
                Some(("multipart", _)) => {
                    // Not opened: too deep, or without a boundary that occurs.
                    if part.flags().contains(PartFlags::LIMIT_REACHED) {
                        self.warn(MessageWarning::NestedTooDeep { max: self.options.max_mime_depth });
                    }
                }
                None | Some(("text", "plain")) if !is_attachment && part.is_text() => plain_parts.push(part),
                Some(("text", "html")) if !is_attachment && part.is_text() && html_part.is_none() => {
                    if self.purpose.agent {
                        self.more_text.push((part, place));
                    }
                    html_part = Some(part);
                }
                Some(("text", _))
                    if self.purpose.agent && !is_attachment && (place == Place::Form || part.attachment_name().is_none()) =>
                {
                    self.more_text.push((part, place));
                }
                _ => {
                    if let Some(id) = part.content_id().filter(|id| !id.is_empty()) {
                        self.pictures.entry(id.to_owned()).or_insert(part);
                    }
                    self.add_attachment(&part);
                }
            }
        }
        if seen > max_parts || message.parts().len() > max_parts {
            self.view.truncated = true;
            self.warn(MessageWarning::TooManyParts { max: max_parts });
        }
        Ok((plain_parts, html_part))
    }

    fn add_message(&mut self, part: &MessagePart<'_>) {
        let name = part.content_disposition().and_then(|disposition| disposition.attribute("filename"));
        let subject = part.nested().map_or("", |nested| first_subject(nested.headers()));
        self.push_attachment(
            part,
            name.unwrap_or_default(),
            AttachmentInfo {
                sanitized_file_name: name.map_or_else(|| suggest_eml_file_name(subject), sanitize_file_name),
                original_file_name_for_display: String::new(),
                content_type: content_type_text(part, "message/rfc822"),
                approximate_size_bytes: None,
                is_potentially_dangerous: name.is_some_and(|name| is_potentially_dangerous(&sanitize_file_name(name), name)),
                is_inline: false,
            },
        );
    }

    fn add_attachment(&mut self, part: &MessagePart<'_>) {
        let name = part.attachment_name().unwrap_or_default();
        let sanitized = sanitize_file_name(name);
        let encoded = part.raw_body().len() as u64;
        self.push_attachment(
            part,
            name,
            AttachmentInfo {
                original_file_name_for_display: String::new(),
                content_type: content_type_text(part, "text/plain"),
                approximate_size_bytes: Some(if part.encoding() == Encoding::Base64 { encoded * 3 / 4 } else { encoded }),
                is_potentially_dangerous: is_potentially_dangerous(&sanitized, name)
                    || (self.purpose.agent && is_windows_program(part)),
                is_inline: match part.content_disposition() {
                    Some(disposition) => disposition.is_inline(),
                    None => part.content_id().is_some(),
                },
                sanitized_file_name: sanitized,
            },
        );
    }

    fn push_attachment(&mut self, part: &MessagePart<'_>, original_name: &str, attachment: AttachmentInfo) {
        if self.view.attachments.len() >= self.options.max_attachments {
            self.view.truncated = true;
            self.warn(MessageWarning::TooManyAttachments { max: self.options.max_attachments });
            return;
        }
        if self.purpose.wanted == Some(self.view.attachments.len()) {
            self.data = attachment_data(part);
        }
        if contains_bidi_or_invisible(original_name) {
            self.warn(MessageWarning::InvisibleCharactersInAttachmentName);
        }
        let original_file_name_for_display = escape_invisible(original_name, 255);
        self.view.attachments.push(AttachmentInfo { original_file_name_for_display, ..attachment });
    }

    fn body(&mut self, text: &str, source: BodySource) {
        let (clean, truncated) = clean_multiline_checked(&collapse_empty_lines(text), self.options.max_text_chars);
        if truncated && !self.view.truncated {
            self.warn(MessageWarning::TextTruncated);
        }
        self.view.truncated |= truncated;
        if contains_bidi_or_invisible(text) {
            self.warn(MessageWarning::InvisibleCharactersInText);
        }
        self.view.plain_text = clean;
        self.view.body_source = source;
    }

    fn format(&self, html: &str) -> Result<Option<FormattedMessage>, Stop> {
        match sanitize(html, &self.pictures, self.options.max_links, self.budget.at_most(FORMATTING_TIMEOUT)) {
            Ok(formatted) => Ok(formatted),
            // Only the time for the page is over, unless the whole message has to stop.
            Err(_) => self.budget.check().map(|()| None),
        }
    }

    /// Collects the links and counts the remote resources.
    fn scan_html(&mut self, html: &str) -> Result<(), Stop> {
        let mut anchor: Option<(String, String)> = None;
        let mut in_style = false;
        let mut remote = 0;
        let budget = self.budget;
        tokenize(html, budget, &mut |token| {
            match token {
                HtmlToken::Text(text) if in_style => remote += count_remote_references(text),
                HtmlToken::Text(text) => {
                    if let Some((_, shown)) = &mut anchor {
                        shown.push_str(truncate_utf16(text, MAX_ANCHOR_TEXT_CHARS.saturating_sub(utf16_len(shown))));
                    }
                }
                HtmlToken::End(tag) => match &*tag.name {
                    "a" => self.finish_anchor(&mut anchor)?,
                    "style" => in_style = false,
                    _ => {}
                },
                HtmlToken::Start(tag) => {
                    match &*tag.name {
                        "a" => {
                            self.finish_anchor(&mut anchor)?;
                            anchor = attribute(tag, "href").map(|href| (href.to_owned(), String::new()));
                        }
                        "area" => {
                            if let Some(href) = attribute(tag, "href") {
                                self.add_link(href, attribute(tag, "alt").unwrap_or_default(), LinkOrigin::HtmlAnchor)?;
                            }
                        }
                        "style" => in_style = true,
                        _ => {}
                    }
                    remote += count_tag_resources(tag);
                }
            }
            Ok(())
        })?;
        self.finish_anchor(&mut anchor)?;
        self.view.blocked_remote_resources = remote;
        Ok(())
    }

    fn finish_anchor(&mut self, anchor: &mut Option<(String, String)>) -> Result<(), Stop> {
        match anchor.take() {
            Some((href, text)) => self.add_link(&href, &text, LinkOrigin::HtmlAnchor),
            None => Ok(()),
        }
    }

    fn plain_text_links(&mut self) -> Result<(), Stop> {
        let text = std::mem::take(&mut self.view.plain_text);
        let result = plain_text_urls(&text).try_for_each(|found| {
            let is_host = found.get(..4).is_some_and(|start| start.eq_ignore_ascii_case("www."));
            let href = if is_host { Cow::Owned(format!("http://{found}")) } else { Cow::Borrowed(found) };
            self.add_link(&href, found, LinkOrigin::PlainText)
        });
        self.view.plain_text = text;
        result
    }

    fn add_link(&mut self, href: &str, display_text: &str, origin: LinkOrigin) -> Result<(), Stop> {
        self.budget.check()?;
        if self.view.links.len() >= self.options.max_links {
            self.warn(MessageWarning::TooManyLinks { max: self.options.max_links });
            return Ok(());
        }
        let display = clean_single_line(display_text, MAX_ANCHOR_TEXT_CHARS);
        let href = href.trim();
        if self.link_keys.insert((href.to_owned(), display.clone())) {
            self.view.links.push(ExtractedLink {
                href: escape_invisible(href, MAX_URL_LENGTH),
                display_text: display,
                origin,
                inspection: LinkInspector.inspect(href, Some(display_text)),
            });
        }
        Ok(())
    }
}

fn first_subject(headers: Headers<'_>) -> &str {
    headers.all(HeaderName::Subject).next().and_then(|header| header.value().as_text()).unwrap_or_default()
}

fn separate_lines(out: &mut String) {
    if !out.is_empty() {
        out.push_str("\n\n");
    }
}

fn separate(out: &mut String) {
    if !out.is_empty() && !out.ends_with(' ') {
        out.push_str(", ");
    }
}

fn push_mailbox(out: &mut String, mailbox: Mailbox<'_>) {
    let address = mailbox.address().unwrap_or_default();
    match mailbox.name().filter(|name| !name.trim().is_empty() && !name.eq_ignore_ascii_case(address)) {
        Some(name) if address.is_empty() => out.push_str(name),
        Some(name) => {
            out.push_str(name);
            out.push_str(" <");
            out.push_str(address);
            out.push('>');
        }
        None => out.push_str(address),
    }
}

fn content_type_text(part: &MessagePart<'_>, default: &str) -> String {
    match part.content_type() {
        // A type without a subtype is not a type.
        Some(value) => match value.subtype() {
            Some(subtype) => clean_single_line(&format!("{}/{subtype}", value.ctype()), 255),
            None => "application/octet-stream".to_owned(),
        },
        None => default.to_owned(),
    }
}

/// The text of a part. Without a known charset it is taken from the text itself: a BOM, the declaration of an HTML page,
/// UTF-8 if valid, and finally Windows-1252, which gives every byte a character.
fn text_of<'m>(part: &MessagePart<'m>, is_html: bool) -> Cow<'m, str> {
    static DECLARATION: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?i)<meta[^>]{0,500}?charset\s*=\s*["']?\s*([a-z0-9._:\-]{1,40})"#).expect("valid pattern")
    });
    let known = |label: &[u8]| Charset::from_label(label);
    if part.content_type().and_then(|value| value.attribute("charset")).and_then(|label| known(label.as_bytes())).is_some() {
        return part.text().unwrap_or_default();
    }
    let bytes = part.decoded();
    let decode = |label: &[u8]| Cow::Owned(known(label).unwrap_or_default().decode(&bytes).into_owned());
    if bytes.starts_with(&[0xFF, 0xFE]) || bytes.starts_with(&[0xFE, 0xFF]) {
        return decode(b"utf-16");
    }
    let declared = DECLARATION.captures(&bytes[..bytes.len().min(2048)]).filter(|_| is_html).map(|found| found[1].to_vec());
    if let Some(label) = declared.filter(|label| known(label).is_some() && !label.to_ascii_lowercase().starts_with(b"utf-16")) {
        return decode(&label);
    }
    if std::str::from_utf8(&bytes).is_ok() { decode(b"utf-8") } else { decode(b"windows-1252") }
}

/// Leaves at most one empty line in a row and none at the start and end: newsletters turn their layout into dozens of lines
/// that hold nothing or only invisible characters.
fn collapse_empty_lines(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut pending = false;
    let text = text.replace("\r\n", "\n");
    for line in text.split(['\n', '\r', '\x0c', '\u{85}', '\u{2028}', '\u{2029}']) {
        if line.chars().all(is_blank) {
            pending = true;
            continue;
        }
        if !out.is_empty() {
            out.push_str(if pending { "\n\n" } else { "\n" });
        }
        pending = false;
        out.push_str(line);
    }
    out
}

fn is_blank(c: char) -> bool {
    c.is_whitespace() || c.is_control() || c == '\u{34F}' || (!c.is_ascii() && c.general_category() == GeneralCategory::Format)
}

fn count_tag_resources(tag: &Tag) -> usize {
    let name = &*tag.name;
    let href_is_resource = matches!(name, "link" | "image" | "use" | "feimage");
    let is_refresh = name == "meta" && attribute(tag, "http-equiv").is_some_and(|value| value.eq_ignore_ascii_case("refresh"));
    let count = |attribute: &str, value: &str| match attribute {
        "src" | "lowsrc" | "dynsrc" | "poster" | "background" | "codebase" => usize::from(is_remote_reference(value)),
        "data" if name == "object" => usize::from(is_remote_reference(value)),
        "href" | "xlink:href" if href_is_resource => usize::from(is_remote_reference(value)),
        "srcset" | "imagesrcset" => {
            let mut candidates = value.split(',').filter_map(|candidate| candidate.split_whitespace().next());
            usize::from(candidates.any(is_remote_reference))
        }
        "style" => count_remote_references(value),
        "content" if is_refresh => usize::from(value.to_ascii_lowercase().contains("url=")),
        _ => 0,
    };
    tag.attrs.iter().map(|a| count(&a.name.local, &a.value)).sum()
}
