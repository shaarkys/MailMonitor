//! Converts HTML to readable text like the converter of MimeKit that the .NET application uses: headings, lists, quotes and
//! rules are marked as in Markdown, pictures become their alternative text, table cells are separated by a space. Nothing is
//! executed or loaded.
use super::{
    budget::{Budget, Stop},
    html_tokens::{HtmlToken, Tag, attribute, tokenize},
};
use std::collections::HashMap;

/// Deeper nesting of blocks ends the conversion.
const MAX_DEPTH: usize = 1024;

pub(super) struct Converted {
    pub text: String,
    /// A limit was hit; the text is what was converted until then.
    pub stopped: Option<ConversionLimit>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum ConversionLimit {
    Length,
    Depth,
}

/// `max_chars` counts UTF-16 units. Fails only when time is up or the caller cancelled.
pub(super) fn html_to_text(html: &str, max_chars: usize, budget: Budget<'_>) -> Result<Converted, Stop> {
    let mut converter = Converter { max: max_chars, ..Converter::default() };
    match tokenize(html, budget, &mut |token| converter.token(token)) {
        Ok(()) | Err(Stop::Limit) => {}
        Err(stop) => return Err(stop),
    }
    if converter.limit.is_none() {
        // A last empty list item still has its marker.
        let _ = converter.close_containers(0);
    }
    Ok(Converted { text: converter.out, stopped: converter.limit })
}

/// What the start of every line shows.
enum Container {
    Quote,
    Item {
        marker: String,
        /// The marker has not been written yet.
        pending: bool,
    },
    Indent,
}

struct List {
    /// Number of the next item; `None` for a list without numbers.
    next: Option<i32>,
    /// Containers around the list.
    base: usize,
}

#[derive(Default)]
struct Converter {
    out: String,
    length: usize,
    max: usize,
    limit: Option<ConversionLimit>,
    /// Line breaks to write before the next content.
    breaks: usize,
    /// A space to write before the next content of the same line.
    space: bool,
    /// Something was written on the current line.
    in_line: bool,
    containers: Vec<Container>,
    lists: Vec<List>,
    tables: usize,
    preformatted: usize,
    /// A line break directly after `<pre>` does not count.
    skip_line_break: bool,
    /// Open elements that only have a margin, by name and in total.
    open: HashMap<String, usize>,
    blocks: usize,
    /// The element that is left out with its content, and how often it is open.
    hidden: Option<(String, usize)>,
}

const LEFT_OUT: [&str; 7] = ["script", "style", "title", "template", "iframe", "noframes", "frameset"];
const VOID: [&str; 13] = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];
/// Their end tag may be missing.
const IMPLIED_END: [&str; 10] = ["p", "li", "td", "th", "tr", "dt", "dd", "option", "tbody", "tfoot"];

/// Line breaks around a block: 1 = a line of its own, 2 = an empty line in between.
fn margin(name: &str) -> usize {
    match name {
        "p" | "pre" | "xmp" | "listing" | "plaintext" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6" => 2,
        "div" | "center" | "address" | "article" | "aside" | "footer" | "header" | "nav" | "section" | "main" | "figure"
        | "figcaption" | "details" | "summary" | "dialog" | "hgroup" | "form" | "fieldset" | "textarea" => 1,
        _ => 0,
    }
}

impl Converter {
    fn token(&mut self, token: HtmlToken<'_>) -> Result<(), Stop> {
        match token {
            HtmlToken::Text(text) if self.hidden.is_none() => {
                let skip = std::mem::take(&mut self.skip_line_break);
                self.text(if skip { text.strip_prefix('\n').unwrap_or(text) } else { text })
            }
            HtmlToken::Text(_) => Ok(()),
            HtmlToken::Start(tag) => {
                self.skip_line_break = false;
                let name = &*tag.name;
                if let Some((hidden, depth)) = &mut self.hidden {
                    if name != hidden || tag.self_closing {
                        return Ok(());
                    }
                    if !IMPLIED_END.contains(&name) {
                        *depth += 1;
                        return Ok(());
                    }
                    self.hidden = None;
                }
                if LEFT_OUT.contains(&name) || (attribute(tag, "hidden").is_some() && !VOID.contains(&name)) {
                    self.hidden = Some((name.to_owned(), 1));
                    return Ok(());
                }
                self.start(tag)
            }
            HtmlToken::End(tag) => {
                self.skip_line_break = false;
                if let Some((hidden, depth)) = &mut self.hidden {
                    if &*tag.name == hidden {
                        *depth -= 1;
                        if *depth == 0 {
                            self.hidden = None;
                        }
                    }
                    return Ok(());
                }
                self.end(&tag.name)
            }
        }
    }

