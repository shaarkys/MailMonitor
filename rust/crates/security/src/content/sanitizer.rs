//! Rebuilds the HTML of a message from an allowlist of elements, attributes and picture types (threat model T-MAIL-1, T-MAIL-2,
//! T-MAIL-8).
//!
//! Nothing is copied through unparsed: text and attribute values are decoded by the tokenizer of html5ever and encoded again.
//! The output has no element with content of its own kind (script, style, svg, textarea, ...), so a browser reads it exactly
//! as it was written here; a test checks this with a second, independent parser and allowlist. Pictures are embedded only when
//! they are part of the message; remote ones become a placeholder and are listed. No network access.
use super::{
    ExtractedLink, FormattedMessage, LinkOrigin, RemotePicture,
    budget::{Budget, Stop},
    css::{clean_css, is_dropped, is_hidden_by_style},
    html_tokens::{HtmlToken, Tag, attribute, tokenize},
};
use crate::{
    links::{LinkInspector, LinkVerdict, MAX_DISPLAY_TEXT_SCAN_LENGTH, MAX_URL_LENGTH},
    text::{clean_single_line, escape_invisible},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use mail_parser::MessagePart;
use percent_encoding::percent_decode_str;
use std::{collections::HashMap, fmt::Write, ops::ControlFlow};
use uuid::Uuid;

/// The view accepts pages up to about 1.5 million bytes (measured with WebView2 159).
pub const MAX_PAGE_BYTES: usize = 1_400_000;
/// Remote pictures that can be loaded later; further ones stay placeholders.
pub const MAX_REMOTE_PICTURES: usize = 200;
const MAX_DIMENSION: u32 = 2000;
/// One more than the link check reads: longer text counts as misleading there.
const MAX_LINK_TEXT_CHARS: usize = MAX_DISPLAY_TEXT_SCAN_LENGTH + 1;
const MAX_STORED_LINK_TEXT_CHARS: usize = 512;

const PAGE_START: &str = r##"<!DOCTYPE html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'"><meta name="referrer" content="no-referrer"><style>html{background:#fff;color:#000;color-scheme:light only}body{margin:8px;font:14px "Segoe UI",sans-serif;overflow-wrap:break-word}img{max-width:100%}.mm-blocked{display:inline-block;box-sizing:border-box;min-width:16px;min-height:16px;max-width:100%;overflow:hidden;border:1px dashed #a0a0a0;background:#f4f4f4;color:#555;font:12px "Segoe UI",sans-serif;vertical-align:middle}</style>"##;

pub(super) const ELEMENTS: &str = "a abbr address article aside b bdi bdo big blockquote br caption center cite code col colgroup dd \
    del details dfn div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i ins kbd li main mark nav ol p pre q s \
    samp section small span strike strong sub summary sup table tbody td tfoot th thead time tr tt u ul var wbr";

/// Their content is dropped as well. Every other unknown element is dropped, but its text is kept.
const DROPPED_WITH_CONTENT: &str = "script iframe object svg math noscript title template select textarea audio video canvas \
    applet frameset xmp noembed noframes plaintext";

/// The tokenizer reads their content as text, whether or not they are written as `<name/>`.
const RAW_CONTENT: &str = "script iframe title textarea xmp noembed noframes plaintext";

pub(super) const ATTRIBUTES: &str = "align valign width height bgcolor color face size border cellpadding cellspacing colspan rowspan \
    span dir lang start type nowrap class id hspace vspace clear";

const PICTURE_TYPES: &str = "image/png image/jpeg image/jpg image/gif image/webp image/bmp";

fn listed(list: &str, name: &str) -> bool {
    list.split_ascii_whitespace().any(|entry| entry == name)
}

enum PictureSource<'m> {
    Part(MessagePart<'m>),
    /// A checked `data:` address without a character that needs encoding.
    Data(String),
}

struct Picture<'m> {
    /// Its placeholder in the body.
    index: usize,
    source: PictureSource<'m>,
    /// The element after the source.
    end: String,
}

