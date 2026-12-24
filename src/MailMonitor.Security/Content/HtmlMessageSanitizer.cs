using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MailMonitor.Security.Links;
using MailMonitor.Security.Text;
using MimeKit;
using MimeKit.Text;

namespace MailMonitor.Security.Content;

/// <summary>
/// Rebuilds the HTML of a message from an allowlist of elements, attributes and picture types (threat model T-MAIL-1, T-MAIL-2,
/// T-MAIL-8). Nothing is copied through unparsed: text and attribute values are decoded and encoded again. Pictures are embedded
/// only when they are part of the message; remote ones become a placeholder and are listed. No network access.
/// </summary>
internal sealed partial class HtmlMessageSanitizer(LinkInspector linkInspector, int maxLinks, CancellationToken cancellationToken)
{
    /// <summary>The view accepts pages up to about 1.5 million bytes (measured with WebView2 159).</summary>
    internal const int MaxPageBytes = 1_400_000;

    private const int MaxDimension = 2000;

    /// <summary>Remote pictures that can be loaded later; further ones stay placeholders.</summary>
    internal const int MaxRemotePictures = 200;
    // One more than the link check reads: longer text counts as misleading there.
    private const int MaxLinkTextChars = LinkInspector.MaxDisplayTextScanLength + 1;
    private const int MaxStoredLinkTextChars = 512;

    private const string PageStart = """
        <!DOCTYPE html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'"><meta name="referrer" content="no-referrer"><style>html{background:#fff;color:#000;color-scheme:light only}body{margin:8px;font:14px "Segoe UI",sans-serif;overflow-wrap:break-word}img{max-width:100%}.mm-blocked{display:inline-block;box-sizing:border-box;min-width:16px;min-height:16px;max-width:100%;overflow:hidden;border:1px dashed #a0a0a0;background:#f4f4f4;color:#555;font:12px "Segoe UI",sans-serif;vertical-align:middle}</style>
        """;

    private static readonly FrozenSet<string> Elements = Names(
        "a abbr address article aside b bdi bdo big blockquote br caption center cite code col colgroup dd del details dfn div dl dt em "
        + "figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i ins kbd li main mark nav ol p pre q s samp section small span strike "
        + "strong sub summary sup table tbody td tfoot th thead time tr tt u ul var wbr");

    /// <summary>Elements whose content is dropped as well. Every other unknown element is dropped, but its text is kept.</summary>
    private static readonly FrozenSet<string> DroppedWithContent = Names(
        "script iframe object svg math noscript title template select textarea audio video canvas applet frameset xmp noembed noframes plaintext");

    private static readonly FrozenSet<string> Attributes = Names(
        "align valign width height bgcolor color face size border cellpadding cellspacing colspan rowspan span dir lang start type nowrap class id hspace vspace clear");

    private static readonly FrozenSet<string> PictureTypes = Names("image/png image/jpeg image/jpg image/gif image/webp image/bmp");

    private readonly List<string> _body = [];
    private readonly StringBuilder _styles = new();
    private readonly List<ExtractedLink> _links = [];
    private readonly List<(int Index, Func<int, string?> Load)> _pictures = [];
    private readonly List<RemotePicture> _remotePictures = [];
    private readonly string _pictureKey = Guid.NewGuid().ToString("N");
    private readonly StringBuilder _linkText = new();

    /// <summary>The same text with a space at every tag: hidden text next to an address must not change how it is read.</summary>
    private readonly StringBuilder _linkWords = new();

    /// <summary>Elements opened inside the current link and not closed yet.</summary>
    private readonly List<string> _linkElements = [];

    /// <summary>End tags already written by <see cref="FinishLink"/>, still to come in the message.</summary>
    private readonly Dictionary<string, int> _closedEarly = new(StringComparer.Ordinal);
    private string? _linkHref;
    private int _linkIndex;

    /// <summary>Tables open inside the current link, true while in a cell. A browser ignores the end tag of the link there.</summary>
    private readonly List<bool> _linkTables = [];