    fn start(&mut self, tag: &Tag) -> Result<(), Stop> {
        let name = &*tag.name;
        match name {
            "br" => self.line_break()?,
            "hr" => {
                self.block(2);
                self.write("---")?;
                self.block(2);
            }
            "img" => {
                if let Some(alt) = attribute(tag, "alt") {
                    self.inline(alt)?;
                }
            }
            "ul" | "ol" | "menu" | "dir" => {
                self.block(self.list_margin());
                let start = attribute(tag, "start").and_then(|start| start.trim().parse().ok());
                let next = (name == "ol").then(|| start.unwrap_or(1));
                self.lists.push(List { next, base: self.containers.len() });
                self.enter()?;
            }
            "li" => {
                self.close_item()?;
                self.block(1);
                let marker = match self.lists.last_mut().and_then(|list| list.next.as_mut()) {
                    Some(next) => {
                        let number = attribute(tag, "value").and_then(|value| value.trim().parse().ok()).unwrap_or(*next);
                        *next = number.saturating_add(1);
                        format!("{number}. ")
                    }
                    None => "- ".to_owned(),
                };
                self.containers.push(Container::Item { marker, pending: true });
            }
            "blockquote" => {
                self.block(2);
                self.containers.push(Container::Quote);
                self.enter()?;
            }
            "dl" => self.block(2),
            "dt" | "dd" => {
                self.close_indent();
                self.block(1);
                if name == "dd" {
                    self.containers.push(Container::Indent);
                }
            }
            "table" => {
                self.block(2);
                self.tables += 1;
                self.enter()?;
            }
            "tr" | "caption" if self.tables > 0 => self.block(1),
            "td" | "th" if self.tables > 0 => self.space = true,
            _ => {
                let margin = margin(name);
                if margin > 0 {
                    self.block(margin);
                    let open = self.open.entry(name.to_owned()).or_default();
                    // A new paragraph ends the last one.
                    if name != "p" || *open == 0 {
                        *open += 1;
                        self.blocks += 1;
                        self.enter()?;
                    }
                }
                match name {
                    "pre" | "xmp" | "listing" | "plaintext" => {
                        self.preformatted += 1;
                        self.skip_line_break = true;
                    }
                    "h1" | "h2" | "h3" | "h4" | "h5" | "h6" => {
                        self.write(&"######"[..usize::from(name.as_bytes()[1] - b'0')])?;
                        self.space = true;
                    }
                    _ => {}
                }
            }
        }
        Ok(())
    }

    fn end(&mut self, name: &str) -> Result<(), Stop> {
        match name {
            "br" => self.line_break()?,
            "ul" | "ol" | "menu" | "dir" => {
                if let Some(list) = self.lists.last() {
                    let base = list.base;
                    self.close_containers(base)?;
                    self.lists.pop();
                    self.block(self.list_margin());
                }
            }
            "li" => self.close_item()?,
            "blockquote" => {
                let base = self.lists.last().map_or(0, |list| list.base);
                let quote = self.containers.iter().rposition(|container| matches!(container, Container::Quote));
                if let Some(quote) = quote.filter(|quote| *quote >= base) {
                    self.close_containers(quote)?;
                    self.block(2);
                }
            }
            "dl" => {
                self.close_indent();
                self.block(2);
            }
            "dt" | "dd" => {
                self.close_indent();
                self.block(1);
            }
            "table" if self.tables > 0 => {
                self.tables -= 1;
                self.block(2);
            }
            "tr" | "caption" if self.tables > 0 => self.block(1),
            _ => {
                if let Some(open) = self.open.get_mut(name).filter(|open| **open > 0) {
                    *open -= 1;
                    self.blocks -= 1;
                    if matches!(name, "pre" | "xmp" | "listing" | "plaintext") {
                        self.preformatted -= 1;
                    }
                    self.block(margin(name));
                }
            }
        }
        Ok(())
    }