/// The link whose end has not been reached yet.
struct OpenLink {
    href: String,
    index: usize,
    text: LinkText,
    /// The same text with a space at every tag: hidden text next to an address must not change how it is read.
    words: LinkText,
    /// Elements opened inside the link and not closed yet.
    elements: Vec<&'static str>,
    /// Tables open inside the link, true while in a cell. A browser ignores the end tag of the link there.
    tables: Vec<bool>,
}

/// White space is collapsed as on the page, so it cannot push the visible text over the limit.
#[derive(Default)]
struct LinkText {
    text: String,
    length: usize,
}
impl LinkText {
    fn push(&mut self, text: &str) {
        for c in text.chars() {
            if self.length >= MAX_LINK_TEXT_CHARS {
                return;
            }
            let c = if c.is_whitespace() { ' ' } else { c };
            // Controls are not on the page either. Text-direction characters stay, because they are a warning sign.
            if c.is_control() || (c == ' ' && (self.text.is_empty() || self.text.ends_with(' '))) {
                continue;
            }
            self.text.push(c);
            self.length += c.len_utf16();
        }
    }
}

struct Sanitizer<'m, 'p> {
    budget: Budget<'p>,
    pictures_of_message: &'p HashMap<String, MessagePart<'m>>,
    max_links: usize,
    body: Vec<String>,
    styles: String,
    links: Vec<ExtractedLink>,
    pictures: Vec<Picture<'m>>,
    remote_pictures: Vec<RemotePicture>,
    picture_key: String,
    link_base: String,
    link: Option<OpenLink>,
    /// End tags already written by `finish_link`, still to come in the message.
    closed_early: HashMap<&'static str, usize>,
    in_style: bool,
    /// The element being dropped with its content, and how often it is open.
    dropped: Option<(String, usize)>,
}

/// `Ok(None)` when the message is too large to be shown formatted.
pub(super) fn sanitize(
    html: &str,
    pictures: &HashMap<String, MessagePart<'_>>,
    max_links: usize,
    budget: Budget<'_>,
) -> Result<Option<FormattedMessage>, Stop> {
    let mut sanitizer = Sanitizer {
        budget,
        pictures_of_message: pictures,
        max_links,
        body: Vec::new(),
        styles: String::new(),
        links: Vec::new(),
        pictures: Vec::new(),
        remote_pictures: Vec::new(),
        picture_key: Uuid::new_v4().simple().to_string(),
        link_base: FormattedMessage::new_link_base(),
        link: None,
        closed_early: HashMap::new(),
        in_style: false,
        dropped: None,
    };
    tokenize(html, budget, &mut |token| sanitizer.token(token))?;
    sanitizer.finish_link();
    sanitizer.page()
}

impl Sanitizer<'_, '_> {
    fn token(&mut self, token: HtmlToken<'_>) -> Result<(), Stop> {
        let (tag, is_end) = match token {
            HtmlToken::Text(text) => {
                if self.dropped.is_some() {
                } else if self.in_style {
                    self.styles.push_str(text);
                } else {
                    self.body.push(encode(text));
                    self.add_link_text(text);
                }
                return Ok(());
            }
            HtmlToken::Start(tag) => (tag, false),
            HtmlToken::End(tag) => (tag, true),
        };
        let name = &*tag.name;
        let is_empty = tag.self_closing && !listed(RAW_CONTENT, name);
        if let Some((dropped, depth)) = &mut self.dropped {
            if name == dropped && !is_empty {
                *depth = if is_end { *depth - 1 } else { *depth + 1 };
                if *depth == 0 {
                    self.dropped = None;
                }
            }
        } else if name == "style" {
            self.in_style = !is_end;
            if is_end {
                self.styles.push('\n');
            }
        } else if listed(DROPPED_WITH_CONTENT, name) {
            if !is_end && !is_empty {
                self.dropped = Some((name.to_owned(), 1));
            }
        } else {
            self.add_tag(tag, is_end)?;
        }
        Ok(())
    }

    fn add_link_text(&mut self, text: &str) {
        if let Some(link) = &mut self.link {
            link.text.push(text);
            link.words.push(text);
        }
    }

