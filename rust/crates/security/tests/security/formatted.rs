use mailmonitor_core::CancellationToken;
use mailmonitor_security::{
    FormattedMessage, LinkVerdict, RemotePicture, SafeMessageReader, SafeMessageView, SafeReadOptions,
    content::{MAX_PAGE_BYTES, MAX_REMOTE_PICTURES},
};
use std::time::{Duration, Instant};
use url::Url;

/// 1x1 PNG.
const PNG: &str = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

// No time limit: a debug build on a busy PC is slow, and the limit has its own tests.
fn read_with_picture(html: &str, picture_type: &str, picture: &str) -> SafeMessageView {
    let mime = [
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
        &format!("Content-Type: {picture_type}"),
        "Content-ID: <logo@example>",
        "Content-Transfer-Encoding: base64",
        "",
        picture,
        "--b1--",
        "",
    ]
    .join("\r\n");
    SafeMessageReader::new()
        .read(mime.as_bytes(), &SafeReadOptions { timeout: None, ..SafeReadOptions::default() }, &CancellationToken::new())
        .unwrap()
}

fn read(html: &str) -> SafeMessageView {
    read_with_picture(html, "image/png", PNG)
}

fn formatted(html: &str) -> FormattedMessage {
    read(html).formatted.unwrap()
}

/// The page without its fixed head, whose policy and style contain words the tests look for.
fn body(html: &str) -> String {
    let page = formatted(html).html;
    assert!(page.starts_with(
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none';"
    ));
    page[page.find("</style>").unwrap()..].to_owned()
}

/// Base64 in lines, as in a message.
fn zeros(size: usize) -> String {
    let encoded = "A".repeat(size.div_ceil(3) * 4);
    encoded.as_bytes().chunks(76).map(|line| std::str::from_utf8(line).unwrap()).collect::<Vec<_>>().join("\r\n")
}

#[test]
fn active_and_remote_content_never_reaches_the_page() {
    for html in [
        "<script>alert(1)</script>",
        "<script>if (a</script",
        "<ScRiPt src=https://evil.example/x.js></sCrIpT>",
        "<iframe src='https://evil.example/'>evil.example</iframe>",
        "<object data='https://evil.example/x'><embed src='https://evil.example/x'></object>",
        "<svg onload=alert(1)><image href='https://evil.example/x.png'/></svg>",
        "<math><mtext><img src=x onerror=alert(1)></mtext></math>",
        "<p onclick='alert(1)' onmouseover=alert(1)>x</p>",
        "<form action='https://evil.example/'><input name=password><button formaction='https://evil.example'></button></form>",
        "<meta http-equiv=refresh content='0;url=https://evil.example/'>",
        "<base href='https://evil.example/'>",
        "<link rel=stylesheet href='https://evil.example/x.css'>",
        "<img src='https://evil.example/x.png' srcset='https://evil.example/y.png 2x' width=100 height=50>",
        "<img src='//evil.example/x.png'>",
        "<img src='file://evil.example/share/x.png'>",
        "<img src='data:image/svg+xml;base64,PHN2Zy8+'>",
        "<table background='https://evil.example/x.png'><tr><td background='https://evil.example/x.png'>x</td></tr></table>",
        "<video poster='https://evil.example/x.png' src='https://evil.example/x'></video>",
        "<p style=\"background:url(https://evil.example/x.png)\">x</p>",
        "<p style=\"background:image-set('https://evil.example/x.png' 1x)\">x</p>",
        "<style>@import 'https://evil.example/x.css'; p{background:url('https://evil.example/x')}</style>",
        "<style>@font-face{font-family:x;src:url(https://evil.example/x.woff)}</style>",
        "<title></title><script>alert(1)</script>",
        "<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\"></noscript>",
    ] {
        let body = body(&format!("<html><body><b>before</b>{html}</body></html>"));
        assert!(body.contains("<b>before</b>"), "{html}");
        let lower = body.to_lowercase();
        for forbidden in [
            "evil.example",
            "alert(1)",
            "<script",
            "<iframe",
            "<svg",
            "<form",
            "<input",
            "<meta",
            "<base",
            "<link",
            "url(",
            "onerror",
            "onclick",
            "onload",
        ] {
            assert!(!lower.contains(forbidden), "{forbidden} in {body}");
        }
    }
}