    fn enter(&mut self) -> Result<(), Stop> {
        if self.containers.len() + self.lists.len() + self.tables + self.blocks > MAX_DEPTH {
            self.stop(ConversionLimit::Depth)
        } else {
            Ok(())
        }
    }

    fn stop(&mut self, limit: ConversionLimit) -> Result<(), Stop> {
        self.limit = Some(limit);
        Err(Stop::Limit)
    }

    /// Lists inside a list have no empty line around them.
    fn list_margin(&self) -> usize {
        if self.lists.is_empty() { 2 } else { 1 }
    }

    /// Ends the line; `breaks` = 2 leaves an empty line. The first block of a list item stays next to its marker.
    fn block(&mut self, breaks: usize) {
        self.space = false;
        if !self.marker_pending() {
            self.breaks = self.breaks.max(breaks);
        }
    }

    fn marker_pending(&self) -> bool {
        self.containers.iter().rev().any(|container| matches!(container, Container::Item { pending: true, .. }))
    }

    fn line_break(&mut self) -> Result<(), Stop> {
        if self.marker_pending() {
            self.empty_item()?;
        }
        self.space = false;
        // More empty lines are removed later anyway.
        self.breaks = (self.breaks + 1).min(3);
        Ok(())
    }

    /// Closes the innermost `dd` that is not outside the current list or quote.
    fn close_indent(&mut self) {
        if matches!(self.containers.last(), Some(Container::Indent)) {
            self.containers.pop();
        }
    }

    /// Closes the open item of the current list.
    fn close_item(&mut self) -> Result<(), Stop> {
        let base = self.lists.last().map_or(0, |list| list.base);
        let item = self.containers.iter().skip(base).position(|container| matches!(container, Container::Item { .. }));
        if let Some(item) = item {
            self.close_containers(base + item)?;
            self.space = false;
            self.breaks = 1;
        }
        Ok(())
    }

    fn close_containers(&mut self, keep: usize) -> Result<(), Stop> {
        if self.containers.iter().skip(keep).any(|container| matches!(container, Container::Item { pending: true, .. })) {
            self.empty_item()?;
        }
        self.containers.truncate(keep);
        while self.lists.last().is_some_and(|list| list.base > keep) {
            self.lists.pop();
        }
        Ok(())
    }

    fn text(&mut self, text: &str) -> Result<(), Stop> {
        if self.preformatted == 0 {
            return self.inline(text);
        }
        for (index, line) in text.split('\n').enumerate() {
            if index > 0 {
                self.line_break()?;
            }
            if !line.is_empty() {
                self.write(line)?;
            }
        }
        Ok(())
    }

    fn inline(&mut self, text: &str) -> Result<(), Stop> {
        let is_space = |c: char| matches!(c, ' ' | '\t' | '\n' | '\r' | '\x0c');
        for (index, word) in text.split(is_space).enumerate() {
            self.space |= index > 0;
            if !word.is_empty() {
                self.write(word)?;
            }
        }
        Ok(())
    }

    /// Writes text without a line break.
    fn write(&mut self, text: &str) -> Result<(), Stop> {
        self.begin_content()?;
        if std::mem::take(&mut self.space) && !self.out.ends_with(['\n', ' ']) && !self.out.is_empty() {
            self.push(" ")?;
        }
        self.push(text)
    }

    /// Writes the marker of an item that has nothing on its first line.
    fn empty_item(&mut self) -> Result<(), Stop> {
        self.begin_content()?;
        if self.out.ends_with(' ') {
            self.out.pop();
            self.length -= 1;
        }
        Ok(())
    }

    /// Writes the waiting line breaks and, on a new line, what the containers show there.
    fn begin_content(&mut self) -> Result<(), Stop> {
        let breaks = std::mem::take(&mut self.breaks);
        if self.in_line && breaks == 0 {
            return Ok(());
        }
        if !self.out.is_empty() {
            self.push(&"\n\n\n"[..breaks.min(3)])?;
        }
        self.in_line = true;
        self.space = false;
        let quotes = self.containers.iter().filter(|container| matches!(container, Container::Quote)).count();
        let mut prefix = ">".repeat(quotes);
        if quotes > 0 {
            prefix.push(' ');
        }
        for container in &mut self.containers {
            match container {
                Container::Quote => {}
                Container::Indent => prefix += "  ",
                Container::Item { marker, pending } => {
                    if std::mem::take(pending) {
                        prefix += marker;
                    } else {
                        prefix.extend(std::iter::repeat_n(' ', marker.len()));
                    }
                }
            }
        }
        self.push(&prefix)
    }