    /// <summary>Embedded pictures by part, null for one that does not fit: every part is decoded only once.</summary>
    private readonly Dictionary<MimePart, string?> _embedded = [];
    private readonly string _linkBase = FormattedMessage.NewLinkBase();

    /// <summary>Returns null when the message is too large or too complex to be shown formatted.</summary>
    public FormattedMessage? Sanitize(string html, IReadOnlyDictionary<string, MimePart> pictures)
    {
        try
        {
            Rebuild(html, pictures);
        }
        catch (FormatException)
        {
            return null;
        }

        // Cleaned as a whole: a declaration can be split over two style elements.
        var styles = CleanCss(_styles.ToString());
        var size = Encoding.UTF8.GetByteCount(PageStart) + Encoding.UTF8.GetByteCount(styles) + 100;
        foreach (var piece in _body)
        {
            size += Encoding.UTF8.GetByteCount(piece);
            if (size > MaxPageBytes)
            {
                return null;
            }
        }

        // The markup comes first; pictures share what is left.
        var omitted = 0;
        foreach (var (index, load) in _pictures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (load(MaxPageBytes - size) is { } picture)
            {
                size += picture.Length;
                _body[index] = picture;
            }
            else
            {
                omitted++;
            }
        }

        var page = new StringBuilder(size).Append(PageStart);
        if (styles.Length > 0)
        {
            page.Append("<style>").Append(styles).Append("</style>");
        }

        page.Append("</head><body>").AppendJoin(string.Empty, _body).Append("</body></html>");
        return new FormattedMessage(_linkBase, page.ToString(), _links, omitted) { RemotePictures = _remotePictures };
    }

    private void Rebuild(string html, IReadOnlyDictionary<string, MimePart> pictures)
    {
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader);
        string? dropped = null;
        var droppedDepth = 0;
        var inStyle = false;
        var count = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            if ((++count & 0xFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (token is HtmlTagToken tag)
            {
                if (dropped is not null)
                {
                    if (Is(tag.Name, dropped) && !tag.IsEmptyElement)
                    {
                        droppedDepth += tag.IsEndTag ? -1 : 1;
                        dropped = droppedDepth == 0 ? null : dropped;
                    }
                }
                else if (Is(tag.Name, "style"))
                {
                    inStyle = !tag.IsEndTag && !tag.IsEmptyElement;
                }
                else if (DroppedWithContent.Contains(tag.Name))
                {
                    if (!tag.IsEndTag && !tag.IsEmptyElement)
                    {
                        (dropped, droppedDepth) = (tag.Name, 1);
                    }
                }
                else
                {
                    AddTag(tag, pictures);
                }
            }
            else if (token is HtmlDataToken data && dropped is null && token is not HtmlScriptDataToken)
            {
                if (inStyle)
                {
                    _styles.Append(data.Data).Append('\n');
                }
                else
                {
                    AddText(data.Data);
                }
            }
        }

        FinishLink();
    }

    private void AddText(string text)
    {
        _body.Add(Encode(text));
        AddLinkText(text);
    }

    private void AddLinkText(string text)
    {
        if (_linkHref is null)
        {
            return;
        }

        AppendCollapsed(_linkText, text);
        AppendCollapsed(_linkWords, text);
    }

    /// <summary>White space is collapsed as on the page, so it cannot push the visible text over the limit.</summary>
    private static void AppendCollapsed(StringBuilder target, string text)
    {
        foreach (var c in text)
        {
            if (target.Length >= MaxLinkTextChars)
            {
                return;
            }

            if (!char.IsWhiteSpace(c))
            {
                target.Append(c);
            }
            else if (target.Length > 0 && target[^1] != ' ')
            {
                target.Append(' ');
            }
        }
    }

