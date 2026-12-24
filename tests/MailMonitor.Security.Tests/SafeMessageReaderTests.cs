using System.Text;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Security.Tests;

public sealed class SafeMessageReaderTests
{
    private readonly SafeMessageReader _reader = new(new LinkInspector(), TimeProvider.System);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryStream Mime(string text) => new(Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n", StringComparison.Ordinal)));

    private Task<SafeMessageView> ReadAsync(string mime, SafeReadOptions? options = null) =>
        _reader.ReadAsync(Mime(mime), options ?? SafeReadOptions.Default, Ct);

    private const string Headers = """
        From: Alice Example <alice@example.com>
        To: Bob <bob@example.org>, carol@example.net
        Cc: dave@example.com
        Subject: Hello
        Date: Tue, 08 Dec 2026 10:15:00 +0100
        MIME-Version: 1.0


        """;

    [Fact]
    public async Task MultipartAlternative_PrefersPlainText()
    {
        var view = await ReadAsync(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: multipart/alternative; boundary=\"b1\"\n", StringComparison.Ordinal) + """

            --b1
            Content-Type: text/plain; charset=utf-8

            Plain body text.
            --b1
            Content-Type: text/html; charset=utf-8

            <html><body><p>HTML body text</p></body></html>
            --b1--
            """);

        Assert.Equal(BodySource.PlainTextPart, view.BodySource);
        Assert.Contains("Plain body text.", view.PlainText, StringComparison.Ordinal);
        Assert.DoesNotContain("HTML body text", view.PlainText, StringComparison.Ordinal);
        Assert.Equal("Alice Example <alice@example.com>", view.From);
        Assert.Equal("Bob <bob@example.org>, carol@example.net", view.To);
        Assert.Equal("dave@example.com", view.Cc);
        Assert.Equal("Hello", view.Subject);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 15, 0, TimeSpan.Zero), view.DateUtc);
        Assert.Equal(TimeSpan.Zero, view.DateUtc!.Value.Offset);
        Assert.False(view.Truncated);
        Assert.Empty(view.Warnings);
    }

    [Theory]
    [InlineData("text/plain", "\n\n \u00A0\n\u200C \u034F\n\nPayment\n\n\n\t\n\nOrder 1\n  Item\n\n\n")]
    [InlineData("text/html", "<table><tr><td>&nbsp;</td></tr><tr><td><br><br><br>&zwnj;&nbsp;</td></tr></table><p>Payment</p><br><br><br><br><p>Order 1<br>  Item</p><br><br>")]
    public async Task Runs_of_empty_lines_are_shown_as_one(string type, string body)
    {
        var view = await ReadAsync($"Subject: x\nMIME-Version: 1.0\nContent-Type: {type}; charset=utf-8\n\n{body}");

        Assert.Equal("Payment||Order 1|Item", string.Join('|', view.PlainText.TrimEnd().ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim())));
    }

    [Fact]
    public async Task HtmlOnly_IsConvertedWithoutScriptOrStyleContent()
    {
        var view = await ReadAsync(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: text/html; charset=utf-8\n", StringComparison.Ordinal) + """
            <html><head><style>body { color: red; } .secret-style {}</style>
            <script>alert('stolen-cookie');</script></head>
            <body><p>Visible paragraph</p><script type="text/javascript">document.write('evil-script')</script>
            <a href="https://example.com/offer">Offer</a></body></html>
            """);

        Assert.Equal(BodySource.ConvertedFromHtml, view.BodySource);
        Assert.Contains("Visible paragraph", view.PlainText, StringComparison.Ordinal);
        Assert.DoesNotContain("stolen-cookie", view.PlainText, StringComparison.Ordinal);
        Assert.DoesNotContain("evil-script", view.PlainText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-style", view.PlainText, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", view.PlainText, StringComparison.Ordinal);

        var link = Assert.Single(view.Links);
        Assert.Equal("https://example.com/offer", link.Href);
        Assert.Equal("Offer", link.DisplayText);
        Assert.Equal(LinkOrigin.HtmlAnchor, link.Origin);
        Assert.Equal(LinkVerdict.Allowed, link.Inspection.Verdict);
    }

    [Fact]
    public async Task RemoteResources_AreCountedNotFetched()
    {
        var view = await ReadAsync(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: text/html\n", StringComparison.Ordinal) + """
            <html><head>
            <link rel="stylesheet" href="https://tracker.invalid/s.css">
            <style>@import url("https://tracker.invalid/i.css"); @import 'https://tracker.invalid/j.css'; div { background: url(https://tracker.invalid/bg.png) }</style>
            </head><body background="https://tracker.invalid/body.png">
            <img src="https://tracker.invalid/pixel.gif" width="1" height="1">
            <img src="cid:inline-logo@local">
            <img src="data:image/png;base64,iVBORw0KGgo=">
            <img srcset="https://tracker.invalid/a.png 1x, https://tracker.invalid/b.png 2x">
            <div style="background-image:url('http://tracker.invalid/div.png')">x</div>
            <iframe src="https://tracker.invalid/frame"></iframe>
            <object data="https://tracker.invalid/obj"></object>
            <embed src="https://tracker.invalid/embed">
            </body></html>
            """);

        // link, @import url(), @import '...', css url(), body background, img, srcset, inline style, iframe, object, embed.
        Assert.Equal(11, view.BlockedRemoteResources);
        Assert.Empty(view.Links);
    }

    [Fact]
    public async Task PlainTextUrls_AreExtractedAndInspected()
    {
        var view = await ReadAsync(Headers + """
            See https://example.com/page. Also (www.example.org/info) and javascript:alert(1)
            and a homograph https://xn--pypal-4ve.com/login, thanks.
            """);

        Assert.Contains(view.Links, l => l.Href == "https://example.com/page" && l.Origin == LinkOrigin.PlainText && l.Inspection.Verdict == LinkVerdict.Allowed);
        Assert.Contains(view.Links, l => l.Href == "http://www.example.org/info");
        Assert.Contains(view.Links, l => l.Href == "https://xn--pypal-4ve.com/login" && l.Inspection.HasRisk(LinkRisk.PunycodeHost));
        Assert.DoesNotContain(view.Links, l => l.Href.StartsWith("javascript", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HostileAnchors_AreInspected()
    {
        var view = await ReadAsync(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: text/html\n", StringComparison.Ordinal) + """
            <a href="javascript:alert(1)">Click</a>
            <a href="https://evil.example.net/login">https://www.paypal.com/login</a>
            """);

        var anchors = view.Links.Where(l => l.Origin == LinkOrigin.HtmlAnchor).ToList();
        Assert.Equal(2, anchors.Count);
        Assert.Equal(LinkVerdict.Block, anchors[0].Inspection.Verdict);
        Assert.True(anchors[1].Inspection.HasRisk(LinkRisk.DisplayTextMismatch));
        Assert.Equal("https://evil.example.net/login", anchors[1].Href);

        // The visible anchor text also appears in the converted body and is reported as its own
        // plain-text link pointing where the text says.
        Assert.Contains(view.Links, l => l.Origin == LinkOrigin.PlainText && l.Href == "https://www.paypal.com/login");
    }

    [Fact]
    public async Task NestingBeyondDepthLimit_ProducesWarningNotCrash()
    {
        var builder = new StringBuilder(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"b0\"\n", StringComparison.Ordinal));
        builder.Append('\n');
        const int depth = 12;
        for (var i = 0; i < depth; i++)
        {
            builder.Append("--b").Append(i).Append('\n');
            builder.Append("Content-Type: multipart/mixed; boundary=\"b").Append(i + 1).Append("\"\n\n");
        }

        builder.Append("--b").Append(depth).Append("\nContent-Type: text/plain\n\nDeep text\n--b").Append(depth).Append("--\n");
        for (var i = depth - 1; i >= 0; i--)
        {
            builder.Append("--b").Append(i).Append("--\n");
        }

        var view = await ReadAsync(builder.ToString(), new SafeReadOptions { MaxMimeDepth = 4 });
        Assert.Contains(view.Warnings, w => w.Contains("nested", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Deep text", view.PlainText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedInput_IsTruncatedAndFlagged()
    {
        var mime = Headers + string.Concat(Enumerable.Repeat("Line of body text that repeats.\n", 500));
        var view = await ReadAsync(mime, new SafeReadOptions { MaxInputBytes = 1024 });
        Assert.True(view.Truncated);
        Assert.Contains(view.Warnings, w => w.Contains("1024", StringComparison.Ordinal));
        Assert.True(view.PlainText.Length < 1024);
    }

    [Fact]
    public async Task LongText_IsCappedAtMaxTextChars()
    {
        var mime = Headers + string.Concat(Enumerable.Repeat("0123456789", 1000));
        var view = await ReadAsync(mime, new SafeReadOptions { MaxTextChars = 100 });
        Assert.True(view.Truncated);
        Assert.Equal(100, view.PlainText.Length);
        Assert.NotEmpty(view.Warnings);
    }

    [Fact]
    public async Task LongHtml_ConversionIsCapped()
    {
        var mime = Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: text/html\n", StringComparison.Ordinal)
            + "<html><body>" + string.Concat(Enumerable.Repeat("<p>paragraph text</p>", 2000)) + "</body></html>";
        var view = await ReadAsync(mime, new SafeReadOptions { MaxTextChars = 200 });
        Assert.True(view.Truncated);
        Assert.True(view.PlainText.Length <= 200);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\u0001\u0002 garbage ÿþ")]
    [InlineData("Content-Type: multipart/mixed; boundary=x\r\n\r\n--x\r\nContent-Type: text/plain\r\n")]
    [InlineData("From: <<<@@@>>>\r\nSubject: =?bogus?Q?=ZZ?=\r\nContent-Type: text/html; charset=no-such-charset\r\n\r\n<a href=\"\r\n")]
    [InlineData("Content-Type: message/rfc822\r\n\r\nContent-Type: message/rfc822\r\n\r\n")]
    public async Task MalformedInput_DoesNotThrow(string mime)
    {
        var view = await _reader.ReadAsync(new MemoryStream(Encoding.Latin1.GetBytes(mime)), SafeReadOptions.Default, Ct);
        Assert.NotNull(view);
    }

    [Fact]
    public async Task RandomBytes_DoNotThrow()
    {
        var random = new Random(12345);
        for (var i = 0; i < 20; i++)
        {
            var bytes = new byte[random.Next(1, 4096)];
            random.NextBytes(bytes);
            var view = await _reader.ReadAsync(new MemoryStream(bytes), SafeReadOptions.Default, Ct);
            Assert.NotNull(view);
        }
    }

    [Fact]
    public async Task HostileAttachmentNames_AreSanitized()
    {
        var view = await ReadAsync(Headers.Replace("MIME-Version: 1.0\n", "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"m\"\n", StringComparison.Ordinal) + """

            --m
            Content-Type: text/plain

            See attachments.
            --m
            Content-Type: application/octet-stream
            Content-Disposition: attachment; filename="../../Windows/System32/evil.exe"
            Content-Transfer-Encoding: base64

            TVqQAAMAAAAEAAAA//8AALgAAAAAAAAAQAAAAAAAAAA=
            --m
            Content-Type: application/pdf
            Content-Disposition: attachment; filename*=utf-8''invoice%E2%80%AEfdp.exe

            data
            --m
            Content-Type: text/plain
            Content-Disposition: attachment; filename="CON.txt"

            text attachment
            --m
            Content-Type: image/png
            Content-Disposition: inline; filename="logo.png"
            Content-ID: <logo@local>

            png
            --m--
            """);

        Assert.Equal(4, view.Attachments.Count);
        var exe = view.Attachments[0];
        Assert.Equal("evil.exe", exe.SanitizedFileName);
        Assert.True(exe.IsPotentiallyDangerous);
        Assert.Equal("application/octet-stream", exe.ContentType);
        Assert.NotNull(exe.ApproximateSizeBytes);

        var disguised = view.Attachments[1];
        Assert.Equal("invoicefdp.exe", disguised.SanitizedFileName);
        Assert.True(disguised.IsPotentiallyDangerous);
        Assert.Contains("\\u202E", disguised.OriginalFileNameForDisplay, StringComparison.Ordinal);
        Assert.DoesNotContain('‮', disguised.OriginalFileNameForDisplay);

        Assert.Equal("_CON.txt", view.Attachments[2].SanitizedFileName);
        Assert.False(view.Attachments[2].IsPotentiallyDangerous);
        Assert.True(view.Attachments[3].IsInline);

        Assert.Contains(view.Warnings, w => w.Contains("attachment name", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("See attachments.", view.PlainText.Trim());
    }

    [Fact]
    public async Task EncodedWordHeaders_AreDecoded()
    {
        var view = await ReadAsync("""
            From: =?UTF-8?Q?Ji=C5=99=C3=AD_Nov=C3=A1k?= <jiri@example.cz>
            Subject: =?UTF-8?B?xb1sdcWlb3XEjWvDvSBrxa/FiA==?=
            Content-Type: text/plain; charset=utf-8

            body
            """);

        Assert.Equal("Žluťoučký kůň", view.Subject);
        Assert.Equal("Jiří Novák <jiri@example.cz>", view.From);
    }

    [Fact]
    public async Task BidiAndInvisibleCharacters_AreNeutralizedEverywhere()
    {
        var view = await ReadAsync("""
            From: =?UTF-8?Q?Support=E2=80=AE?= <support@example.com>
            Subject: =?UTF-8?Q?Invoice_=E2=80=AEcod.exe_=E2=80=8B?=
            Content-Type: text/plain; charset=utf-8
            Content-Transfer-Encoding: quoted-printable

            Pay=E2=80=AE now=E2=80=8B=EF=BB=BF=01 please
            """);

        foreach (var text in new[] { view.Subject, view.From, view.PlainText })
        {
            Assert.DoesNotContain('‮', text);
            Assert.DoesNotContain('​', text);
            Assert.DoesNotContain('﻿', text);
            Assert.DoesNotContain('\u0001', text);
        }

        Assert.Equal("Invoice cod.exe", view.Subject);
        Assert.Contains(view.Warnings, w => w.Contains("subject", StringComparison.Ordinal));
        Assert.Contains(view.Warnings, w => w.Contains("message text", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SenderDisplayNameWithDifferentAddress_IsWarned()
    {
        var view = await ReadAsync("""
            From: "ceo@bank.example" <attacker@evil.example>
            Subject: x

            body
            """);
        Assert.Contains(view.Warnings, w => w.Contains("display name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingDate_IsNull()
    {
        var view = await ReadAsync("Subject: x\n\nbody\n");
        Assert.Null(view.DateUtc);
        Assert.Equal(BodySource.PlainTextPart, view.BodySource);
    }

    [Fact]
    public async Task Timeout_ThrowsMessageProcessingTimeoutException()
    {
        var time = new FakeTimeProvider();
        var reader = new SafeMessageReader(new LinkInspector(), time);
        using var stream = new StallingStream();
        var task = reader.ReadAsync(stream, new SafeReadOptions { Timeout = TimeSpan.FromSeconds(5) }, Ct);

        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        time.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<MessageProcessingTimeoutException>(() => task);
    }

    [Fact]
    public async Task CallerCancellation_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new StallingStream();
        var task = _reader.ReadAsync(stream, SafeReadOptions.Default, cts.Token);
        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.IsNotType<MessageProcessingTimeoutException>(ex);
    }

    [Fact]
    public async Task InvalidOptions_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _reader.ReadAsync(new MemoryStream(), new SafeReadOptions { MaxInputBytes = 0 }, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _reader.ReadAsync(null!, SafeReadOptions.Default, Ct));
    }

    [Fact]
    public async Task LinkLimit_IsEnforced()
    {
        var body = string.Join(' ', Enumerable.Range(0, 50).Select(i => $"https://example.com/{i}"));
        var view = await ReadAsync(Headers + body, new SafeReadOptions { MaxLinks = 10 });
        Assert.Equal(10, view.Links.Count);
        Assert.Contains(view.Warnings, w => w.Contains("links", StringComparison.Ordinal));
    }

    /// <summary>A stream whose reads never complete until cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
