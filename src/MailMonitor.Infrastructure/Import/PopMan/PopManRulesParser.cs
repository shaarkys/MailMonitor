using System.Text;

namespace MailMonitor.Infrastructure.Import.PopMan;

internal enum PopManStringKind
{
    /// <summary><c>"text"</c>: case-insensitive substring.</summary>
    Substring,

    /// <summary><c>'text'</c>: case-insensitive whole word.</summary>
    Word,

    /// <summary><c>regex:"pattern"</c>: case-sensitive ECMAScript regex.</summary>
    Regex,

    /// <summary>A named string or list (<c>$Name</c> or <c>Name</c>).</summary>
    Reference,
}

internal sealed record PopManString(PopManStringKind Kind, string Text);

internal enum PopManAreaJoin
{
    Single,
    Plus,
    Or,
    And,
}

internal enum PopManPredicate
{
    Contains,
    Equals,
    BeginsWith,
    EndsWith,
    IsEmpty,
}

internal enum PopManQuantor
{
    /// <summary>A single string argument (or none for <c>is empty</c>).</summary>
    Single,
    Any,
    All,
    None,
}

internal sealed record PopManArea(string Name, bool Raw);

internal sealed record PopManCondition(
    IReadOnlyList<PopManArea> Areas,
    PopManAreaJoin Join,
    bool Not,
    PopManPredicate Predicate,
    PopManQuantor Quantor,
    IReadOnlyList<PopManString> Values,
    int Line);

internal sealed record PopManActionCall(string Name, IReadOnlyList<string> Parameters, int Line);

internal sealed record PopManRule(
    string? Name,
    IReadOnlyList<PopManString>? Accounts,
    IReadOnlyList<IReadOnlyList<PopManCondition>> Cnf,
    IReadOnlyList<PopManActionCall> Actions,
    int Line,
    string Text);

/// <summary>A named list or string definition.</summary>
internal sealed record PopManDefinition(string Name, bool IsList, IReadOnlyList<PopManString> Values, int Line);

/// <summary>An item that could not be parsed.</summary>
internal sealed record PopManRuleError(int Line, string Text, string Reason);

internal sealed record PopManRulesDocument(
    IReadOnlyList<PopManRule> Rules,
    IReadOnlyList<PopManDefinition> Definitions,
    IReadOnlyList<PopManRuleError> Errors,
    bool TruncatedAtLimit);

/// <summary>
/// Parser for PopMan's rules file (popman.md §6.1–§6.2). Items are separated by blank lines; <c>#</c> starts a comment
/// outside quotes; strings use <c>"</c> or <c>'</c> with <c>~</c> as escape. Every item is parsed independently: a
/// malformed item becomes a <see cref="PopManRuleError"/> with its line number and never aborts the file. Nothing is
/// evaluated or executed.
/// </summary>
internal static class PopManRulesParser
{
    public static PopManRulesDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var rules = new List<PopManRule>();
        var definitions = new List<PopManDefinition>();
        var errors = new List<PopManRuleError>();
        var truncated = false;

        foreach (var item in SplitItems(text))
        {
            if (rules.Count + definitions.Count + errors.Count >= ImportLimits.MaxRules)
            {
                truncated = true;
                break;
            }

            var itemText = string.Join('\n', item.Select(l => l.Text));
            if (itemText.Length > ImportLimits.MaxRuleItemChars)
            {
                errors.Add(new PopManRuleError(item[0].Line, Truncate(itemText), "too-large"));
                continue;
            }

            try
            {
                var parser = new ItemParser(item);
                var parsed = parser.ParseItem();
                switch (parsed)
                {
                    case PopManDefinition definition:
                        definitions.Add(definition);
                        break;
                    case PopManRule rule:
                        rules.Add(rule with { Text = Truncate(itemText) });
                        break;
                }
            }
            catch (RuleSyntaxException exception)
            {
                errors.Add(new PopManRuleError(exception.Line, Truncate(itemText), exception.Message));
            }
        }