#[test]
fn layout_colours_and_text_are_kept() {
    let body = body(
        "<html><head><style>.big > td { color: green }</style></head><body bgcolor=\"#eeeeee\">
<table width=\"600\" cellpadding=\"4\"><tr class=\"big\"><td align=\"center\" style=\"color:#ff0000;font-weight:bold\">5 &lt; 6 &amp; ok</td></tr></table></body></html>",
    );
    for part in [
        ".big > td { color: green }",
        "<div bgcolor=\"#eeeeee\">",
        "<table width=\"600\" cellpadding=\"4\">",
        "<td align=\"center\" style=\"color:#ff0000;font-weight:bold\">5 &lt; 6 &amp; ok</td>",
    ] {
        assert!(body.contains(part), "{part} not in {body}");
    }
}

#[test]
fn a_style_sheet_cannot_close_its_element() {
    let body = body("<style>p{content:'&lt;/style><img src=x onerror=alert(1)>'}</style><p>x</p>");
    assert!(!body.to_lowercase().contains("<img"), "{body}");
}

#[test]
fn direction_overrides_and_control_characters_are_removed() {
    assert!(body("<p>a\u{202E}b\u{2066}c\u{7}d</p>").contains("<p>abcd</p>"));
}

#[test]
fn pictures_of_the_message_are_embedded_and_others_become_a_placeholder() {
    let view = read(
        "<img src='cid:logo@example' alt='Logo' width=40><img src='cid:missing' alt='Missing'><img src='https://example.org/a.png' alt='Remote' width=50 height=20>",
    );
    let page = view.formatted.unwrap();
    let html = page.html.replace("&#43;", "+");
    assert!(html.contains(&format!("<img src=\"data:image/png;base64,{PNG}\" alt=\"Logo\" width=\"40\">")), "{html}");
    assert!(html.contains(">Missing</span>"));
    assert!(html.contains("style=\"width:50px;height:20px;\">Remote</span>"), "{html}");
    assert!(!html.contains("example.org"));
    assert_eq!(page.omitted_images, 0);
    assert_eq!(view.blocked_remote_resources, 1);
}

#[test]
fn a_tracking_pixel_leaves_nothing_behind() {
    assert!(!body("<p>x</p><img src='https://example.org/open?id=1' width=1 height=1>").contains("mm-blocked"));
}

#[test]
fn pictures_of_other_types_are_left_out_and_counted() {
    for kind in ["image/svg+xml", "text/html"] {
        let page = read_with_picture("<img src='cid:logo@example' alt='Logo'>", kind, PNG).formatted.unwrap();
        assert!(!page.html.contains("<img"));
        assert_eq!(page.omitted_images, 1, "{kind}");
    }
}

#[test]
fn pictures_share_a_size_limit() {
    // 600 KB each (800 KB as text): only the first one fits.
    let html = "<img src='cid:logo@example'><img src='cid:logo@example'>";
    let page = read_with_picture(html, "image/png", &zeros(600_000)).formatted.unwrap();
    assert!((800_000..=MAX_PAGE_BYTES).contains(&page.html.len()), "{}", page.html.len());
    assert_eq!(page.omitted_images, 1);
}

#[test]
fn a_page_that_is_too_large_is_only_shown_as_text() {
    let view = read(&format!("<p>start</p>{}", "<b><i>&lt;</i></b>\r\n".repeat(90_000)));
    assert!(view.has_html);
    assert!(view.formatted.is_none());
    assert!(view.plain_text.contains("start"));
}