    fn add_tag(&mut self, tag: &Tag, is_end: bool) -> Result<(), Stop> {
        let name = &*tag.name;
        self.track_tables(name, is_end);
        if let Some(link) = &mut self.link {
            link.words.push(" ");
        }
        match name {
            // Everything up to the end of the table stays part of the outer link, on the page and in the link check.
            "a" if self.link.as_ref().is_some_and(|link| !link.tables.is_empty()) => {}
            "a" => {
                self.finish_link();
                if !is_end {
                    // Completed when the text of the link is known, which is part of the link check.
                    self.link = Some(OpenLink {
                        href: attribute(tag, "href").unwrap_or_default().trim().to_owned(),
                        index: self.body.len(),
                        text: LinkText::default(),
                        words: LinkText::default(),
                        elements: Vec::new(),
                        tables: Vec::new(),
                    });
                    self.body.push(format!("{}>", clean_attributes(tag)));
                }
            }
            "img" if !is_end => {
                self.budget.check()?;
                self.add_picture(tag);
            }
            // Keeps the background and text colour of the message; the parser closes it at the end of the page.
            "body" if !is_end => self.body.push(format!("<div{}>", clean_attributes(tag))),
            _ => {
                if let Some(name) = ELEMENTS.split_ascii_whitespace().find(|entry| *entry == name)
                    && self.keeps_nesting(name, is_end)
                {
                    self.body.push(if is_end { format!("</{name}>") } else { format!("<{name}{}>", clean_attributes(tag)) });
                }
            }
        }
        Ok(())
    }

    /// Keeps the extent of a link the same here and in the browser, whatever the tables around and inside it.
    fn track_tables(&mut self, name: &str, is_end: bool) {
        let Some(link) = &mut self.link else { return };
        let row = matches!(name, "tr" | "tbody" | "thead" | "tfoot");
        let cell = matches!(name, "td" | "th" | "caption");
        match link.tables.last_mut() {
            None if name == "table" && !is_end => link.tables.push(false),
            // The link was opened in a cell that ends here.
            None if name == "table" || row || cell => self.finish_link(),
            None => {}
            Some(in_cell) if name == "table" => {
                // A table directly in a table (not in a cell) closes the outer one.
                if is_end || !*in_cell {
                    link.tables.pop();
                }
                if !is_end {
                    link.tables.push(false);
                }
            }
            Some(in_cell) if cell => *in_cell = !is_end,
            Some(in_cell) if row => *in_cell = false,
            Some(_) => {}
        }
    }

    /// Records what is open inside the link. In a browser the end tag of a link with open blocks inside does not always end it,
    /// so `finish_link` closes them first; their own end tags are then left out.
    fn keeps_nesting(&mut self, name: &'static str, is_end: bool) -> bool {
        if !is_end {
            if let Some(link) = &mut self.link
                && !matches!(name, "br" | "hr" | "wbr" | "col")
            {
                link.elements.push(name);
            }
            return true;
        }
        if let Some(link) = &mut self.link
            && let Some(index) = link.elements.iter().rposition(|open| *open == name)
        {
            link.elements.remove(index);
            return true;
        }
        match self.closed_early.get_mut(name) {
            Some(count) if *count > 0 => {
                *count -= 1;
                false
            }
            _ => true,
        }
    }

    fn finish_link(&mut self) {
        let Some(link) = self.link.take() else { return };
        for name in link.elements.iter().rev() {
            self.body.push(format!("</{name}>"));
            *self.closed_early.entry(name).or_default() += 1;
        }
        let mut target = String::new();
        if !link.href.is_empty() && self.links.len() < self.max_links {
            let mut inspection = LinkInspector.inspect(&link.href, Some(&link.text.text));
            if inspection.verdict == LinkVerdict::Allowed {
                inspection = LinkInspector.inspect(&link.href, Some(&link.words.text));
            }
            if inspection.is_openable() {
                target = format!(
                    " href=\"{}{}\" title=\"{}\"",
                    self.link_base,
                    self.links.len(),
                    encode(&inspection.safe_display_url)
                );
                self.links.push(ExtractedLink {
                    href: escape_invisible(&link.href, MAX_URL_LENGTH),
                    display_text: clean_single_line(&link.text.text, MAX_STORED_LINK_TEXT_CHARS),
                    origin: LinkOrigin::HtmlAnchor,
                    inspection,
                });
            }
        }
        self.body[link.index] = format!("<a{target}{}", self.body[link.index]);
        self.body.push("</a>".to_owned());
    }

