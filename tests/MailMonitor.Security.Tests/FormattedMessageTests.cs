using System.Diagnostics;
using System.Text;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;

namespace MailMonitor.Security.Tests;

/// <summary>The rebuilt HTML of the formatted view (threat model T-MAIL-1, T-MAIL-2, T-MAIL-8).</summary>
public sealed class FormattedMessageTests
{
    // 1x1 PNG.
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private readonly SafeMessageReader _reader = new(new LinkInspector(), TimeProvider.System);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SafeMessageView> ReadAsync(string html, string pictureType = "image/png", string picture = Png) =>
        _reader.ReadAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\r\n",
                "From: a@example.com",
                "Subject: Test",
                "MIME-Version: 1.0",
                "Content-Type: multipart/related; boundary=b1",
                "",
                "--b1",
                "Content-Type: text/html; charset=utf-8",
                "",
                html,
                "--b1",
                $"Content-Type: {pictureType}",
                "Content-ID: <logo@example>",
                "Content-Transfer-Encoding: base64",
                "",
                picture,
                "--b1--",
                ""))),
            SafeReadOptions.Default,
            Ct);

    /// <summary>The page without its fixed head, whose policy and style contain words the tests look for.</summary>
    private async Task<string> BodyAsync(string html)
    {
        var page = (await ReadAsync(html)).Formatted!.Html;
        Assert.StartsWith("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none';", page, StringComparison.Ordinal);
        return page[page.IndexOf("</style>", StringComparison.Ordinal)..];
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<script>if (a</script")]
    [InlineData("<ScRiPt src=https://evil.example/x.js></sCrIpT>")]
    [InlineData("<iframe src='https://evil.example/'>evil.example</iframe>")]
    [InlineData("<object data='https://evil.example/x'><embed src='https://evil.example/x'></object>")]
    [InlineData("<svg onload=alert(1)><image href='https://evil.example/x.png'/></svg>")]
    [InlineData("<math><mtext><img src=x onerror=alert(1)></mtext></math>")]
    [InlineData("<p onclick='alert(1)' onmouseover=alert(1)>x</p>")]
    [InlineData("<form action='https://evil.example/'><input name=password><button formaction='https://evil.example'></button></form>")]
    [InlineData("<meta http-equiv=refresh content='0;url=https://evil.example/'>")]
    [InlineData("<base href='https://evil.example/'>")]
    [InlineData("<link rel=stylesheet href='https://evil.example/x.css'>")]
    [InlineData("<img src='https://evil.example/x.png' srcset='https://evil.example/y.png 2x' width=100 height=50>")]
    [InlineData("<img src='//evil.example/x.png'>")]
    [InlineData("<img src='file://evil.example/share/x.png'>")]
    [InlineData("<img src='data:image/svg+xml;base64,PHN2Zy8+'>")]
    [InlineData("<table background='https://evil.example/x.png'><tr><td background='https://evil.example/x.png'>x</td></tr></table>")]
    [InlineData("<video poster='https://evil.example/x.png' src='https://evil.example/x'></video>")]
    [InlineData("<p style=\"background:url(https://evil.example/x.png)\">x</p>")]
    [InlineData("<p style=\"background:image-set('https://evil.example/x.png' 1x)\">x</p>")]
    [InlineData("<style>@import 'https://evil.example/x.css'; p{background:url('https://evil.example/x')}</style>")]
    [InlineData("<style>@font-face{font-family:x;src:url(https://evil.example/x.woff)}</style>")]
    [InlineData("<title></title><script>alert(1)</script>")]
    [InlineData("<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\"></noscript>")]
    public async Task Active_and_remote_content_never_reaches_the_page(string html)
    {
        var body = await BodyAsync($"<html><body><b>before</b>{html}</body></html>");

        Assert.Contains("<b>before</b>", body, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "evil.example", "alert(1)", "<script", "<iframe", "<svg", "<form", "<input", "<meta", "<base", "<link", "url(", "onerror", "onclick", "onload" })
        {
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Escapes and comments that would hide "url(" leave a value the browser does not know.</summary>
    [Theory]
    [InlineData("u\\72l(https://evil.example/x.png)", "u72l(")]
    [InlineData("ur/**/l(https://evil.example/x.png)", "ur l(")]
    [InlineData("u\\rl(https://evil.example/x.png)", "none")]
    public void Hidden_addresses_in_styles_do_not_become_valid(string css, string start)
    {
        var clean = HtmlMessageSanitizer.CleanCss(css);

        Assert.StartsWith(start, clean, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\", clean, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Layout_colours_and_text_are_kept()
    {
        var body = await BodyAsync("""
            <html><head><style>.big > td { color: green }</style></head><body bgcolor="#eeeeee">
            <table width="600" cellpadding="4"><tr class="big"><td align="center" style="color:#ff0000;font-weight:bold">5 &lt; 6 &amp; ok</td></tr></table></body></html>
            """);

        Assert.Contains(".big > td { color: green }", body, StringComparison.Ordinal);
        Assert.Contains("<div bgcolor=\"#eeeeee\">", body, StringComparison.Ordinal);
        Assert.Contains("<table width=\"600\" cellpadding=\"4\">", body, StringComparison.Ordinal);
        Assert.Contains("<td align=\"center\" style=\"color:#ff0000;font-weight:bold\">5 &lt; 6 &amp; ok</td>", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_style_sheet_cannot_close_its_element()
    {
        var body = await BodyAsync("<style>p{content:'&lt;/style><img src=x onerror=alert(1)>'}</style><p>x</p>");

        Assert.DoesNotContain("<img", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Text_direction_overrides_and_control_characters_are_removed()
    {
        var body = await BodyAsync("<p>a\u202Eb\u2066c\u0007d</p>");

        Assert.Contains("<p>abcd</p>", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pictures_of_the_message_are_embedded_and_others_become_a_placeholder()
    {
        var view = await ReadAsync("<img src='cid:logo@example' alt='Logo' width=40><img src='cid:missing' alt='Missing'><img src='https://example.org/a.png' alt='Remote' width=50 height=20>");
        var html = view.Formatted!.Html;

        Assert.Contains($"<img src=\"data:image/png;base64,{Png}\" alt=\"Logo\" width=\"40\">", WithPlainBase64(html), StringComparison.Ordinal);
        Assert.Contains(">Missing</span>", html, StringComparison.Ordinal);
        Assert.Contains("style=\"width:50px;height:20px;\">Remote</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("example.org", html, StringComparison.Ordinal);
        Assert.Equal(0, view.Formatted.OmittedImages);
        Assert.Equal(1, view.BlockedRemoteResources);
    }

    [Fact]
    public async Task A_tracking_pixel_leaves_nothing_behind()
    {
        Assert.DoesNotContain("mm-blocked", await BodyAsync("<p>x</p><img src='https://example.org/open?id=1' width=1 height=1>"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("image/svg+xml", Png)]
    [InlineData("text/html", Png)]
    public async Task Pictures_of_other_types_are_left_out_and_counted(string type, string picture)
    {
        var view = await ReadAsync("<img src='cid:logo@example' alt='Logo'>", type, picture);

        Assert.DoesNotContain("<img", view.Formatted!.Html, StringComparison.Ordinal);
        Assert.Equal(1, view.Formatted.OmittedImages);
    }

    [Fact]
    public async Task Pictures_share_a_size_limit()
    {
        // 600 KB each (800 KB as text): only the first one fits.
        var picture = Convert.ToBase64String(new byte[600_000], Base64FormattingOptions.InsertLineBreaks);
        var view = await ReadAsync("<img src='cid:logo@example'><img src='cid:logo@example'>", picture: picture);

        Assert.InRange(view.Formatted!.Html.Length, 800_000, HtmlMessageSanitizer.MaxPageBytes);
        Assert.Equal(1, view.Formatted.OmittedImages);
    }

    [Fact]
    public async Task A_page_that_is_too_large_is_only_shown_as_text()
    {
        var view = await ReadAsync("<p>start</p>" + string.Concat(Enumerable.Repeat("<b><i>&lt;</i></b>\r\n", 90_000)));

        Assert.True(view.HasHtml);
        Assert.Null(view.Formatted);
        Assert.Contains("start", view.PlainText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Links_only_hold_an_index_and_show_their_real_address()
    {
        var formatted = (await ReadAsync("<a href='https://example.org/?a=1&amp;b=2' title='https://bank.example'>Read <b>more</b></a> <a href='https://evil.example/'>www.bank.example</a>")).Formatted!;

        Assert.Contains($"<a href=\"{formatted.LinkBase}0\" title=\"https://example.org/?a=1&amp;b=2\">Read <b>more</b></a>", formatted.Html, StringComparison.Ordinal);
        Assert.Equal("https://example.org/?a=1&b=2", formatted.TryGetLink(new Uri(formatted.LinkBase + "0"))!.Href);
        Assert.Equal(LinkVerdict.Warn, formatted.TryGetLink(new Uri(formatted.LinkBase + "1"))!.Inspection.Verdict);
        Assert.Equal(2, formatted.Links.Count);
    }

    [Theory]
    [InlineData("https://link.invalid/0")]
    [InlineData("*1")]
    [InlineData("*-1")]
    [InlineData("*0?x")]
    [InlineData("https://link.invalid.evil.example/0")]
    [InlineData("http://link.invalid/0")]
    [InlineData("file:///c:/0")]
    public async Task Any_other_address_is_not_a_link_of_the_message(string address)
    {
        var formatted = (await ReadAsync("<a href='https://example.org/'>x</a>")).Formatted!;

        Assert.Null(formatted.TryGetLink(new Uri(address.Replace("*", formatted.LinkBase, StringComparison.Ordinal))));
        Assert.Null(formatted.TryGetLink(null));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("file:///c:/windows/system32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("#top")]
    [InlineData("/relative")]
    public async Task Links_to_anything_but_the_web_do_nothing(string href)
    {
        var formatted = (await ReadAsync($"<a href=\"{href}\">x</a>")).Formatted!;

        Assert.Contains("<a>x</a>", formatted.Html, StringComparison.Ordinal);
        Assert.Empty(formatted.Links);
    }

    [Fact]
    public async Task Nested_and_unclosed_links_keep_their_own_address()
    {
        var formatted = (await ReadAsync("<a href='https://one.example/'>one<a href='https://two.example/'>two")).Formatted!;

        Assert.Contains($"{formatted.LinkBase}0\" title=\"https://one.example/\">one</a><a href=\"{formatted.LinkBase}1\" title=\"https://two.example/\">two", formatted.Html, StringComparison.Ordinal);
    }

    /// <summary>The text a browser shows inside the link must be the text that is checked.</summary>
    [Theory]
    [InlineData("<a href='https://evil.example/'><table><tr><td></a>www.bank.example</td></tr></table>")]
    [InlineData("<a href='https://evil.example/'><table><tr><td><a href='https://www.bank.example/'></a>www.bank.example</td></tr></table></a>")]
    [InlineData("<a href='https://evil.example/'><table></table><table></a><caption>www.bank.example</caption></table></a>")]
    [InlineData("<a href='https://evil.example/'>{spaces}www.bank.example</a>")]
    [InlineData("<a href='https://evil.example/'>www.bank.example<img width=1 src='https://x.example/p' alt='_'></a>")]
    [InlineData("<a href='https://evil.example/'>www.bank.example<span style='display:none'>_</span></a>")]
    [InlineData("<table><tr><td><a href='https://evil.example/'>www.bank.example<table><table></table></td><td>_x</td></tr></table>")]
    [InlineData("<p><a href='https://evil.example/'>www.bank.example<table><tr><td>_x</td></tr></table></a>")]
    [InlineData("<a href='https://evil.example/'>{dots}www.bank.example</a>")]
    public async Task A_misleading_link_is_recognised_in_any_markup(string html)
    {
        var formatted = (await ReadAsync(html.Replace("{spaces}", string.Concat(Enumerable.Repeat(" \r\n", 3000)), StringComparison.Ordinal)
            .Replace("{dots}", string.Concat(Enumerable.Repeat(". ", 3000)), StringComparison.Ordinal))).Formatted!;

        Assert.Equal(LinkVerdict.Warn, Assert.Single(formatted.Links).Inspection.Verdict);
    }

    /// <summary>With many open blocks a browser would let the link continue after its end tag.</summary>
    [Fact]
    public async Task Blocks_inside_a_link_are_closed_before_it()
    {
        var html = (await ReadAsync("<div><a href='https://evil.example/'>x" + string.Concat(Enumerable.Repeat("<div>", 12)) + "</a>www.bank.example" + string.Concat(Enumerable.Repeat("</div>", 12)) + "after</div>")).Formatted!.Html;

        Assert.Contains(string.Concat(Enumerable.Repeat("</div>", 12)) + "</a>www.bank.exampleafter</div>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_style_split_over_two_elements_is_cleaned_as_one()
    {
        var body = await BodyAsync("<style>.x::before{content</style><style>:'www.bank.example'} .y{background:u</style><style>rl(https://evil.example/)}</style>");

        Assert.DoesNotContain("content", body, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_ends_with_its_cell_and_a_link_around_a_table_keeps_working()
    {
        var formatted = (await ReadAsync("<table><tr><td><a href='https://one.example/'>one</td><td>two</td></tr></table><a href='https://two.example/'><table><tr><td>Button</td></tr></table></a>after")).Formatted!;

        Assert.Contains(">one</a></td><td>two</td>", formatted.Html, StringComparison.Ordinal);
        Assert.Contains("<table><tr><td>Button</td></tr></table></a>after", formatted.Html, StringComparison.Ordinal);
        Assert.Equal(["one", "Button"], formatted.Links.Select(l => l.DisplayText));
    }

    [Theory]
    [InlineData(".x::before{content:'www.bank.example'}")]
    [InlineData("q{quotes:'www.bank.example' ''}")]
    [InlineData("li{list-style:inside 'www.bank.example'}")]
    [InlineData("li{--x:'www.bank.example';list-style:inside var(--x)}")]
    [InlineData("p{hyphenate-character:'www.bank.example'}")]
    [InlineData("li{List-Style-Type : \"www.bank.example\"}")]
    public void Styles_cannot_add_text(string css)
    {
        Assert.Contains("none:", HtmlMessageSanitizer.CleanCss(css), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".content:hover{align-content:center}")]
    [InlineData("ul{list-style:none;font-family:'Segoe UI'}")]
    public void Other_styles_are_kept(string css) => Assert.Equal(css, HtmlMessageSanitizer.CleanCss(css));

    [Theory]
    [InlineData("&#x202A;")]
    [InlineData("&#1;")]
    [InlineData("\u2066")]
    public async Task Invisible_characters_cannot_hide_an_address_in_a_style(string invisible)
    {
        Assert.DoesNotContain("url(", await BodyAsync($"<div style=\"background:u{invisible}rl(http://127.0.0.1:1/x)\">x</div>"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_picture_that_does_not_fit_is_decoded_once()
    {
        var before = GC.GetTotalAllocatedBytes();

        var view = await ReadAsync(string.Concat(Enumerable.Repeat("<img width=1 src=cid:logo@example>\r\n", 20_000)),
            picture: Convert.ToBase64String(new byte[1_060_000], Base64FormattingOptions.InsertLineBreaks));

        Assert.Equal(20_000, view.Formatted!.OmittedImages);
        // Decoding it for every reference took about 39 GB (tests running in parallel count as well).
        Assert.True(GC.GetTotalAllocatedBytes() - before < 2_000_000_000);
    }

    [Fact]
    public async Task Hostile_markup_is_handled_in_reasonable_time()
    {
        var clock = Stopwatch.StartNew();
        foreach (var piece in new[] { "<a href='https://a.example/'>", "<img src='cid:logo@example'>", "<p style='/*", "<style>@font-face{", "<div><div style=\"url(url(url(\">" })
        {
            await ReadAsync(string.Concat(Enumerable.Repeat(piece + "\r\n", 20_000)));
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task A_plain_text_message_has_no_formatted_page()
    {
        var view = await _reader.ReadAsync(new MemoryStream("Subject: x\r\nContent-Type: text/plain\r\n\r\n<b>x</b>\r\n"u8.ToArray()), SafeReadOptions.Default, Ct);

        Assert.False(view.HasHtml);
        Assert.Null(view.Formatted);
    }

    private static string WithPlainBase64(string html) => html.Replace("&#43;", "+", StringComparison.Ordinal);

    [Fact]
    public async Task Remote_pictures_are_listed_but_the_page_has_only_placeholders()
    {
        var message = (await ReadAsync(
            "<img src='http://pictures.example/a.png?x=1&amp;y=2' width=200 height=50 alt='A \"b\" <i>' onload=alert(1)>"
            + "<img src='//pictures.example/b.png'><img src='https://pictures.example/pixel.gif' width=1 height=1>"
            + "<img src='https://pictures.example:8443/c.png'><img src='file:///c:/d.png'><img src='cid:logo@example'>")).Formatted!;

        Assert.Equal(
            [new Uri("https://pictures.example/a.png?x=1&y=2"), new Uri("https://pictures.example/b.png")],
            message.RemotePictures.Select(p => p.Address));
        Assert.DoesNotContain("pictures.example", message.Html, StringComparison.Ordinal);
        Assert.All(message.RemotePictures, p => Assert.Contains($"data-mm-picture=\"{p.Id}\"", message.Html, StringComparison.Ordinal));
        Assert.Equal(2, message.RemotePictures.Select(p => p.Id).Distinct().Count());

        var image = message.RemotePictures[0].CreateImage("image/png", Convert.FromBase64String(Png));
        Assert.StartsWith($"<img src=\"data:image/png;base64,{Png}\" alt=\"A &quot;b&quot; &lt;i&gt;\"", image, StringComparison.Ordinal);
        Assert.EndsWith(">", image, StringComparison.Ordinal);
        Assert.DoesNotContain("onload", image, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => message.RemotePictures[0].CreateImage("image/svg+xml", [1]));
    }

    [Fact]
    public async Task A_message_cannot_forge_a_placeholder_and_the_number_of_pictures_is_limited()
    {
        var forged = (await ReadAsync("<span class=mm-blocked data-mm-picture='1-0'>x</span>")).Formatted!;
        Assert.Empty(forged.RemotePictures);
        Assert.DoesNotContain("data-mm-picture", forged.Html, StringComparison.Ordinal);

        var many = (await ReadAsync(string.Concat(Enumerable.Range(0, 500).Select(i => $"<img src='https://pictures.example/{i}.png'>")))).Formatted!;
        Assert.Equal(HtmlMessageSanitizer.MaxRemotePictures, many.RemotePictures.Count);
    }

    [Theory]
    [InlineData("http://a.example/x.png", "https://a.example/x.png")]
    [InlineData(" https://a.example/x.png ", "https://a.example/x.png")]
    [InlineData("https://a.example:443/x", "https://a.example/x")]
    [InlineData("http://a.example:443/x", null)]
    [InlineData("https://a.example:22/x", null)]
    [InlineData("https://user:secret@a.example/x", null)]
    [InlineData("ftp://a.example/x", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("\\\\server\\share\\x.png", null)]
    [InlineData("https://\u00AD/x", null)]
    [InlineData("https://ex\u2100mple.com/x", null)]
    [InlineData("x.png", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_plain_web_addresses_are_loaded_and_always_encrypted(string? source, string? expected) =>
        Assert.Equal(expected, RemotePicture.TryGetAddress(source)?.AbsoluteUri);

    /// <summary>The message's style sheet can show a hidden picture again, and a broken one shows its text.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("width=1")]
    [InlineData("style='display:none'")]
    public async Task Text_of_a_hidden_picture_counts_for_the_link_check(string attributes)
    {
        var message = (await ReadAsync(
            $"<a href='https://evil.example.net/'><img src='data:image/png;base64,{Png}' alt='https://www.bank.example' {attributes}></a>")).Formatted!;
        Assert.Equal(LinkVerdict.Warn, Assert.Single(message.Links).Inspection.Verdict);
    }

    [Theory]
    [InlineData("width=1 height=1", false)]
    [InlineData("width='1.0'", false)]
    [InlineData("width='1;'", false)]
    [InlineData("height='+1'", false)]
    [InlineData("width=' 2px'", false)]
    [InlineData("width='0%'", false)]
    [InlineData("width='1;%'", false)]
    [InlineData("hidden", false)]
    [InlineData("style='width:1px;height:1px'", false)]
    [InlineData("style='WIDTH : 0.5PX !important'", false)]
    [InlineData("style='color:red; max-height:0'", false)]
    [InlineData("style='height:0.0em'", false)]
    [InlineData("style='wi/**/dth:1px;display:none'", false)]
    [InlineData("style='visibility:hidden'", false)]
    [InlineData("style='opacity:0'", false)]
    [InlineData("", true)]
    [InlineData("style='width:auto;height:auto;opacity:1'", true)]
    [InlineData("style='width:0.5em;height:10px'", true)]
    [InlineData("width='100%'", true)]
    [InlineData("width='2%'", true)]
    [InlineData("width='2.5%'", true)]
    [InlineData("width=30 height=10", true)]
    [InlineData("style='width:30px;height:10.5px'", true)]
    [InlineData("style='width:100%;max-width:300px;min-width:0'", true)]
    [InlineData("style='border-width:0;line-height:1px;opacity:0.5'", true)]
    [InlineData("style='width:2em;display:block'", true)]
    public async Task Hidden_and_tiny_pictures_are_not_offered(string attributes, bool offered)
    {
        var message = (await ReadAsync($"<p>x</p><img src='https://pictures.example/a.png' {attributes}>")).Formatted!;
        Assert.Equal(offered ? 1 : 0, message.RemotePictures.Count);
    }
}
