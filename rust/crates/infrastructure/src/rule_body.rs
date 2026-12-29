//! Body text for rules through the safe preview reader.
use mailmonitor_core::{CancellationToken, rules::MessageBodyTextExtractor};
use mailmonitor_security::{BodySource, SafeMessageReader, SafeReadOptions};
use std::time::Duration;

/// Uses the reader's depth, part and time limits; HTML becomes text without running or loading anything. Links and
/// attachments are ignored for rules.
#[derive(Default)]
pub struct SafeReaderBodyTextExtractor(SafeMessageReader);

impl MessageBodyTextExtractor for SafeReaderBodyTextExtractor {
    fn extract_plain_text(&self, raw: &[u8], max_chars: usize) -> Option<String> {
        let options = SafeReadOptions {
            max_input_bytes: raw.len().max(1),
            max_text_chars: max_chars,
            max_links: 0,
            max_attachments: 0,
            timeout: Some(Duration::from_secs(5)),
            ..Default::default()
        };
        // Pathological content: the body counts as unavailable, so body conditions do not match.
        let view = self.0.read(raw, &options, &CancellationToken::new()).ok()?;
        if view.body_source == BodySource::None {
            return Some(String::new());
        }
        Some(crate::text::truncate_utf16(&view.plain_text, max_chars).to_owned())
    }
}