#[test]
fn links_only_hold_an_index_and_show_their_real_address() {
    let page = formatted(
        "<a href='https://example.org/?a=1&amp;b=2' title='https://bank.example'>Read <b>more</b></a> <a href='https://evil.example/'>www.bank.example</a>",
    );
    let base = &page.link_base;
    let expected = format!("<a href=\"{base}0\" title=\"https://example.org/?a=1&amp;b=2\">Read <b>more</b></a>");
    assert!(page.html.contains(&expected), "{}", page.html);
    let link = |index: &str| page.try_get_link(&Url::parse(&format!("{base}{index}")).unwrap());
    assert_eq!(link("0").unwrap().href, "https://example.org/?a=1&b=2");
    assert_eq!(link("1").unwrap().inspection.verdict, LinkVerdict::Warn);
    assert_eq!(page.links.len(), 2);
}

#[test]
fn any_other_address_is_not_a_link_of_the_message() {
    let page = formatted("<a href='https://example.org/'>x</a>");
    for address in [
        "https://link.invalid/0",
        "*1",
        "*-1",
        "*0?x",
        "https://link.invalid.evil.example/0",
        "http://link.invalid/0",
        "file:///c:/0",
    ] {
        let address = Url::parse(&address.replace('*', &page.link_base)).unwrap();
        assert!(page.try_get_link(&address).is_none(), "{address}");
    }
}

#[test]
fn links_to_anything_but_the_web_do_nothing() {
    for href in [
        "javascript:alert(1)",
        "java\tscript:alert(1)",
        "data:text/html,x",
        "file:///c:/windows/system32/calc.exe",
        "ms-settings:privacy",
        "#top",
        "/relative",
    ] {
        let page = formatted(&format!("<a href=\"{href}\">x</a>"));
        assert!(page.html.contains("<a>x</a>"), "{href}");
        assert_eq!(page.links, []);
    }
}

#[test]
fn nested_and_unclosed_links_keep_their_own_address() {
    let page = formatted("<a href='https://one.example/'>one<a href='https://two.example/'>two");
    let base = &page.link_base;
    let expected =
        format!("{base}0\" title=\"https://one.example/\">one</a><a href=\"{base}1\" title=\"https://two.example/\">two");
    assert!(page.html.contains(&expected), "{}", page.html);
}

/// The text a browser shows inside the link must be the text that is checked.
#[test]
fn a_misleading_link_is_recognised_in_any_markup() {
    for html in [
        "<a href='https://evil.example/'><table><tr><td></a>www.bank.example</td></tr></table>",
        "<a href='https://evil.example/'><table><tr><td><a href='https://www.bank.example/'></a>www.bank.example</td></tr></table></a>",
        "<a href='https://evil.example/'><table></table><table></a><caption>www.bank.example</caption></table></a>",
        "<a href='https://evil.example/'>{spaces}www.bank.example</a>",
        "<a href='https://evil.example/'>www.bank.example<img width=1 src='https://x.example/p' alt='_'></a>",
        "<a href='https://evil.example/'>www.bank.example<span style='display:none'>_</span></a>",
        "<table><tr><td><a href='https://evil.example/'>www.bank.example<table><table></table></td><td>_x</td></tr></table>",
        "<p><a href='https://evil.example/'>www.bank.example<table><tr><td>_x</td></tr></table></a>",
        "<a href='https://evil.example/'>{dots}www.bank.example</a>",
    ] {
        let page = formatted(&html.replace("{spaces}", &" \r\n".repeat(3000)).replace("{dots}", &". ".repeat(3000)));
        assert_eq!(page.links.len(), 1, "{html}");
        assert_eq!(page.links[0].inspection.verdict, LinkVerdict::Warn, "{html}");
    }
}

/// With many open blocks a browser would let the link continue after its end tag.
#[test]
fn blocks_inside_a_link_are_closed_before_it() {
    let (open, close) = ("<div>".repeat(12), "</div>".repeat(12));
    let html = formatted(&format!("<div><a href='https://evil.example/'>x{open}</a>www.bank.example{close}after</div>")).html;
    assert!(html.contains(&format!("{close}</a>www.bank.exampleafter</div>")), "{html}");
}

