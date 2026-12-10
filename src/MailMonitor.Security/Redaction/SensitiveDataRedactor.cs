using System.Buffers;
using System.Text.RegularExpressions;

namespace MailMonitor.Security.Redaction;

/// <summary>Controls optional parts of <see cref="SensitiveDataRedactor"/>.</summary>
public sealed record RedactionOptions
{
    /// <summary>Default options: e-mail addresses are masked.</summary>
    public static RedactionOptions Default { get; } = new();

    /// <summary>
    /// When true, e-mail addresses are left as they are (for example when the user explicitly
    /// enabled verbose diagnostics that include addresses). Credentials are always redacted.
    /// </summary>
    public bool AllowEmailAddresses { get; init; }
}

/// <summary>
/// Removes credentials and personal data from text before it is written to logs, diagnostics or
/// exception messages (oauth-security-checklist L1/L2, threat model T-OAUTH-4). All patterns are
/// source-generated with a match timeout; the redactor never throws. If redaction cannot complete
/// in time, the whole text is replaced rather than risk emitting a secret.
/// </summary>
public static partial class SensitiveDataRedactor
{
    /// <summary>Replacement marker for removed values.</summary>
    public const string Marker = "[REDACTED]";

    /// <summary>Returned when a pattern timed out; the original text is never returned in that case.</summary>
    public const string RedactionFailedText = "[REDACTED: text could not be safely redacted]";

    private const int TimeoutMilliseconds = 250;

    private static readonly SearchValues<char> Base64SymbolsOrDigits = SearchValues.Create("0123456789+/=");

    private const RegexOptions Common = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    // Compound secret names in snake_case, kebab-case, camelCase/PascalCase and lower case: "[_-]?" plus
    // the case-insensitive match covers access_token, access-token, accessToken and ACCESSTOKEN alike.
    private const string CompoundSecretNames =
        "access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|code[_-]?verifier|api[_-]?key|session[_-]?id";

    // Parameter names whose values are secrets. "code" and "token" are only matched as exact
    // parameter names (not as suffixes such as "error_code") thanks to the identifier boundary.
    private const string SecretNames =
        CompoundSecretNames + "|assertion|password|passwd|pwd|secret|token|code|session|sid";

    // Hyphenated header-style names ending in a secret word, e.g. "x-api-token" or "x-goog-api-key".
    private const string HyphenatedSecretNames = """[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*-(?:token|api-key|apikey|secret)""";

    // Subset that is also redacted in "name: value" form; "code", "token", "session" and "sid" are
    // excluded because phrases like "error code: 42" or "session: ended" are common in diagnostics.
    private const string ColonSecretNames =
        CompoundSecretNames + "|password|passwd|pwd|secret";

    /// <summary>Redacts <paramref name="text"/> with <see cref="RedactionOptions.Default"/>.</summary>
    public static string Redact(string? text) => Redact(text, RedactionOptions.Default);