        return new PopManRulesDocument(rules, definitions, errors, truncated);
    }

    private static string Truncate(string text) =>
        text.Length <= ImportLimits.MaxOriginalTextChars ? text : text[..ImportLimits.MaxOriginalTextChars];

    /// <summary>Lines are trimmed; comment lines are dropped; blank lines separate items.</summary>
    private static List<List<(int Line, string Text)>> SplitItems(string text)
    {
        var items = new List<List<(int, string)>>();
        var current = new List<(int, string)>();
        var lineNumber = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] is not ('\r' or '\n'))
            {
                continue;
            }

            lineNumber++;
            var line = text[start..i].Trim();
            if (i < text.Length && text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }

            start = i + 1;
            if (line.StartsWith('#'))
            {
                continue;
            }

            if (line.Length == 0)
            {
                if (current.Count > 0)
                {
                    items.Add(current);
                    current = [];
                }

                continue;
            }

            current.Add((lineNumber, line));
        }

        if (current.Count > 0)
        {
            items.Add(current);
        }

        return items;
    }

    private sealed class RuleSyntaxException(int line, string message) : Exception(message)
    {
        public int Line { get; } = line;
    }

    private enum TokenKind
    {
        End,
        Word,
        String,
        Symbol,
    }

    private readonly record struct Token(TokenKind Kind, string Text, char Quote, int Line)
    {
        public bool IsWord(string word) => Kind == TokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public bool IsSymbol(string symbol) => Kind == TokenKind.Symbol && string.Equals(Text, symbol, StringComparison.Ordinal);
    }

    /// <summary>Recursive-descent parser over one item with an on-demand lexer.</summary>
    private sealed class ItemParser
    {
        private readonly string _text;
        private readonly int[] _lineOf;
        private int _position;
        private int _tokenCount;

        public ItemParser(List<(int Line, string Text)> lines)
        {
            var builder = new StringBuilder();
            var lineOf = new List<int>();
            foreach (var (line, text) in lines)
            {
                builder.Append(text).Append('\n');
                lineOf.AddRange(Enumerable.Repeat(line, text.Length + 1));
            }

            _text = builder.ToString();
            _lineOf = [.. lineOf];
        }

        private int CurrentLine => _lineOf.Length == 0 ? 0 : _lineOf[Math.Min(_position, _lineOf.Length - 1)];

        public object ParseItem()
        {
            var first = Peek();
            if (first.IsWord("define"))
            {
                return ParseDefinition();
            }

            return ParseRule();
        }

        private PopManDefinition ParseDefinition()
        {
            var line = Next().Line;
            var kind = Next();
            var isList = kind.IsWord("list");
            if (!isList && !kind.IsWord("string"))
            {
                throw Error(kind, "expected 'list' or 'string'");
            }

            var name = Next();
            if (name.Kind != TokenKind.Word)
            {
                throw Error(name, "expected a name");
            }

            Expect("=");
            var values = isList ? ParseBracedList() : [ParseString()];
            ExpectEnd();
            return new PopManDefinition(name.Text, isList, values, line);
        }

        private PopManRule ParseRule()
        {
            var line = Peek().Line;
            string? name = null;
            IReadOnlyList<PopManString>? accounts = null;

            if (Peek().IsSymbol("["))
            {
                Next();
                while (true)
                {
                    var attribute = Next();
                    Expect("=");
                    if (attribute.IsWord("name"))
                    {
                        var value = ParseString();
                        if (value.Kind is PopManStringKind.Regex)
                        {
                            throw Error(attribute, "invalid rule name");
                        }

                        name = value.Kind == PopManStringKind.Reference ? "$" + value.Text : value.Text;
                    }
                    else if (attribute.IsWord("account"))
                    {
                        accounts = Peek().IsSymbol("{") ? ParseBracedList() : [ParseString()];
                    }
                    else
                    {
                        throw Error(attribute, "unknown rule attribute");
                    }

                    var separator = Next();
                    if (separator.IsSymbol("]"))
                    {
                        break;
                    }

                    if (!separator.IsSymbol(","))
                    {
                        throw Error(separator, "expected ',' or ']'");
                    }
                }
            }

            var cnf = new List<IReadOnlyList<PopManCondition>>();
            var orGroup = new List<PopManCondition> { ParseCondition() };
            while (true)
            {
                var token = Peek();
                if (token.IsSymbol("->"))
                {
                    Next();
                    break;
                }

                if (token.IsWord("or"))
                {
                    Next();
                    orGroup.Add(ParseCondition());
                }
                else if (token.IsWord("and"))
                {
                    // OR binds more strongly than AND: split the chain at each AND (popman.md §6.2).
                    Next();
                    cnf.Add(orGroup);
                    orGroup = [ParseCondition()];
                }
                else
                {
                    throw Error(token, "expected 'and', 'or' or '->'");
                }
            }

            cnf.Add(orGroup);

            var actions = new List<PopManActionCall> { ParseAction() };
            while (Peek().IsSymbol(","))
            {
                Next();
                actions.Add(ParseAction());
            }

            ExpectEnd();
            return new PopManRule(name, accounts, cnf, actions, line, string.Empty);
        }

        private PopManCondition ParseCondition()
        {
            var line = Peek().Line;
            var areas = new List<PopManArea> { ParseArea() };
            var join = PopManAreaJoin.Single;
            while (true)
            {
                var token = Peek();
                var next = token.IsSymbol("+") ? PopManAreaJoin.Plus
                    : token.IsWord("or") ? PopManAreaJoin.Or
                    : token.IsWord("and") ? PopManAreaJoin.And
                    : PopManAreaJoin.Single;
                if (next == PopManAreaJoin.Single)
                {
                    break;
                }

                if (join != PopManAreaJoin.Single && join != next)
                {
                    throw Error(token, "mixed area joins");
                }

                join = next;
                Next();
                areas.Add(ParseArea());
            }

            var not = false;
            if (Peek().IsWord("not"))
            {
                Next();
                not = true;
            }

            var predicateToken = Next();
            PopManPredicate predicate;
            if (predicateToken.IsWord("contains"))
            {
                predicate = PopManPredicate.Contains;
            }
            else if (predicateToken.IsWord("equals"))
            {
                predicate = PopManPredicate.Equals;
            }
            else if (predicateToken.IsWord("begins"))
            {
                ExpectWord("with");
                predicate = PopManPredicate.BeginsWith;
            }
            else if (predicateToken.IsWord("ends"))
            {
                ExpectWord("with");
                predicate = PopManPredicate.EndsWith;
            }
            else if (predicateToken.IsWord("is"))
            {
                ExpectWord("empty");
                predicate = PopManPredicate.IsEmpty;
            }
            else
            {
                throw Error(predicateToken, "expected a predicate");
            }

            if (join == PopManAreaJoin.Plus && predicate is not (PopManPredicate.Contains or PopManPredicate.IsEmpty))
            {
                throw Error(predicateToken, "'+' is allowed only with 'contains' or 'is empty'");
            }

            if (predicate == PopManPredicate.IsEmpty)
            {
                return new PopManCondition(areas, join, not, predicate, PopManQuantor.Single, [], line);
            }

            var quantor = PopManQuantor.Single;
            IReadOnlyList<PopManString> values;
            var first = Peek();
            if ((first.IsWord("any") || first.IsWord("all") || first.IsWord("none")) && PeekSecond().IsWord("of"))
            {
                Next();
                Next();
                quantor = first.IsWord("any") ? PopManQuantor.Any : first.IsWord("all") ? PopManQuantor.All : PopManQuantor.None;
                values = Peek().IsSymbol("{") ? ParseBracedList() : [ParseReference()];
            }
            else
            {
                values = [ParseString()];
            }

            // "not none of" is normalised to "any of" (popman.md §6.2).
            if (not && quantor == PopManQuantor.None)
            {
                not = false;
                quantor = PopManQuantor.Any;
            }

            return new PopManCondition(areas, join, not, predicate, quantor, values, line);
        }

        private PopManArea ParseArea()
        {
            var token = Next();
            if (token.IsSymbol("<"))
            {
                var name = Next();
                Expect(">");
                return ValidateArea(name, raw: true);
            }

            return ValidateArea(token, raw: false);
        }

        private static PopManArea ValidateArea(Token token, bool raw)
        {
            if (token.Kind != TokenKind.Word || token.Text.Length < 2)
            {
                throw Error(token, "expected an area name");
            }

            return new PopManArea(token.Text, raw);
        }

        private PopManActionCall ParseAction()
        {
            var name = Next();
            if (name.Kind != TokenKind.Word)
            {
                throw Error(name, "expected an action");
            }

            var parameters = new List<string>();
            if (Peek().IsSymbol("("))
            {
                Next();
                while (true)
                {
                    parameters.Add(ReadRawParameter());
                    var separator = Next();
                    if (separator.IsSymbol(")"))
                    {
                        break;
                    }

                    if (!separator.IsSymbol(","))
                    {
                        throw Error(separator, "expected ',' or ')'");
                    }
                }
            }

            return new PopManActionCall(name.Text, parameters, name.Line);
        }

        private List<PopManString> ParseBracedList()
        {
            Expect("{");
            var values = new List<PopManString>();
            while (true)
            {
                if (values.Count >= ImportLimits.MaxDefinitionValues)
                {
                    throw Error(Peek(), "list too long");
                }

                values.Add(ParseString());
                var separator = Next();
                if (separator.IsSymbol("}"))
                {
                    return values;
                }

                if (!separator.IsSymbol(","))
                {
                    throw Error(separator, "expected ',' or '}'");
                }
            }
        }

        private PopManString ParseString()
        {
            var token = Next();
            switch (token.Kind)
            {
                case TokenKind.String:
                    return new PopManString(token.Quote == '\'' ? PopManStringKind.Word : PopManStringKind.Substring, token.Text);
                case TokenKind.Word when token.IsWord("regex") && Peek().IsSymbol(":"):
                    Next();
                    var pattern = Next();
                    if (pattern.Kind != TokenKind.String)
                    {
                        throw Error(pattern, "expected a quoted regular expression");
                    }

                    return new PopManString(PopManStringKind.Regex, pattern.Text);
                case TokenKind.Word:
                    return new PopManString(PopManStringKind.Reference, token.Text);
                case TokenKind.Symbol when token.IsSymbol("$"):
                    var name = Next();
                    if (name.Kind != TokenKind.Word)
                    {
                        throw Error(name, "expected a name after '$'");
                    }

                    return new PopManString(PopManStringKind.Reference, name.Text);
                default:
                    throw Error(token, "expected a string");
            }
        }

        private PopManString ParseReference()
        {
            var value = ParseString();
            if (value.Kind != PopManStringKind.Reference)
            {
                throw Error(Peek(), "expected a list");
            }

            return value;
        }

        private void Expect(string symbol)
        {
            var token = Next();
            if (!token.IsSymbol(symbol))
            {
                throw Error(token, "expected '" + symbol + "'");
            }
        }

        private void ExpectWord(string word)
        {
            var token = Next();
            if (!token.IsWord(word))
            {
                throw Error(token, "expected '" + word + "'");
            }
        }

        private void ExpectEnd()
        {
            var token = Next();
            if (token.Kind != TokenKind.End)
            {
                throw Error(token, "unexpected text");
            }
        }

        private static RuleSyntaxException Error(Token token, string reason) => new(token.Line, reason);

        private Token Peek()
        {
            var saved = (_position, _tokenCount);
            var token = Next();
            (_position, _tokenCount) = saved;
            return token;
        }

        private Token PeekSecond()
        {
            var saved = (_position, _tokenCount);
            Next();
            var token = Next();
            (_position, _tokenCount) = saved;
            return token;
        }

        /// <summary>An action parameter: a quoted string, or raw text up to the next ',' or ')'.</summary>
        private string ReadRawParameter()
        {
            // '#' is part of a parameter here (Color(#RRGGBB)), so only whitespace is skipped.
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
            {
                _position++;
            }

            if (_position < _text.Length && _text[_position] is '"' or '\'')
            {
                return Next().Text;
            }

            var start = _position;
            while (_position < _text.Length && _text[_position] is not (',' or ')' or '\n'))
            {
                _position++;
            }

            return _text[start.._position].Trim();
        }

        private void SkipWhitespaceAndComments()
        {
            while (_position < _text.Length)
            {
                var c = _text[_position];
                if (char.IsWhiteSpace(c))
                {
                    _position++;
                }
                else if (c == '#')
                {
                    while (_position < _text.Length && _text[_position] != '\n')
                    {
                        _position++;
                    }
                }
                else
                {
                    break;
                }
            }
        }

        private Token Next()
        {
            SkipWhitespaceAndComments();
            var line = CurrentLine;
            if (_position >= _text.Length)
            {
                return new Token(TokenKind.End, string.Empty, '\0', line);
            }

            if (++_tokenCount > ImportLimits.MaxRuleTokens)
            {
                throw new RuleSyntaxException(line, "too many tokens");
            }

            var c = _text[_position];
            if (c is '"' or '\'')
            {
                return ReadString(c, line);
            }

            if (c == '-' && _position + 1 < _text.Length && _text[_position + 1] == '>')
            {
                _position += 2;
                return new Token(TokenKind.Symbol, "->", '\0', line);
            }

            if (IsWordChar(c))
            {
                var start = _position;
                while (_position < _text.Length && IsWordChar(_text[_position]))
                {
                    // "From->" must end the word before the arrow.
                    if (_text[_position] == '-' && _position + 1 < _text.Length && _text[_position + 1] == '>')
                    {
                        break;
                    }

                    _position++;
                }

                return new Token(TokenKind.Word, _text[start.._position], '\0', line);
            }

            _position++;
            return new Token(TokenKind.Symbol, c.ToString(), '\0', line);
        }

        private Token ReadString(char quote, int line)
        {
            _position++;
            var builder = new StringBuilder();
            while (_position < _text.Length)
            {
                var c = _text[_position++];
                if (c == '~' && _position < _text.Length)
                {
                    builder.Append(_text[_position++]);
                    continue;
                }

                if (c == quote)
                {
                    return new Token(TokenKind.String, builder.ToString(), quote, line);
                }

                builder.Append(c);
            }

            throw new RuleSyntaxException(line, "unterminated string");
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';
    }
}