    private void AddTag(HtmlTagToken tag, IReadOnlyDictionary<string, MimePart> pictures)
    {
        var name = tag.Name.ToLowerInvariant();
        TrackTables(name, tag.IsEndTag);
        if (_linkHref is not null)
        {
            AppendCollapsed(_linkWords, " ");
        }

        if (name == "a")
        {
            if (_linkTables.Count > 0)
            {
                // Everything up to the end of the table stays part of the outer link, on the page and in the link check.
                return;
            }

            FinishLink();
            if (!tag.IsEndTag)
            {
                // The start tag is completed when the text of the link is known (the text is part of the link check).
                _linkHref = Value(tag, "href")?.Trim() ?? string.Empty;
                _linkIndex = _body.Count;
                _body.Add("<a" + CleanAttributes(tag) + ">");
            }
        }
        else if (name == "img" && !tag.IsEndTag)
        {
            AddPicture(tag, pictures);
        }
        else if (name == "body" && !tag.IsEndTag)
        {
            // Keeps the background and text colour of the message; the parser closes it at the end of the page.
            _body.Add("<div" + CleanAttributes(tag) + ">");
        }
        else if (Elements.Contains(name) && KeepsNesting(name, tag.IsEndTag))
        {
            _body.Add(tag.IsEndTag ? $"</{name}>" : $"<{name}{CleanAttributes(tag)}>");
        }
    }

    /// <summary>Keeps the extent of a link the same here and in the browser, whatever the tables around and inside it.</summary>
    private void TrackTables(string name, bool isEndTag)
    {
        if (_linkHref is null)
        {
            return;
        }

        if (_linkTables.Count == 0)
        {
            if (name == "table" && !isEndTag)
            {
                _linkTables.Add(false);
            }
            else if (name is "table" or "td" or "th" or "tr" or "caption" or "tbody" or "thead" or "tfoot")
            {
                // The link was opened in a cell that ends here.
                FinishLink();
            }
        }
        else if (name == "table")
        {
            // A table directly in a table (not in a cell) closes the outer one.
            if (isEndTag || !_linkTables[^1])
            {
                _linkTables.RemoveAt(_linkTables.Count - 1);
            }

            if (!isEndTag)
            {
                _linkTables.Add(false);
            }
        }
        else if (name is "td" or "th" or "caption")
        {
            _linkTables[^1] = !isEndTag;
        }
        else if (name is "tr" or "tbody" or "thead" or "tfoot")
        {
            _linkTables[^1] = false;
        }
    }

    /// <summary>
    /// Records what is open inside the link. The end tag of a link with open blocks inside does not always end it in a browser, so
    /// <see cref="FinishLink"/> closes them first; their own end tags are then left out.
    /// </summary>
    private bool KeepsNesting(string name, bool isEndTag)
    {
        if (!isEndTag)
        {
            if (_linkHref is not null && name is not ("br" or "hr" or "wbr" or "col"))
            {
                _linkElements.Add(name);
            }

            return true;
        }

        if (_linkHref is not null && _linkElements.LastIndexOf(name) is >= 0 and var index)
        {
            _linkElements.RemoveAt(index);
            return true;
        }

        if (_closedEarly.GetValueOrDefault(name) is > 0 and var count)
        {
            _closedEarly[name] = count - 1;
            return false;
        }

        return true;
    }

    private void FinishLink()
    {
        if (_linkHref is not { } href)
        {
            return;
        }

        _linkHref = null;
        _linkTables.Clear();
        var text = _linkText.ToString();
        var words = _linkWords.ToString();
        _linkText.Clear();
        _linkWords.Clear();
        for (var i = _linkElements.Count - 1; i >= 0; i--)
        {
            var name = _linkElements[i];
            _body.Add($"</{name}>");
            _closedEarly[name] = _closedEarly.GetValueOrDefault(name) + 1;
        }

        _linkElements.Clear();
        var target = string.Empty;
        if (href.Length > 0 && _links.Count < maxLinks)
        {
            var inspection = linkInspector.Inspect(href, text);
            if (inspection.Verdict == LinkVerdict.Allowed)
            {
                inspection = linkInspector.Inspect(href, words);
            }

            if (inspection.IsOpenable && inspection.Uri is { } uri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                target = string.Create(CultureInfo.InvariantCulture, $" href=\"{_linkBase}{_links.Count}\" title=\"{Encode(inspection.SafeDisplayUrl)}\"");
                _links.Add(new ExtractedLink(
                    DisplayTextSanitizer.EscapeInvisible(href, LinkInspector.MaxUrlLength),
                    DisplayTextSanitizer.CleanSingleLine(text, MaxStoredLinkTextChars),
                    LinkOrigin.HtmlAnchor,
                    inspection));
            }
        }

        _body[_linkIndex] = string.Concat("<a", target, _body[_linkIndex].AsSpan(2));
        _body.Add("</a>");
    }