    /// <summary>Redacts credentials (and, unless allowed, e-mail addresses) from <paramref name="text"/>.</summary>
    public static string Redact(string? text, RedactionOptions? options)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        options ??= RedactionOptions.Default;
        try
        {
            var result = text;
            result = AuthorizationHeaderRegex().Replace(result, "${name}${sep}" + Marker);
            result = JsonCookieRegex().Replace(result, "${key}${sep}\"" + Marker + "\"");
            result = CookieHeaderRegex().Replace(result, "${name}${sep}" + Marker);
            result = JsonSecretRegex().Replace(result, "${key}${sep}\"" + Marker + "\"");
            result = KeyValueSecretRegex().Replace(result, "${key}${sep}" + Marker);
            result = ColonSecretRegex().Replace(result, "${key}${sep}" + Marker);
            result = BearerRegex().Replace(result, "${scheme} " + Marker);
            result = BasicRegex().Replace(result, ReplaceBasicCredentials);
            result = JwtRegex().Replace(result, Marker);
            result = UrlUserInfoRegex().Replace(result, "${scheme}" + Marker + "@");
            result = ImapLoginRegex().Replace(result, "${prefix}LOGIN " + Marker);
            result = PassCommandRegex().Replace(result, "${prefix}PASS " + Marker);
            result = UserCommandRegex().Replace(result, "${prefix}USER " + Marker);
            result = ApopCommandRegex().Replace(result, "${prefix}APOP " + Marker);
            result = SaslInitialResponseRegex().Replace(result, "${cmd} ${mech} " + Marker);
            result = SaslContinuationRegex().Replace(result, "${prefix}" + Marker);
            if (!options.AllowEmailAddresses)
            {
                result = EmailRegex().Replace(result, static m => MaskEmailAddress(m.Value));
            }

            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return RedactionFailedText;
        }
    }

    /// <summary>
    /// Masks an e-mail address as <c>j***@e***.com</c>: first character of the local part, first
    /// character of the domain and the top-level domain are kept. Input that is not an address is
    /// fully masked.
    /// </summary>
    public static string MaskEmailAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return string.Empty;
        }

        var trimmed = address.Trim();
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return "***";
        }

        var local = trimmed[..at];
        var domain = trimmed[(at + 1)..];
        var lastDot = domain.LastIndexOf('.');
        var tld = lastDot > 0 && lastDot < domain.Length - 1 ? domain[lastDot..] : string.Empty;
        return $"{FirstVisible(local)}***@{FirstVisible(domain)}***{tld}";
    }

    private static string FirstVisible(string value) =>
        value.Length > 0 && !char.IsSurrogate(value[0]) ? value[0].ToString() : "*";

    private static string ReplaceBasicCredentials(Match match)
    {
        var value = match.Groups["value"].Value;
        var payloadLength = value.TrimEnd('=').Length;
        var hasSymbolOrDigit = value.AsSpan().IndexOfAny(Base64SymbolsOrDigits) >= 0;
        var mixedCase = value.Any(char.IsUpper) && value.Any(char.IsLower);
        var looksLikeBase64 = hasSymbolOrDigit || (mixedCase && value.Length % 4 == 0 && payloadLength >= 8);
        return looksLikeBase64 ? match.Groups["scheme"].Value + " " + Marker : match.Value;
    }

    // Authorization: <anything up to end of line, quote or JSON delimiter>. Covers HTTP headers,
    // "Authorization=..." and JSON "Authorization": "...".
    [GeneratedRegex(
        """(?<name>\b(?:proxy-)?authorization)(?<sep>"?\s*[:=]\s*"?)[^\r\n",}]+""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex AuthorizationHeaderRegex();

    // JSON "Cookie" / "Set-Cookie" properties: the whole string value (escaped quotes included) or
    // array of values is replaced. Runs before CookieHeaderRegex, which then skips the quoted name.
    [GeneratedRegex(
        """(?<key>"(?:set-)?cookie")(?<sep>\s*:\s*)(?:"(?:[^"\\]|\\.)*"|\[(?:"(?:[^"\\]|\\.)*"|[^\]"])*\])""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex JsonCookieRegex();

    // Cookie / Set-Cookie headers and "cookie=" log fields: session cookies are credentials. The value
    // runs to the end of the line, because attributes ("Expires=Wed, 21 Oct"), quoted cookie values
    // and further cookies on the same line all belong to it. Values already replaced by
    // JsonCookieRegex are skipped; JSON that pattern could not parse (for example escaped JSON inside
    // a string, \"Cookie\":...) is redacted to the end of the line rather than leaked.
    [GeneratedRegex(
        """(?<name>\b(?:set-)?cookie)(?<sep>(?>\\?"?\s*[:=]\s*))(?!\\?"?\[REDACTED\])[^\r\n]+""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(
        """(?<key>"(?:""" + SecretNames + """)")(?<sep>\s*:\s*)(?:"(?:[^"\\]|\\.)*"|[^,}\]\s]+)""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex JsonSecretRegex();

    // name=value in URLs, form bodies and log lines; the value ends at a delimiter.
    [GeneratedRegex(
        """(?<key>(?<![A-Za-z0-9_\-])(?:""" + SecretNames + "|" + HyphenatedSecretNames + """))(?<sep>\s*=\s*)(?!\[REDACTED\])(?:"[^"\r\n]*"|'[^'\r\n]*'|[^&\s#;,"'<>]+)""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(
        """(?<key>(?<![A-Za-z0-9_\-"])(?:""" + ColonSecretNames + "|" + HyphenatedSecretNames + """))(?<sep>\s*:\s*)(?!\[REDACTED\])(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s,;"'<>}]+)""",
        Common | RegexOptions.IgnoreCase,
        TimeoutMilliseconds)]
    private static partial Regex ColonSecretRegex();

    // Requires a digit/token symbol or 20+ letters so ordinary words after "bearer" are kept.
    [GeneratedRegex(
        """(?<scheme>\b[Bb]earer)\s+(?!\[REDACTED\])(?=[A-Za-z]*[0-9\-._~+/]|[A-Za-z]{20})[A-Za-z0-9\-._~+/]{8,}=*""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(
        """(?<scheme>\bBasic)\s+(?<value>[A-Za-z0-9+/]{8,}={0,2})(?![A-Za-z0-9+/=])""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex BasicRegex();

    // Compact JWS/JWT: base64url(JSON header starting with '{"') . payload . signature (may be empty).
    [GeneratedRegex(
        """\beyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        """(?<scheme>\b[A-Za-z][A-Za-z0-9+.\-]*://)[^/\s@:]+(?::[^/\s@]*)?@""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex UrlUserInfoRegex();

    // Arguments are matched with [ 	] only so that no pattern spans protocol-log lines.
    // IMAP "<tag> LOGIN user pass" (optionally prefixed by a protocol-log direction marker).
    [GeneratedRegex(
        """(?<prefix>(?:^|\s)(?:[A-Za-z0-9.]+[ \t]+)?)LOGIN[ \t]+\S+[ \t]+[^\r\n]+""",
        Common | RegexOptions.Multiline,
        TimeoutMilliseconds)]
    private static partial Regex ImapLoginRegex();

    [GeneratedRegex(
        """(?<prefix>(?:^|\s))PASS[ \t]+[^\r\n]+""",
        Common | RegexOptions.Multiline,
        TimeoutMilliseconds)]
    private static partial Regex PassCommandRegex();

    [GeneratedRegex(
        """(?<prefix>^(?:[CS]:[ \t]*)?)USER[ \t]+[^\r\n]+""",
        Common | RegexOptions.Multiline,
        TimeoutMilliseconds)]
    private static partial Regex UserCommandRegex();

    [GeneratedRegex(
        """(?<prefix>(?:^|\s))APOP[ \t]+[^\r\n]+""",
        Common | RegexOptions.Multiline,
        TimeoutMilliseconds)]
    private static partial Regex ApopCommandRegex();

    // IMAP AUTHENTICATE / POP3 and SMTP AUTH with an initial response (SASL-IR).
    [GeneratedRegex(
        """(?<cmd>\b(?:AUTHENTICATE|AUTH))[ \t]+(?<mech>[A-Za-z0-9_\-]+)[ \t]+(?!\[REDACTED\])\S+""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex SaslInitialResponseRegex();

    // A protocol-log line that consists only of a long base64 blob is a SASL continuation.
    [GeneratedRegex(
        """(?<prefix>^(?:[CS]:[ \t]*)?)[A-Za-z0-9+/]{20,}={0,2}[ \t]*\r?$""",
        Common | RegexOptions.Multiline,
        TimeoutMilliseconds)]
    private static partial Regex SaslContinuationRegex();

    // Unicode letters and digits cover internationalized local parts and IDN domains; punycode
    // ("xn--") labels are plain ASCII labels.
    [GeneratedRegex(
        """(?<![\p{L}\p{N}._%+\-])[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}\-]+(?:\.[\p{L}\p{N}\-]+)+""",
        Common,
        TimeoutMilliseconds)]
    private static partial Regex EmailRegex();
}