    fn push(&mut self, text: &str) -> Result<(), Stop> {
        let length = crate::text::utf16_len(text);
        if self.length + length > self.max {
            self.out.push_str(crate::text::truncate_utf16(text, self.max - self.length));
            self.length = self.max;
            return self.stop(ConversionLimit::Length);
        }
        self.length += length;
        self.out.push_str(text);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::CancellationToken;

    fn convert(html: &str, max: usize) -> Converted {
        html_to_text(html, max, Budget::new(&CancellationToken::new(), None)).expect("no time limit")
    }

    /// The expected texts are the output of MimeKit 5.1.0 (after the reader has removed repeated empty lines).
    #[test]
    fn structure_is_shown_like_in_the_dotnet_application() {
        for (html, expected) in [
            ("<p>a</p><p>b</p>", "a\n\nb"),
            ("a<br>b<br/>c", "a\nb\nc"),
            ("<table><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>x", "a b\nc d\n\nx"),
            ("<div>a</div><div>b</div>c", "a\nb\nc"),
            ("<div>a</div><div><br></div><div>b</div>", "a\n\nb"),
            ("<h1>T</h1>text<h2>U</h2>", "# T\n\ntext\n\n## U"),
            ("<h1><p>a</p></h1>", "#\n\na"),
            ("<ul><li>one</li><li>two</li></ul>after", "- one\n- two\n\nafter"),
            ("<ul><li>a<ul><li>b</li></ul></li><li>c</li></ul>", "- a\n  - b\n- c"),
            ("<ul><li><p>a</p><p>b</p></li><li>c</li></ul>", "- a\n\n  b\n- c"),
            ("<ul><li></li></ul>a", "-\n\na"),
            ("<ol start=5><li>a<li>b</ol>", "5. a\n6. b"),
            ("<ol><li value=7>a<li>b</ol>", "7. a\n8. b"),
            ("<ol><li>a<ol><li>b</li></ol></li></ol>", "1. a\n   1. b"),
            ("<blockquote>q1<blockquote>q2</blockquote></blockquote>z", "> q1\n\n>> q2\n\nz"),
            ("<blockquote><ul><li>a</li></ul></blockquote>", "> - a"),
            ("<ul><li><blockquote>a</blockquote></li></ul>", "> - a"),
            ("<ul><li><h2>a</h2>b</li></ul>", "- ## a\n\n  b"),
            ("<pre>\na\n  b\n</pre>c", "a\n  b\n\nc"),
            ("a<hr>b", "a\n\n---\n\nb"),
            ("<dl><dt>t</dt><dd>d</dd><dt>u</dt><dd>e</dd></dl>x", "t\n  d\nu\n  e\n\nx"),
            ("  a   b \n c  ", "a b c"),
            ("a&nbsp;\nb &lt;c&gt; &amp; &unknown;", "a\u{a0} b <c> & &unknown;"),
            ("a <img src=x alt=' i '> b<img src=y>", "a i b"),
            ("<script>s</script><style>s</style><title>s</title>x<div hidden>h<div>i</div></div>y", "xy"),
            ("</p>a</div>b<td>c</td>", "abc"),
            ("<form>f</form><textarea>t</textarea>x", "f\nt\nx"),
        ] {
            assert_eq!(convert(html, 10_000).text, expected, "{html}");
        }
    }

    #[test]
    fn limits_end_the_conversion() {
        let long = convert(&"<p>word</p>".repeat(100), 20);
        assert_eq!(long.stopped, Some(ConversionLimit::Length));
        assert_eq!(long.text.len(), 20);
        for piece in ["<div>", "<blockquote>", "<ul><li>", "<table><tr><td>"] {
            let deep = convert(&format!("start{}end", piece.repeat(5000)), 10_000_000);
            assert_eq!(deep.stopped, Some(ConversionLimit::Depth), "{piece}");
            assert!(deep.text.starts_with("start"));
        }
        // Without end tags, but not nested.
        assert_eq!(convert(&"<p>a<li>b<td>c".repeat(5000), 10_000_000).stopped, None);
    }
}