    fn add_picture(&mut self, tag: &Tag) {
        let source = attribute(tag, "src").unwrap_or_default().trim();
        let alt = attribute(tag, "alt").unwrap_or_default();
        let end = format!("\" alt=\"{}\"{}>", encode(alt), clean_attributes(tag));
        let index = self.body.len();
        let embedded = if source.get(..4).is_some_and(|scheme| scheme.eq_ignore_ascii_case("cid:")) {
            let id = percent_decode_str(&source[4..]).decode_utf8_lossy();
            self.pictures_of_message.get(id.trim_matches(['<', '>'])).map(|part| PictureSource::Part(*part))
        } else {
            is_embedded_picture(source).then(|| PictureSource::Data(source.to_owned()))
        };
        if let Some(source) = embedded {
            self.pictures.push(Picture { index, source, end: end.clone() });
        }

        // Also for a hidden picture: a style sheet of the message can show it again, with this text.
        self.add_link_text(alt);
        let (width, height) = (dimension(tag, "width"), dimension(tag, "height"));
        if width.is_some_and(|size| size <= 3)
            || height.is_some_and(|size| size <= 3)
            || attribute(tag, "hidden").is_some()
            || attribute(tag, "style").is_some_and(is_hidden_by_style)
        {
            // Tracking pixels and spacers: nothing to show, unless the picture is part of the message.
            self.body.push(String::new());
            return;
        }

        let mut placeholder = "<span class=\"mm-blocked\"".to_owned();
        if self.remote_pictures.len() < MAX_REMOTE_PICTURES
            && let Some(address) = RemotePicture::try_get_address(source)
        {
            let id = format!("{}-{}", self.picture_key, self.remote_pictures.len());
            let _ = write!(placeholder, " data-mm-picture=\"{id}\"");
            self.remote_pictures.push(RemotePicture::new(id, address, end));
        }
        placeholder += " style=\"";
        for (name, size) in [("width", width), ("height", height)] {
            if let Some(size) = size {
                let _ = write!(placeholder, "{name}:{size}px;");
            }
        }
        let _ = write!(placeholder, "\">{}</span>", encode(alt));
        self.body.push(placeholder);
    }

    fn page(mut self) -> Result<Option<FormattedMessage>, Stop> {
        // Cleaned as a whole: a declaration can be split over two style elements.
        let styles = clean_css(&self.styles);
        let mut size = PAGE_START.len() + styles.len() + 100;
        let fits = self.body.iter().try_for_each(|piece| {
            size += piece.len();
            if size > MAX_PAGE_BYTES { ControlFlow::Break(()) } else { ControlFlow::Continue(()) }
        });
        if size > MAX_PAGE_BYTES || fits.is_break() {
            return Ok(None);
        }

        // The markup comes first; pictures share what is left. Every part is decoded at most once: what does not fit now does
        // not fit later either, because the limit only gets smaller.
        let mut decoded: HashMap<u32, Option<String>> = HashMap::new();
        let mut omitted_images = 0;
        for picture in std::mem::take(&mut self.pictures) {
            self.budget.check()?;
            let limit = MAX_PAGE_BYTES - size;
            let source = match &picture.source {
                PictureSource::Data(source) => Some(source),
                PictureSource::Part(part) => decoded.entry(part.id()).or_insert_with(|| embed(part, limit)).as_ref(),
            };
            const START: &str = "<img src=\"";
            match source {
                Some(source) if START.len() + source.len() + picture.end.len() <= limit => {
                    let image = [START, source, &picture.end].concat();
                    size += image.len();
                    self.body[picture.index] = image;
                }
                _ => omitted_images += 1,
            }
        }

        let mut html = String::with_capacity(size);
        html += PAGE_START;
        if !styles.is_empty() {
            html = html + "<style>" + &styles + "</style>";
        }
        html += "</head><body>";
        self.body.iter().for_each(|piece| html += piece);
        html += "</body></html>";
        Ok(Some(FormattedMessage {
            link_base: self.link_base,
            html,
            links: self.links,
            omitted_images,
            remote_pictures: self.remote_pictures,
        }))
    }
}