    private void AddPicture(HtmlTagToken tag, IReadOnlyDictionary<string, MimePart> pictures)
    {
        var source = Value(tag, "src")?.Trim() ?? string.Empty;
        var alt = Value(tag, "alt") ?? string.Empty;
        var attributes = CleanAttributes(tag);
        if (source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
        {
            if (pictures.GetValueOrDefault(Uri.UnescapeDataString(source[4..]).Trim('<', '>')) is { } part)
            {
                _pictures.Add((_body.Count, limit => ToImage(Embed(part, limit), attributes, alt, limit)));
            }
        }
        else if (EmbeddedPictureRegex().IsMatch(source))
        {
            _pictures.Add((_body.Count, limit => ToImage(source, attributes, alt, limit)));
        }

        // Also for a hidden picture: a style sheet of the message can show it again, with this text.
        AddLinkText(alt);
        var width = Dimension(tag, "width");
        var height = Dimension(tag, "height");
        if (width is <= 3 || height is <= 3 || tag.Attributes.Any(a => Is(a.Name, "hidden")) || IsHiddenByStyle(Value(tag, "style")))
        {
            // Tracking pixels and spacers: nothing to show, unless the picture is part of the message.
            _body.Add(string.Empty);
            return;
        }

        var style = (width is { } w ? $"width:{w}px;" : string.Empty) + (height is { } h ? $"height:{h}px;" : string.Empty);
        var id = string.Empty;
        if (_remotePictures.Count < MaxRemotePictures && RemotePicture.TryGetAddress(source) is { } address)
        {
            var picture = new RemotePicture($"{_pictureKey}-{_remotePictures.Count}", address, ImageEnd(attributes, alt));
            _remotePictures.Add(picture);
            id = $" data-mm-picture=\"{picture.Id}\"";
        }

        _body.Add($"<span class=\"mm-blocked\"{id} style=\"{style}\">{Encode(alt)}</span>");
    }

    private static string ImageEnd(string attributes, string alt) => $"\" alt=\"{Encode(alt)}\"{attributes}>";

    private static string? ToImage(string? source, string attributes, string alt, int limit)
    {
        if (source is null)
        {
            return null;
        }

        // The source is a checked data: address without a character that needs encoding.
        var rest = ImageEnd(attributes, alt);
        const string start = "<img src=\"";
        return start.Length + source.Length + Encoding.UTF8.GetByteCount(rest) <= limit ? string.Concat(start, source, rest) : null;
    }

    private string? Embed(MimePart part, int limit)
    {
        // What does not fit now does not fit later either: the limit only gets smaller.
        if (!_embedded.TryGetValue(part, out var picture))
        {
            picture = Decode(part, limit);
            _embedded.Add(part, picture);
        }

        return picture;
    }

    private string? Decode(MimePart part, int limit)
    {
        var type = part.ContentType.MimeType.ToLowerInvariant();
        if (!PictureTypes.Contains(type) || part.Content is null)
        {
            return null;
        }

        var maxBytes = limit / 4 * 3;
        using var decoded = part.Content.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = decoded.Read(chunk, 0, chunk.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return $"data:{type};base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}";
    }

    private static string CleanAttributes(HtmlTagToken tag)
    {
        var result = new StringBuilder();
        foreach (var attribute in tag.Attributes)
        {
            // "title" is left out on purpose: a sender's tooltip could show a false link address.
            if (Is(attribute.Name, "style"))
            {
                if (CleanCss(attribute.Value ?? string.Empty) is { Length: > 0 } css)
                {
                    result.Append(" style=\"").Append(Encode(css)).Append('"');
                }
            }
            else if (Attributes.Contains(attribute.Name))
            {
                result.Append(' ').Append(attribute.Name.ToLowerInvariant()).Append("=\"").Append(Encode(attribute.Value ?? string.Empty)).Append('"');
            }
        }

        return result.ToString();
    }

    /// <summary>Removes everything from a style sheet or style attribute that could name another resource.</summary>
    internal static string CleanCss(string css)
    {
        try
        {
            // Escapes could hide "url(", so backslashes go first. "<" cannot occur in the style sheets kept here.
            var result = RemoveInvisible(css).Replace("\\", string.Empty, StringComparison.Ordinal).Replace('<', ' ');
            result = CssCommentRegex().Replace(result, " ");
            result = CssAtRuleRegex().Replace(result, " ");
            result = CssFontFaceRegex().Replace(result, " ");
            result = CssResourceRegex().Replace(result, "none");

            // Text from a style is not part of the message text: a link could show an address that the link check does not see.
            result = CssGeneratedTextRegex().Replace(result, "none:");
            result = CssStringValueRegex().Replace(result, "none:");
            return result.Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    /// <summary>Reads a size like a browser: leading digits count and the rest is ignored. A share of the page is no size.</summary>
    private static int? Dimension(HtmlTagToken tag, string name)
    {
        var value = (Value(tag, name) ?? string.Empty).AsSpan().Trim().TrimStart('+');
        var end = value.IndexOfAnyExceptInRange('0', '9');
        var digits = end < 0 ? value : value[..end];
        if (digits.IsEmpty)
        {
            return null;
        }

        var number = int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? Math.Min(parsed, MaxDimension) : MaxDimension;
        var unit = value[digits.Length..];
        if (unit.StartsWith("."))
        {
            unit = unit[1..].TrimStart("0123456789");
        }

        return number > 0 && unit.StartsWith("%") ? null : number;
    }

    private static bool IsHiddenByStyle(string? style)
    {
        try
        {
            return !string.IsNullOrEmpty(style) && CssHiddenRegex().IsMatch(CleanCss(style));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static string? Value(HtmlTagToken tag, string name) => tag.Attributes.FirstOrDefault(a => Is(a.Name, name))?.Value;

    /// <summary>Encodes text for an element or a quoted attribute, without control characters and text-direction overrides.</summary>
    private static string Encode(string text) => WebUtility.HtmlEncode(RemoveInvisible(text));

    private static string RemoveInvisible(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\0', '\u001F') >= 0 || text.AsSpan().IndexOfAnyInRange('\u202A', '\u202E') >= 0
            || text.AsSpan().IndexOfAnyInRange('\u2066', '\u2069') >= 0)
        {
            text = string.Concat(text.Where(c => c is '\t' or '\n' or '\r' || (c >= ' ' && c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069'))));
        }

        return text;
    }

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

    private static FrozenSet<string> Names(string names) => names.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Not shown at all, or at most 3 pixels in one direction.</summary>
    [GeneratedRegex(@"(?:^|[;\s])(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0+(?:\.0*)?(?![\d.])|(?:max-)?(?:width|height)\s*:\s*\+?(?:0+(?:\.0*)?(?![\d.])|0*[0-3]?(?:\.\d+)?\s*p[xt]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssHiddenRegex();

    [GeneratedRegex(@"\Adata:image/(png|jpe?g|gif|webp|bmp);base64,[A-Za-z0-9+/=\s]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EmbeddedPictureRegex();

    [GeneratedRegex(@"/\*.*?(\*/|\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"@(import|charset|namespace)[^;{}]*;?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssAtRuleRegex();

    [GeneratedRegex(@"@(font-face|counter-style)[^{}]*(\{[^{}]*\}?)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssFontFaceRegex();

    [GeneratedRegex(@"(url|src|image|(-webkit-)?image-set|element|cross-fade)\s*\([^)]*\)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssResourceRegex();

    [GeneratedRegex(@"(?<![\w.#-])(content|quotes|hyphenate-character)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssGeneratedTextRegex();

    [GeneratedRegex(@"(?<![\w.#-])(list-style|list-style-type|text-overflow)\s*:(?=[^;{}""'(]*[""'(])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex CssStringValueRegex();
}
