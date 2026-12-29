//! Tokens of an HTML document, from the tokenizer of html5ever (the HTML standard). Text is not split and has no NUL.
use super::budget::{Budget, Stop};
use html5ever::{
    tendril::StrTendril,
    tokenizer::{BufferQueue, TagKind, Token, TokenSink, TokenSinkResult, Tokenizer, TokenizerOpts, states::RawKind},
};
use std::cell::{Cell, RefCell};

pub(super) use html5ever::tokenizer::Tag;

pub(super) enum HtmlToken<'a> {
    Text(&'a str),
    Start(&'a Tag),
    End(&'a Tag),
}

/// What gets the tokens; an error stops the tokenizer.
type Handler<'a> = &'a mut dyn FnMut(HtmlToken<'_>) -> Result<(), Stop>;

/// The value of the first attribute with this lower-case name.
pub(super) fn attribute<'a>(tag: &'a Tag, name: &str) -> Option<&'a str> {
    tag.attrs.iter().find(|a| &*a.name.local == name).map(|a| &*a.value)
}

/// Small enough that time and cancellation are checked often even inside one huge tag, where the tokenizer compares every
/// attribute name with all earlier ones.
const CHUNK: usize = 4096;

struct Sink<'a> {
    handler: RefCell<Handler<'a>>,
    budget: Budget<'a>,
    text: RefCell<String>,
    tokens: Cell<u32>,
    /// Open svg and math elements: script, style and so on are ordinary elements there.
    foreign: Cell<usize>,
    stopped: Cell<Option<Stop>>,
}

impl Sink<'_> {
    fn emit(&self, token: HtmlToken<'_>) {
        if self.stopped.get().is_some() {
            return;
        }
        self.tokens.set(self.tokens.get().wrapping_add(1));
        let checked = if self.tokens.get().is_multiple_of(256) { self.budget.check() } else { Ok(()) };
        if let Err(stop) = checked.and_then(|()| (self.handler.borrow_mut())(token)) {
            self.stopped.set(Some(stop));
        }
    }

    fn flush(&self) {
        let text = std::mem::take(&mut *self.text.borrow_mut());
        if !text.is_empty() {
            self.emit(HtmlToken::Text(&text));
        }
    }
}

impl TokenSink for Sink<'_> {
    type Handle = ();

    fn process_token(&self, token: Token, _line: u64) -> TokenSinkResult<()> {
        match token {
            Token::CharacterTokens(text) => self.text.borrow_mut().push_str(&text),
            Token::EOFToken => self.flush(),
            Token::TagToken(tag) => {
                self.flush();
                let foreign = matches!(&*tag.name, "svg" | "math");
                if tag.kind == TagKind::EndTag {
                    if foreign {
                        self.foreign.set(self.foreign.get().saturating_sub(1));
                    }
                    self.emit(HtmlToken::End(&tag));
                    return TokenSinkResult::Continue;
                }
                if foreign && !tag.self_closing {
                    self.foreign.set(self.foreign.get() + 1);
                }
                self.emit(HtmlToken::Start(&tag));
                if self.foreign.get() == 0 {
                    return match &*tag.name {
                        "title" | "textarea" => TokenSinkResult::RawData(RawKind::Rcdata),
                        "style" | "xmp" | "iframe" | "noembed" | "noframes" => TokenSinkResult::RawData(RawKind::Rawtext),
                        "script" => TokenSinkResult::RawData(RawKind::ScriptData),
                        "plaintext" => TokenSinkResult::Plaintext,
                        _ => TokenSinkResult::Continue,
                    };
                }
            }
            _ => {}
        }
        TokenSinkResult::Continue
    }
}

/// Passes every token to `handler` until it, the time or the caller stops it.
pub(super) fn tokenize(
    html: &str,
    budget: Budget<'_>,
    handler: &mut dyn FnMut(HtmlToken<'_>) -> Result<(), Stop>,
) -> Result<(), Stop> {
    let sink = Sink {
        handler: RefCell::new(handler),
        budget,
        text: RefCell::default(),
        tokens: Cell::new(0),
        foreign: Cell::new(0),
        stopped: Cell::new(None),
    };
    let tokenizer = Tokenizer::new(sink, TokenizerOpts::default());
    let queue = BufferQueue::default();
    let mut rest = html;
    while !rest.is_empty() {
        budget.check()?;
        let (chunk, tail) = rest.split_at(rest.ceil_char_boundary(CHUNK));
        rest = tail;
        queue.push_back(StrTendril::from(chunk));
        let _ = tokenizer.feed(&queue);
        if let Some(stop) = tokenizer.sink.stopped.get() {
            return Err(stop);
        }
    }
    tokenizer.end();
    tokenizer.sink.stopped.get().map_or(Ok(()), Err)
}