/// A picture of the message as a `data:` address, or `None` when its type is not allowed or it does not fit.
fn embed(part: &MessagePart<'_>, limit: usize) -> Option<String> {
    let content_type = part.content_type()?;
    let media_type = format!("{}/{}", content_type.ctype(), content_type.subtype()?).to_ascii_lowercase();
    if !listed(PICTURE_TYPES, &media_type) || part.decoded_len() > limit / 4 * 3 {
        return None;
    }
    Some(format!("data:{media_type};base64,{}", STANDARD.encode(part.decoded())))
}

/// `data:image/...;base64,` with a picture type of the allowlist and nothing but base64 text.
fn is_embedded_picture(source: &str) -> bool {
    let Some((head, data)) = source.split_once(',') else { return false };
    let head = head.to_ascii_lowercase();
    head.strip_prefix("data:").and_then(|head| head.strip_suffix(";base64")).is_some_and(|kind| listed(PICTURE_TYPES, kind))
        && !data.is_empty()
        && data.bytes().all(|b| b.is_ascii_alphanumeric() || b"+/= \t\r\n\x0c".contains(&b))
}

fn clean_attributes(tag: &Tag) -> String {
    let mut out = String::new();
    for attribute in &tag.attrs {
        let name = &*attribute.name.local;
        // "title" is left out on purpose: a tooltip of the sender could show a false link address.
        if name == "style" {
            let css = clean_css(&attribute.value);
            if !css.is_empty() {
                let _ = write!(out, " style=\"{}\"", encode(&css));
            }
        } else if let Some(name) = ATTRIBUTES.split_ascii_whitespace().find(|entry| *entry == name) {
            let _ = write!(out, " {name}=\"{}\"", encode(&attribute.value));
        }
    }
    out
}

/// Reads a size like a browser: leading digits count and the rest is ignored. A share of the page is no size.
fn dimension(tag: &Tag, name: &str) -> Option<u32> {
    let value = attribute(tag, name)?.trim().trim_start_matches('+');
    let unit = value.trim_start_matches(|c: char| c.is_ascii_digit());
    let digits = &value[..value.len() - unit.len()];
    if digits.is_empty() {
        return None;
    }
    let number = digits.parse().unwrap_or(MAX_DIMENSION).min(MAX_DIMENSION);
    let unit = unit.strip_prefix('.').map_or(unit, |fraction| fraction.trim_start_matches(|c: char| c.is_ascii_digit()));
    (number == 0 || !unit.starts_with('%')).then_some(number)
}

