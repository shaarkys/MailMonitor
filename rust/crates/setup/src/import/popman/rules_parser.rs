//! Parser for PopMan's rules file (docs/migration/popman.md). Items are separated by blank lines and parsed independently:
//! a malformed item becomes an error with its line number and never aborts the file. Nothing is evaluated.
use super::super::{limits, text::truncate};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StringKind {
    /// `"text"`: substring, ignoring case.
    Substring,
    /// `'text'`: whole word, ignoring case.
    Word,
    /// `regex:"pattern"`: case-sensitive.
    Regex,
    /// A named string or list.
    Reference,
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PopManString {
    pub kind: StringKind,
    pub text: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AreaJoin {
    Single,
    Plus,
    Or,
    And,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Predicate {
    Contains,
    Equals,
    BeginsWith,
    EndsWith,
    IsEmpty,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Quantor {
    /// One string, or none for `is empty`.
    Single,
    Any,
    All,
    None,
}

#[derive(Debug)]
pub struct Area {
    pub name: String,
    /// `<Name>`: the undecoded header.
    pub raw: bool,
}
#[derive(Debug)]
pub struct Condition {
    pub areas: Vec<Area>,
    pub join: AreaJoin,
    pub not: bool,
    pub predicate: Predicate,
    pub quantor: Quantor,
    pub values: Vec<PopManString>,
    pub line: usize,
}
#[derive(Debug)]
pub struct ActionCall {
    pub name: String,
    pub parameters: Vec<String>,
    pub line: usize,
}
#[derive(Debug)]
pub struct Rule {
    pub name: Option<String>,
    pub accounts: Option<Vec<PopManString>>,
    /// AND over OR groups.
    pub cnf: Vec<Vec<Condition>>,
    pub actions: Vec<ActionCall>,
    pub line: usize,
    pub text: String,
}
#[derive(Debug)]
pub struct Definition {
    pub name: String,
    pub values: Vec<PopManString>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum RuleErrorKind {
    TooLarge,
    /// Fixed English description of what was expected.
    Syntax(String),
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleError {
    pub line: usize,
    pub kind: RuleErrorKind,
}

#[derive(Debug, Default)]
pub struct Document {
    pub rules: Vec<Rule>,
    pub definitions: Vec<Definition>,
    pub errors: Vec<RuleError>,
    pub truncated_at_limit: bool,
}

pub fn parse(text: &str) -> Document {
    let mut document = Document::default();
    for lines in split_items(text) {
        if document.rules.len() + document.definitions.len() + document.errors.len() >= limits::MAX_RULES {
            document.truncated_at_limit = true;
            break;
        }
        let item_text = lines.iter().map(|(_, line)| *line).collect::<Vec<_>>().join("\n");
        if item_text.chars().count() > limits::MAX_RULE_ITEM_CHARS {
            document.errors.push(RuleError { line: lines[0].0, kind: RuleErrorKind::TooLarge });
            continue;
        }
        let mut parser = ItemParser::new(&lines);
        let parsed = match parser.peek() {
            Ok(first) if first.is_word("define") => parser.definition().map(|d| document.definitions.push(d)),
            _ => parser.rule(truncate(&item_text, limits::MAX_ORIGINAL_TEXT_CHARS)).map(|r| document.rules.push(r)),
        };
        if let Err(error) = parsed {
            document.errors.push(error);
        }
    }
    document
}

/// Trimmed lines with their numbers, without comment lines.
fn split_items(text: &str) -> Vec<Vec<(usize, &str)>> {
    let mut items = vec![];
    let mut current = vec![];
    let mut number = 0;
    let mut rest = Some(text);
    while let Some(remaining) = rest {
        number += 1;
        let (line, next) = match remaining.find(['\r', '\n']) {
            Some(end) => {
                let after = &remaining[end..];
                (&remaining[..end], Some(after.strip_prefix("\r\n").unwrap_or(&after[1..])))
            }
            None => (remaining, None),
        };
        rest = next;
        let line = line.trim();
        if line.starts_with('#') {
            continue;
        }
        if !line.is_empty() {
            current.push((number, line));
        } else if !current.is_empty() {
            items.push(std::mem::take(&mut current));
        }
    }
    if !current.is_empty() {
        items.push(current);
    }
    items
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum TokenKind {
    End,
    Word,
    /// With its quote character.
    String(char),
    Symbol,
}
#[derive(Clone, Debug)]
struct Token {
    kind: TokenKind,
    text: String,
    line: usize,
}
impl Token {
    fn is_word(&self, word: &str) -> bool {
        self.kind == TokenKind::Word && self.text.eq_ignore_ascii_case(word)
    }
    fn is_symbol(&self, symbol: &str) -> bool {
        self.kind == TokenKind::Symbol && self.text == symbol
    }
}

type Parsed<T> = Result<T, RuleError>;

fn syntax<T>(line: usize, reason: impl Into<String>) -> Parsed<T> {
    Err(RuleError { line, kind: RuleErrorKind::Syntax(reason.into()) })
}
fn is_word_char(c: char) -> bool {
    c.is_alphanumeric() || matches!(c, '_' | '-' | '.')
}

/// Recursive descent over one item; the nesting depth is fixed by the grammar.
struct ItemParser {
    text: Vec<char>,
    /// Source line of each character.
    lines: Vec<usize>,
    position: usize,
    tokens: usize,
}

impl ItemParser {
    fn new(item: &[(usize, &str)]) -> Self {
        let mut parser = Self { text: vec![], lines: vec![], position: 0, tokens: 0 };
        for (line, text) in item {
            parser.text.extend(text.chars().chain(['\n']));
            parser.lines.resize(parser.text.len(), *line);
        }
        parser
    }

    fn definition(&mut self) -> Parsed<Definition> {
        self.next()?;
        let kind = self.next()?;
        let is_list = kind.is_word("list");
        if !is_list && !kind.is_word("string") {
            return syntax(kind.line, "expected 'list' or 'string'");
        }
        let name = self.next()?;
        if name.kind != TokenKind::Word {
            return syntax(name.line, "expected a name");
        }
        self.expect("=")?;
        let values = if is_list { self.braced_list()? } else { vec![self.string()?] };
        self.expect_end()?;
        Ok(Definition { name: name.text, values })
    }

    fn rule(&mut self, text: &str) -> Parsed<Rule> {
        let line = self.peek()?.line;
        let mut name = None;
        let mut accounts = None;
        if self.peek()?.is_symbol("[") {
            self.next()?;
            loop {
                let attribute = self.next()?;
                self.expect("=")?;
                if attribute.is_word("name") {
                    let value = self.string()?;
                    name = Some(match value.kind {
                        StringKind::Regex => return syntax(attribute.line, "invalid rule name"),
                        StringKind::Reference => format!("${}", value.text),
                        _ => value.text,
                    });
                } else if attribute.is_word("account") {
                    accounts = Some(self.string_or_list()?);
                } else {
                    return syntax(attribute.line, "unknown rule attribute");
                }
                let separator = self.next()?;
                if separator.is_symbol("]") {
                    break;
                }
                if !separator.is_symbol(",") {
                    return syntax(separator.line, "expected ',' or ']'");
                }
            }
        }

        let mut cnf = vec![];
        let mut group = vec![self.condition()?];
        loop {
            let token = self.next()?;
            if token.is_symbol("->") {
                cnf.push(group);
                break;
            }
            // OR binds more strongly than AND.
            if token.is_word("or") {
                group.push(self.condition()?);
            } else if token.is_word("and") {
                cnf.push(std::mem::replace(&mut group, vec![self.condition()?]));
            } else {
                return syntax(token.line, "expected 'and', 'or' or '->'");
            }
        }
        let mut actions = vec![self.action()?];
        while self.peek()?.is_symbol(",") {
            self.next()?;
            actions.push(self.action()?);
        }
        self.expect_end()?;
        Ok(Rule { name, accounts, cnf, actions, line, text: text.to_owned() })
    }

    fn condition(&mut self) -> Parsed<Condition> {
        let line = self.peek()?.line;
        let mut areas = vec![self.area()?];
        let mut join = AreaJoin::Single;
        loop {
            let token = self.peek()?;
            let next = if token.is_symbol("+") {
                AreaJoin::Plus
            } else if token.is_word("or") {
                AreaJoin::Or
            } else if token.is_word("and") {
                AreaJoin::And
            } else {
                break;
            };
            if join != AreaJoin::Single && join != next {
                return syntax(token.line, "mixed area joins");
            }
            join = next;
            self.next()?;
            areas.push(self.area()?);
        }
        let mut not = false;
        if self.peek()?.is_word("not") {
            self.next()?;
            not = true;
        }
        let token = self.next()?;
        let predicate = match token.text.to_ascii_lowercase().as_str() {
            _ if token.kind != TokenKind::Word => return syntax(token.line, "expected a predicate"),
            "contains" => Predicate::Contains,
            "equals" => Predicate::Equals,
            "begins" => {
                self.expect_word("with")?;
                Predicate::BeginsWith
            }
            "ends" => {
                self.expect_word("with")?;
                Predicate::EndsWith
            }
            "is" => {
                self.expect_word("empty")?;
                Predicate::IsEmpty
            }
            _ => return syntax(token.line, "expected a predicate"),
        };
        if join == AreaJoin::Plus && !matches!(predicate, Predicate::Contains | Predicate::IsEmpty) {
            return syntax(token.line, "'+' is allowed only with 'contains' or 'is empty'");
        }
        let mut quantor = Quantor::Single;
        let mut values = vec![];
        if predicate != Predicate::IsEmpty {
            let start = (self.position, self.tokens);
            let first = self.next()?;
            let named = [("any", Quantor::Any), ("all", Quantor::All), ("none", Quantor::None)];
            match named.into_iter().find(|(word, _)| first.is_word(word)) {
                Some((_, found)) if self.next()?.is_word("of") => {
                    quantor = found;
                    if self.peek()?.is_symbol("{") {
                        values = self.braced_list()?;
                    } else {
                        values.push(self.string()?);
                        if values[0].kind != StringKind::Reference {
                            return syntax(self.peek()?.line, "expected a list");
                        }
                    }
                }
                _ => {
                    (self.position, self.tokens) = start;
                    values.push(self.string()?);
                }
            }
        }
        // "not none of" is "any of".
        if not && quantor == Quantor::None {
            not = false;
            quantor = Quantor::Any;
        }
        Ok(Condition { areas, join, not, predicate, quantor, values, line })
    }

    fn area(&mut self) -> Parsed<Area> {
        let mut token = self.next()?;
        let raw = token.is_symbol("<");
        if raw {
            token = self.next()?;
            self.expect(">")?;
        }
        if token.kind != TokenKind::Word || token.text.chars().count() < 2 {
            return syntax(token.line, "expected an area name");
        }
        Ok(Area { name: token.text, raw })
    }

    fn action(&mut self) -> Parsed<ActionCall> {
        let name = self.next()?;
        if name.kind != TokenKind::Word {
            return syntax(name.line, "expected an action");
        }
        let mut parameters = vec![];
        if self.peek()?.is_symbol("(") {
            self.next()?;
            loop {
                parameters.push(self.raw_parameter()?);
                let separator = self.next()?;
                if separator.is_symbol(")") {
                    break;
                }
                if !separator.is_symbol(",") {
                    return syntax(separator.line, "expected ',' or ')'");
                }
            }
        }
        Ok(ActionCall { name: name.text, parameters, line: name.line })
    }

    fn string_or_list(&mut self) -> Parsed<Vec<PopManString>> {
        if self.peek()?.is_symbol("{") { self.braced_list() } else { Ok(vec![self.string()?]) }
    }

    fn braced_list(&mut self) -> Parsed<Vec<PopManString>> {
        self.expect("{")?;
        let mut values = vec![];
        loop {
            if values.len() >= limits::MAX_DEFINITION_VALUES {
                return syntax(self.peek()?.line, "list too long");
            }
            values.push(self.string()?);
            let separator = self.next()?;
            if separator.is_symbol("}") {
                return Ok(values);
            }
            if !separator.is_symbol(",") {
                return syntax(separator.line, "expected ',' or '}'");
            }
        }
    }

    fn string(&mut self) -> Parsed<PopManString> {
        let token = self.next()?;
        let (kind, text) = match token.kind {
            TokenKind::String('\'') => (StringKind::Word, token.text),
            TokenKind::String(_) => (StringKind::Substring, token.text),
            TokenKind::Word if token.is_word("regex") && self.peek()?.is_symbol(":") => {
                self.next()?;
                let pattern = self.next()?;
                if !matches!(pattern.kind, TokenKind::String(_)) {
                    return syntax(pattern.line, "expected a quoted regular expression");
                }
                (StringKind::Regex, pattern.text)
            }
            TokenKind::Word => (StringKind::Reference, token.text),
            TokenKind::Symbol if token.is_symbol("$") => {
                let name = self.next()?;
                if name.kind != TokenKind::Word {
                    return syntax(name.line, "expected a name after '$'");
                }
                (StringKind::Reference, name.text)
            }
            _ => return syntax(token.line, "expected a string"),
        };
        Ok(PopManString { kind, text })
    }

    fn expect(&mut self, symbol: &str) -> Parsed<()> {
        let token = self.next()?;
        if token.is_symbol(symbol) { Ok(()) } else { syntax(token.line, format!("expected '{symbol}'")) }
    }
    fn expect_word(&mut self, word: &str) -> Parsed<()> {
        let token = self.next()?;
        if token.is_word(word) { Ok(()) } else { syntax(token.line, format!("expected '{word}'")) }
    }
    fn expect_end(&mut self) -> Parsed<()> {
        let token = self.next()?;
        if token.kind == TokenKind::End { Ok(()) } else { syntax(token.line, "unexpected text") }
    }

    fn peek(&mut self) -> Parsed<Token> {
        let start = (self.position, self.tokens);
        let token = self.next();
        (self.position, self.tokens) = start;
        token
    }

    fn char_at(&self, position: usize) -> Option<char> {
        self.text.get(position).copied()
    }
    fn is_arrow(&self, position: usize) -> bool {
        self.char_at(position) == Some('-') && self.char_at(position + 1) == Some('>')
    }
    fn skip_while(&mut self, condition: impl Fn(char) -> bool) {
        while self.char_at(self.position).is_some_and(&condition) {
            self.position += 1;
        }
    }
    fn slice(&self, start: usize) -> String {
        self.text[start..self.position].iter().collect()
    }

    /// A quoted string, or the text up to the next ',' or ')'. `#` is part of it, as in `Color(#RRGGBB)`.
    fn raw_parameter(&mut self) -> Parsed<String> {
        self.skip_while(char::is_whitespace);
        if matches!(self.char_at(self.position), Some('"' | '\'')) {
            return self.next().map(|t| t.text);
        }
        let start = self.position;
        self.skip_while(|c| !matches!(c, ',' | ')' | '\n'));
        Ok(self.slice(start).trim().to_owned())
    }

    fn next(&mut self) -> Parsed<Token> {
        loop {
            self.skip_while(char::is_whitespace);
            if self.char_at(self.position) != Some('#') {
                break;
            }
            self.skip_while(|c| c != '\n');
        }
        let line = self.lines.get(self.position).or(self.lines.last()).copied().unwrap_or(0);
        let token = |kind, text| Ok(Token { kind, text, line });
        let Some(c) = self.char_at(self.position) else {
            return token(TokenKind::End, String::new());
        };
        self.tokens += 1;
        if self.tokens > limits::MAX_RULE_TOKENS {
            return syntax(line, "too many tokens");
        }
        if self.is_arrow(self.position) {
            self.position += 2;
            return token(TokenKind::Symbol, "->".into());
        }
        if matches!(c, '"' | '\'') {
            return token(TokenKind::String(c), self.quoted(c, line)?);
        }
        let start = self.position;
        if is_word_char(c) {
            // "From->" ends the word before the arrow.
            let mut end = start + 1;
            while self.char_at(end).is_some_and(is_word_char) && !self.is_arrow(end) {
                end += 1;
            }
            self.position = end;
            return token(TokenKind::Word, self.slice(start));
        }
        self.position += 1;
        token(TokenKind::Symbol, c.into())
    }

    /// `~` escapes the next character.
    fn quoted(&mut self, quote: char, line: usize) -> Parsed<String> {
        let mut result = String::new();
        let mut position = self.position + 1;
        while let Some(c) = self.char_at(position) {
            position += 1;
            match self.char_at(position) {
                Some(escaped) if c == '~' => {
                    result.push(escaped);
                    position += 1;
                }
                _ if c == quote => {
                    self.position = position;
                    return Ok(result);
                }
                _ => result.push(c),
            }
        }
        syntax(line, "unterminated string")
    }
}
