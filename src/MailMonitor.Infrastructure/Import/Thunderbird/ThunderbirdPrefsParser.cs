using System.Globalization;
using System.Text;

namespace MailMonitor.Infrastructure.Import.Thunderbird;

/// <summary>A preference value: exactly one of the properties is set.</summary>
internal sealed record PrefValue(string? Text, int? Number, bool? Flag);

/// <summary>Parsed <c>prefs.js</c>: preference name → value (last assignment wins), plus the number of skipped statements.</summary>
internal sealed record ThunderbirdPrefs(IReadOnlyDictionary<string, PrefValue> Values, int ErrorCount, bool TruncatedAtLimit)
{
    public string? GetString(string name) => Values.TryGetValue(name, out var value) ? value.Text : null;

    public int? GetInt(string name) => Values.TryGetValue(name, out var value) ? value.Number : null;

    public bool? GetBool(string name) => Values.TryGetValue(name, out var value) ? value.Flag : null;
}

/// <summary>
/// Strict tokenizer for Mozilla preference files, following the libpref grammar
/// (<c>modules/libpref/parser/src/lib.rs</c>): statements <c>user_pref|pref|sticky_pref(name, value[, sticky|locked]);</c>,
/// string (single or double quoted; escapes <c>\" \' \\ \n \r \xNN \uNNNN</c>), 32-bit integer and boolean values,
/// and <c>#</c>, <c>//</c> and <c>/* */</c> comments. It is a data parser only: nothing is evaluated or executed. On a
/// syntax error it skips to the next <c>;</c>, as libpref does, and counts the error.
/// </summary>
internal static class ThunderbirdPrefsParser
{
    public static ThunderbirdPrefs Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var values = new Dictionary<string, PrefValue>(StringComparer.Ordinal);
        var errors = 0;
        var truncated = false;
        var lexer = new Lexer(text);

        while (true)
        {
            try
            {
                var start = lexer.Next();
                if (start.Kind == TokenKind.End)
                {
                    break;
                }

                if (values.Count >= ImportLimits.MaxPrefs)
                {
                    truncated = true;
                    break;
                }

                if (start.Kind != TokenKind.Identifier || start.Text is not ("user_pref" or "pref" or "sticky_pref"))
                {
                    throw new FormatException("statement");
                }

                lexer.Expect('(');
                var name = lexer.Next();
                if (name.Kind != TokenKind.String)
                {
                    throw new FormatException("name");
                }

                lexer.Expect(',');
                var valueToken = lexer.Next();
                var value = valueToken.Kind switch
                {
                    TokenKind.String => new PrefValue(valueToken.Text, null, null),
                    TokenKind.Integer => new PrefValue(null, valueToken.Number, null),
                    TokenKind.Identifier when valueToken.Text == "true" => new PrefValue(null, null, true),
                    TokenKind.Identifier when valueToken.Text == "false" => new PrefValue(null, null, false),
                    _ => throw new FormatException("value"),
                };

                var next = lexer.Next();
                while (next.Kind == TokenKind.Symbol && next.Symbol == ',')
                {
                    // Attributes exist only in default pref files; prefs.js (user_pref) has none.
                    if (start.Text == "user_pref")
                    {
                        throw new FormatException("attribute");
                    }

                    var attribute = lexer.Next();
                    if (attribute.Kind != TokenKind.Identifier || attribute.Text is not ("sticky" or "locked"))
                    {
                        throw new FormatException("attribute");
                    }

                    next = lexer.Next();
                }

                if (next.Kind != TokenKind.Symbol || next.Symbol != ')')
                {
                    throw new FormatException(")");
                }

                lexer.Expect(';');
                values[name.Text] = value;
            }
            catch (FormatException)
            {
                errors++;
                lexer.SkipPastSemicolon();
            }
        }