#[test]
fn a_style_split_over_two_elements_is_cleaned_as_one() {
    let body = body(
        "<style>.x::before{content</style><style>:'www.bank.example'} .y{background:u</style><style>rl(https://evil.example/)}</style>",
    );
    assert!(!body.contains("content"), "{body}");
    assert!(!body.contains("url("), "{body}");
}

#[test]
fn a_link_ends_with_its_cell_and_a_link_around_a_table_keeps_working() {
    let page = formatted(
        "<table><tr><td><a href='https://one.example/'>one</td><td>two</td></tr></table><a href='https://two.example/'><table><tr><td>Button</td></tr></table></a>after",
    );
    assert!(page.html.contains(">one</a></td><td>two</td>"), "{}", page.html);
    assert!(page.html.contains("<table><tr><td>Button</td></tr></table></a>after"), "{}", page.html);
    assert_eq!(page.links.iter().map(|link| link.display_text.as_str()).collect::<Vec<_>>(), ["one", "Button"]);
}

#[test]
fn invisible_characters_cannot_hide_an_address_in_a_style() {
    for invisible in ["&#x202A;", "&#1;", "\u{2066}"] {
        let body = body(&format!("<div style=\"background:u{invisible}rl(http://127.0.0.1:1/x)\">x</div>"));
        assert!(!body.to_lowercase().contains("url("), "{body}");
    }
}

/// Decoding it for every reference would take minutes.
#[test]
fn a_picture_that_does_not_fit_is_decoded_once() {
    let html = "<img width=1 src=cid:logo@example>\r\n".repeat(20_000);
    let page = read_with_picture(&html, "image/png", &zeros(1_060_000)).formatted.unwrap();
    assert_eq!(page.omitted_images, 20_000);
}

#[test]
fn hostile_markup_is_handled_in_reasonable_time() {
    let clock = Instant::now();
    for piece in [
        "<a href='https://a.example/'>",
        "<img src='cid:logo@example'>",
        "<p style='/*",
        "<style>@font-face{",
        "<div><div style=\"url(url(url(\">",
    ] {
        read(&format!("{piece}\r\n").repeat(20_000));
    }
    assert!(clock.elapsed() < Duration::from_secs(20), "{:?}", clock.elapsed());
}

#[test]
fn a_plain_text_message_has_no_formatted_page() {
    let raw = b"Subject: x\r\nContent-Type: text/plain\r\n\r\n<b>x</b>\r\n";
    let view = SafeMessageReader::new().read(raw, &SafeReadOptions::default(), &CancellationToken::new()).unwrap();
    assert!(!view.has_html);
    assert!(view.formatted.is_none());
}

#[test]
fn remote_pictures_are_listed_but_the_page_has_only_placeholders() {
    let page = formatted(
        "<img src='http://pictures.example/a.png?x=1&amp;y=2' width=200 height=50 alt='A \"b\" <i>' onload=alert(1)>\
         <img src='//pictures.example/b.png'><img src='https://pictures.example/pixel.gif' width=1 height=1>\
         <img src='https://pictures.example:8443/c.png'><img src='file:///c:/d.png'><img src='cid:logo@example'>",
    );
    let addresses: Vec<_> = page.remote_pictures.iter().map(|picture| picture.address().as_str()).collect();
    assert_eq!(addresses, ["https://pictures.example/a.png?x=1&y=2", "https://pictures.example/b.png"]);
    assert!(!page.html.contains("pictures.example"));
    for picture in &page.remote_pictures {
        assert!(page.html.contains(&format!("data-mm-picture=\"{}\"", picture.id())));
    }
    assert_ne!(page.remote_pictures[0].id(), page.remote_pictures[1].id());

    let picture = &page.remote_pictures[0];
    let image = picture.create_image("image/png", b"png").unwrap();
    assert!(image.starts_with("<img src=\"data:image/png;base64,cG5n\" alt=\"A &quot;b&quot; &lt;i&gt;\""), "{image}");
    assert!(image.ends_with('>'));
    assert!(!image.contains("onload"));
    assert_eq!(picture.create_image("image/svg+xml", &[1]), None);
}