/// Encodes text for an element or a quoted attribute, without controls and text-direction overrides.
fn encode(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '&' => out += "&amp;",
            '<' => out += "&lt;",
            '>' => out += "&gt;",
            '"' => out += "&quot;",
            '\'' => out += "&#39;",
            _ if is_dropped(c) => {}
            _ => out.push(c),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::CancellationToken;
    use std::collections::HashSet;

    fn page(html: &str) -> String {
        let cancel = CancellationToken::new();
        sanitize(html, &HashMap::new(), 500, Budget::new(&cancel, None)).expect("no limit").expect("fits").html
    }

    /// A second parser (the complete tree construction of ammonia) with the same allowlist finds nothing to remove: what was
    /// written is what a browser reads. Reparsing is where mutation XSS would show.
    #[test]
    fn an_independent_sanitizer_finds_nothing_to_remove() {
        let samples = [
            "<svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\">",
            "<math><mtext><table><mglyph><style><!--</style><img title=\"--&gt;&lt;img src=1 onerror=alert(1)&gt;\">",
            "<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\">",
            "<form><math><mtext></form><form><mglyph><style></math><img src onerror=alert(1)>",
            "<svg><annotation-xml encoding=\"text/html\"><style><img src=x onerror=alert(1)></style>",
            "<table><a href='https://a.example'><td><b>x</a><p>y</table>z</b>",
            "<div id='\"><script>alert(1)</script>' class='`\"&quot;>'>x</div>",
            "<a href='https://a.example/\"onmouseover=\"alert(1)'>x</a>",
            "<p style='x:expression(alert(1));background:url(&quot;https://e.example&quot;)'>x",
            "<img src='data:image/png;base64,AA==\" onerror=\"alert(1)'><img src='data:image/png,<svg onload=alert(1)>'>",
            "<!--><img src=x onerror=alert(1)>--><![CDATA[<img src=x onerror=alert(1)>]]>",
            "<xmp><p title=\"</xmp><img src=x onerror=alert(1)>\"></xmp><plaintext><img src=x onerror=alert(1)>",
            "<select><style></select><img src=x onerror=alert(1)></style></select>",
            "<b\0 onclick=alert(1)>x</b\0><sc\0ript>alert(1)</script>",
            "<title/><img src=x onerror=alert(1)></title><textarea/></textarea ><img src=x onerror=alert(1)>",
        ];
        let tags: HashSet<&str> = ELEMENTS.split_ascii_whitespace().chain(["img"]).collect();
        for sample in samples {
            let page = page(sample);
            let body = &page[page.find("<body>").expect("body") + 6..page.len() - "</body></html>".len()];
            for bad in ["<script", "<svg", "<math", "<style", " onerror", " onload", " onclick", " onmouseover=", "url("] {
                assert!(!body.contains(bad) || bad.starts_with(' ') && !has_attribute(body, bad.trim()), "{bad} in {body}");
            }
            let clean = |keep_all: bool| {
                let mut builder = ammonia::Builder::empty();
                builder.tags(tags.clone()).link_rel(None).url_schemes(HashSet::from(["https", "data"]));
                builder.generic_attributes(
                    ATTRIBUTES.split_ascii_whitespace().chain(["style", "alt", "title", "data-mm-picture"]).collect(),
                );
                builder.tag_attributes(HashMap::from([("a", HashSet::from(["href"])), ("img", HashSet::from(["src"]))]));
                if keep_all {
                    // Everything the second parser could find in addition.
                    builder
                        .add_tags(["script", "style", "svg", "math", "form", "iframe"])
                        .rm_clean_content_tags(["script", "style"]);
                    builder.add_generic_attributes(["onerror", "onload", "onclick", "onmouseover"]);
                }
                builder.clean(body).to_string()
            };
            assert_eq!(clean(true), clean(false), "{sample}");
        }
    }

    fn has_attribute(body: &str, name: &str) -> bool {
        let cancel = CancellationToken::new();
        let mut found = false;
        tokenize(body, Budget::new(&cancel, None), &mut |token| {
            if let HtmlToken::Start(tag) = token {
                found |= tag.attrs.iter().any(|a| &*a.name.local == name.trim_end_matches('='));
            }
            Ok(())
        })
        .expect("no limit");
        found
    }

    #[test]
    fn a_tag_with_very_many_attributes_is_stopped_in_time() {
        let html = format!("<p {}>", (0..400_000).map(|i| format!("a{i} ")).collect::<String>());
        let cancel = CancellationToken::new();
        let started = std::time::Instant::now();
        let limit = std::time::Duration::from_millis(500);
        let result = sanitize(&html, &HashMap::new(), 1, Budget::new(&cancel, Some(limit)));
        assert!(matches!(result, Err(Stop::TimedOut) | Ok(_)));
        assert!(started.elapsed().as_secs() < 5, "{:?}", started.elapsed());
    }

    #[test]
    fn cancellation_stops_the_work() {
        let cancel = CancellationToken::new();
        cancel.cancel();
        let result = sanitize("<p>x</p>", &HashMap::new(), 1, Budget::new(&cancel, None));
        assert!(matches!(result, Err(Stop::Cancelled)));
    }
}