        return new ThunderbirdPrefs(values, errors, truncated);
    }

    private enum TokenKind
    {
        End,
        Identifier,
        String,
        Integer,
        Symbol,
        Invalid,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Number, char Symbol);

    private sealed class Lexer(string text)
    {
        private int _position;
        private bool _lastWasSemicolon;

        public void Expect(char symbol)
        {
            var token = Next();
            if (token.Kind != TokenKind.Symbol || token.Symbol != symbol)
            {
                throw new FormatException(symbol.ToString());
            }
        }

        public void SkipPastSemicolon()
        {
            // The failing token was the ';' itself: recovery is already complete.
            if (_lastWasSemicolon)
            {
                return;
            }

            while (_position < text.Length)
            {
                var c = text[_position];
                if (c is '"' or '\'')
                {
                    // Finish the string so a ';' inside it does not end recovery early.
                    try
                    {
                        _position++;
                        ReadStringBody(c);
                    }
                    catch (FormatException)
                    {
                        return;
                    }

                    continue;
                }

                _position++;
                if (c == ';')
                {
                    return;
                }
            }
        }

        public Token Next()
        {
            // Cleared first so a token that fails to lex is never mistaken for a completed ';'.
            _lastWasSemicolon = false;
            var token = NextCore();
            _lastWasSemicolon = token.Kind == TokenKind.Symbol && token.Symbol == ';';
            return token;
        }

        private Token NextCore()
        {
            SkipTrivia();
            if (_position >= text.Length || text[_position] == '\0')
            {
                _position = text.Length;
                return new Token(TokenKind.End, string.Empty, 0, '\0');
            }

            var c = text[_position];
            if (c is '"' or '\'')
            {
                _position++;
                return new Token(TokenKind.String, ReadStringBody(c), 0, '\0');
            }

            if (char.IsAsciiDigit(c) || ((c is '+' or '-') && _position + 1 < text.Length && char.IsAsciiDigit(text[_position + 1])))
            {
                return ReadInteger();
            }

            if (char.IsAsciiLetter(c) || c == '_')
            {
                var start = _position;
                while (_position < text.Length && (char.IsAsciiLetterOrDigit(text[_position]) || text[_position] == '_'))
                {
                    _position++;
                }

                return new Token(TokenKind.Identifier, text[start.._position], 0, '\0');
            }

            _position++;
            return c is '(' or ')' or ',' or ';'
                ? new Token(TokenKind.Symbol, string.Empty, 0, c)
                : new Token(TokenKind.Invalid, string.Empty, 0, c);
        }

        private Token ReadInteger()
        {
            var start = _position;
            if (text[_position] is '+' or '-')
            {
                _position++;
            }

            while (_position < text.Length && char.IsAsciiDigit(text[_position]))
            {
                _position++;
            }

            // A digit run may not run into an identifier ("123abc").
            if (_position < text.Length && (char.IsAsciiLetter(text[_position]) || text[_position] == '_'))
            {
                throw new FormatException("integer");
            }

            var literal = text[start.._position];
            if (!int.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                throw new FormatException("integer range");
            }

            return new Token(TokenKind.Integer, literal, number, '\0');
        }

        /// <summary>Reads a string after its opening quote. On an invalid escape the rest of the string is consumed first.</summary>
        private string ReadStringBody(char quote)
        {
            var start = _position;
            try
            {
                return ReadStringBodyCore(quote);
            }
            catch (FormatException)
            {
                _position = start;
                SkipStringBody(quote);
                throw;
            }
        }

        private void SkipStringBody(char quote)
        {
            while (_position < text.Length)
            {
                var c = text[_position++];
                if (c == '\\' && _position < text.Length)
                {
                    _position++;
                }
                else if (c == quote)
                {
                    return;
                }
            }
        }

        private string ReadStringBodyCore(char quote)
        {
            var builder = new StringBuilder();
            while (_position < text.Length)
            {
                var c = text[_position++];
                if (c == quote)
                {
                    return builder.ToString();
                }

                if (c == '\0')
                {
                    break;
                }

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (_position >= text.Length)
                {
                    break;
                }

                var escape = text[_position++];
                switch (escape)
                {
                    case '"':
                    case '\'':
                    case '\\':
                        builder.Append(escape);
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 'r':
                        builder.Append('\r');
                        break;
                    case 'x':
                        var byteValue = ReadHex(2);
                        if (byteValue == 0)
                        {
                            throw new FormatException("\\x00");
                        }

                        builder.Append((char)byteValue);
                        break;
                    case 'u':
                        var unit = ReadHex(4);
                        if (unit == 0)
                        {
                            throw new FormatException("\\u0000");
                        }

                        if (char.IsHighSurrogate((char)unit))
                        {
                            // A high surrogate must be followed by an escaped low surrogate.
                            if (_position + 1 < text.Length && text[_position] == '\\' && text[_position + 1] == 'u')
                            {
                                _position += 2;
                                var low = ReadHex(4);
                                if (!char.IsLowSurrogate((char)low))
                                {
                                    throw new FormatException("surrogate");
                                }

                                builder.Append((char)unit).Append((char)low);
                                break;
                            }

                            throw new FormatException("surrogate");
                        }

                        if (char.IsLowSurrogate((char)unit))
                        {
                            throw new FormatException("surrogate");
                        }

                        builder.Append((char)unit);
                        break;
                    default:
                        throw new FormatException("escape");
                }
            }

            throw new FormatException("unterminated string");
        }

        private int ReadHex(int digits)
        {
            if (_position + digits > text.Length)
            {
                throw new FormatException("hex");
            }

            var span = text.AsSpan(_position, digits);
            if (!int.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) || span.ContainsAny('+', '-'))
            {
                throw new FormatException("hex");
            }

            _position += digits;
            return value;
        }

        private void SkipTrivia()
        {
            while (_position < text.Length)
            {
                var c = text[_position];
                if (c is ' ' or '\t' or '\v' or '\f' or '\r' or '\n')
                {
                    _position++;
                }
                else if (c == '#' || (c == '/' && _position + 1 < text.Length && text[_position + 1] == '/'))
                {
                    while (_position < text.Length && text[_position] is not ('\n' or '\r'))
                    {
                        _position++;
                    }
                }
                else if (c == '/' && _position + 1 < text.Length && text[_position + 1] == '*')
                {
                    var end = text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                    _position = end < 0 ? text.Length : end + 2;
                }
                else
                {
                    return;
                }
            }
        }
    }
}
