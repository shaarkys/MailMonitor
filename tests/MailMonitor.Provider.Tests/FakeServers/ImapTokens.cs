using System.Text;

namespace MailMonitor.Provider.Tests.FakeServers;

/// <summary>A parsed IMAP command token: atom (may contain [..] and &lt;..&gt; sections), quoted string, NIL or list.</summary>
internal abstract record ImapToken
{
    public sealed record Atom(string Value) : ImapToken
    {
        public override string ToString() => Value;
    }

    public sealed record Text(string Value) : ImapToken
    {
        public override string ToString() => Value;
    }

    public sealed record Nil : ImapToken
    {
        public override string ToString() => "NIL";
    }

    public sealed record List(IReadOnlyList<ImapToken> Items) : ImapToken
    {
        public override string ToString() => "(" + string.Join(' ', Items) + ")";
    }

    /// <summary>The string value of an atom or quoted string.</summary>
    public string AsString() => this switch
    {
        Atom a => a.Value,
        Text t => t.Value,
        _ => throw new FormatException("A string was expected."),
    };

    /// <summary>
    /// Tokenizes an IMAP command line in which literals were already replaced by quoted strings. Brackets and angle
    /// brackets inside an atom (for example <c>BODY.PEEK[HEADER.FIELDS (FROM TO)]&lt;0.100&gt;</c>) are kept in the atom.
    /// </summary>
    public static List<ImapToken> Parse(string line)
    {
        var position = 0;
        var tokens = ParseItems(line, ref position, closing: null);
        return tokens;
    }

    private static List<ImapToken> ParseItems(string line, ref int position, char? closing)
    {
        var items = new List<ImapToken>();
        while (position < line.Length)
        {
            var c = line[position];
            if (c == ' ')
            {
                position++;
                continue;
            }

            if (closing is not null && c == closing)
            {
                position++;
                return items;
            }

            if (c == '(')
            {
                position++;
                items.Add(new List(ParseItems(line, ref position, ')')));
                continue;
            }

            if (c == '"')
            {
                position++;
                var builder = new StringBuilder();
                while (position < line.Length && line[position] != '"')
                {
                    if (line[position] == '\\' && position + 1 < line.Length)
                    {
                        position++;
                    }

                    builder.Append(line[position++]);
                }

                position++;
                items.Add(new Text(builder.ToString()));
                continue;
            }

            var start = position;
            var depth = 0;
            while (position < line.Length)
            {
                var ch = line[position];
                if (ch is '[' or '<')
                {
                    depth++;
                }
                else if (ch is ']' or '>')
                {
                    depth--;
                }
                else if (depth == 0 && (ch == ' ' || ch == '(' || ch == ')'))
                {
                    break;
                }

                position++;
            }

            var atom = line[start..position];
            items.Add(atom.Equals("NIL", StringComparison.OrdinalIgnoreCase) ? new Nil() : new Atom(atom));
        }

        return items;
    }

    /// <summary>Quotes a string for an IMAP command/response (only ASCII without CR/LF is passed through quoting).</summary>
    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