#[test]
fn a_message_cannot_forge_a_placeholder_and_the_number_of_pictures_is_limited() {
    let forged = formatted("<span class=mm-blocked data-mm-picture='1-0'>x</span>");
    assert!(forged.remote_pictures.is_empty());
    assert!(!forged.html.contains("data-mm-picture"));

    let many: String = (0..500).map(|i| format!("<img src='https://pictures.example/{i}.png'>")).collect();
    assert_eq!(formatted(&many).remote_pictures.len(), MAX_REMOTE_PICTURES);
}

#[test]
fn only_plain_web_addresses_are_loaded_and_always_encrypted() {
    for (source, expected) in [
        ("http://a.example/x.png", Some("https://a.example/x.png")),
        (" https://a.example/x.png ", Some("https://a.example/x.png")),
        ("https://a.example:443/x", Some("https://a.example/x")),
        ("http://a.example:443/x", None),
        ("https://a.example:22/x", None),
        ("https://user:secret@a.example/x", None),
        ("ftp://a.example/x", None),
        ("javascript:alert(1)", None),
        ("\\\\server\\share\\x.png", None),
        ("https://\u{AD}/x", None),
        ("https://ex\u{2100}mple.com/x", None),
        ("x.png", None),
        ("https://:@a.example/x", None),
        ("https://a\t.example/x", None),
        ("https:///a.example/x", None),
        ("https://a..example/x", None),
        ("", None),
    ] {
        assert_eq!(RemotePicture::try_get_address(source).as_ref().map(Url::as_str), expected, "{source}");
    }
}

/// The message's style sheet can show a hidden picture again, and a broken one shows its text.
#[test]
fn text_of_a_hidden_picture_counts_for_the_link_check() {
    for attributes in ["", "width=1", "style='display:none'"] {
        let page = formatted(&format!(
            "<a href='https://evil.example.net/'><img src='data:image/png;base64,{PNG}' alt='https://www.bank.example' {attributes}></a>"
        ));
        assert_eq!(page.links.len(), 1);
        assert_eq!(page.links[0].inspection.verdict, LinkVerdict::Warn, "{attributes}");
    }
}

#[test]
fn hidden_and_tiny_pictures_are_not_offered() {
    for (attributes, offered) in [
        ("width=1 height=1", false),
        ("width='1.0'", false),
        ("width='1;'", false),
        ("height='+1'", false),
        ("width=' 2px'", false),
        ("width='0%'", false),
        ("width='1;%'", false),
        ("hidden", false),
        ("style='width:1px;height:1px'", false),
        ("style='WIDTH : 0.5PX !important'", false),
        ("style='color:red; max-height:0'", false),
        ("style='height:0.0em'", false),
        ("style='wi/**/dth:1px;display:none'", false),
        ("style='visibility:hidden'", false),
        ("style='opacity:0'", false),
        ("", true),
        ("style='width:auto;height:auto;opacity:1'", true),
        ("style='width:0.5em;height:10px'", true),
        ("width='100%'", true),
        ("width='2%'", true),
        ("width='2.5%'", true),
        ("width=30 height=10", true),
        ("style='width:30px;height:10.5px'", true),
        ("style='width:100%;max-width:300px;min-width:0'", true),
        ("style='border-width:0;line-height:1px;opacity:0.5'", true),
        ("style='width:2em;display:block'", true),
    ] {
        let page = formatted(&format!("<p>x</p><img src='https://pictures.example/a.png' {attributes}>"));
        assert_eq!(page.remote_pictures.len(), usize::from(offered), "{attributes}");
    }
}
