using MailMonitor.Security.Links;

namespace MailMonitor.Security.Tests;

public sealed class LinkInspectorTests
{
    private readonly LinkInspector _inspector = new();

    [Fact]
    public void PlainHttpsLink_IsAllowed()
    {
        var result = _inspector.Inspect("https://example.com/path?q=1", "Read more");
        Assert.Equal(LinkVerdict.Allowed, result.Verdict);
        Assert.Equal(LinkRisk.None, result.Risks);
        Assert.True(result.IsOpenable);
        Assert.Equal("https", result.Scheme);
        Assert.Equal("example.com", result.DisplayHostAscii);
        Assert.Equal("https://example.com/path?q=1", result.SafeDisplayUrl);
        Assert.NotNull(result.Uri);
    }

    [Theory]
    [InlineData("javascript:alert(1)", "javascript")]
    [InlineData("  JaVaScRiPt:alert(1)", "javascript")]
    [InlineData("java\nscript:alert(1)", "javascript")]
    [InlineData("\u0001javascript:alert(1)", "javascript")]
    [InlineData("data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==", "data")]
    [InlineData("file:///C:/Windows/System32/calc.exe", "file")]
    [InlineData("vbscript:msgbox(1)", "vbscript")]
    [InlineData("ms-settings:privacy", "ms-settings")]
    [InlineData("search-ms:query=x", "search-ms")]
    [InlineData("ftp://example.com/file", "ftp")]
    [InlineData("mailto:someone@example.com", "mailto")]
    public void NonHttpSchemes_AreBlocked(string href, string scheme)
    {
        var result = _inspector.Inspect(href, null);
        Assert.Equal(LinkVerdict.Block, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.DisallowedScheme));
        Assert.False(result.IsOpenable);
        Assert.Null(result.Uri);
        Assert.Equal(scheme, result.Scheme);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/relative/path")]
    [InlineData("example.com")]
    [InlineData("https://")]
    [InlineData("http://exa mple.com/")]
    public void MalformedLinks_AreBlocked(string href)
    {
        var result = _inspector.Inspect(href, null);
        Assert.Equal(LinkVerdict.Block, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.Malformed));
        Assert.False(result.IsOpenable);
    }

    [Fact]
    public void CyrillicHomograph_IsFlaggedAndShownAsPunycode()
    {
        // "раypal.com": the first two letters are Cyrillic U+0440 and U+0430.
        var result = _inspector.Inspect("https://\u0440\u0430ypal.com/login", "PayPal");
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.InternationalizedHost));
        Assert.True(result.HasRisk(LinkRisk.MixedScriptHost));
        Assert.StartsWith("xn--", result.DisplayHostAscii, StringComparison.Ordinal);
        Assert.Contains(result.DisplayHostAscii, result.SafeDisplayUrl, StringComparison.Ordinal);
        Assert.Equal("\u0440\u0430ypal.com", result.DisplayHostUnicode);
    }

    [Fact]
    public void PunycodeHost_IsFlagged()
    {
        var result = _inspector.Inspect("https://xn--pypal-4ve.com/", null);
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.PunycodeHost));
        Assert.True(result.HasRisk(LinkRisk.InternationalizedHost));
    }

    [Fact]
    public void AllCyrillicHost_IsInternationalizedButNotMixedScript()
    {
        var result = _inspector.Inspect("https://\u043F\u0440\u0438\u043C\u0435\u0440.\u0440\u0444/", null);
        Assert.True(result.HasRisk(LinkRisk.InternationalizedHost));
        Assert.False(result.HasRisk(LinkRisk.MixedScriptHost));
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
    }

    [Fact]
    public void RightToLeftOverrideInDisplayText_IsFlagged()
    {
        var result = _inspector.Inspect("https://example.com/invoice", "invoice\u202Efdp.exe");
        Assert.True(result.HasRisk(LinkRisk.BidiOrInvisibleCharacters));
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
    }

    [Fact]
    public void InvisibleCharactersInHref_AreBlocked_AndEscapedForDisplay()
    {
        var result = _inspector.Inspect("https://exa\u200Bmple.com/\u202Egpj.exe", null);
        Assert.Equal(LinkVerdict.Block, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.BidiOrInvisibleCharacters));
        Assert.DoesNotContain('\u202E', result.SafeDisplayUrl);
        Assert.DoesNotContain('\u200B', result.SafeDisplayUrl);
        Assert.Contains("\\u202E", result.SafeDisplayUrl, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://www.paypal.com@evil.example/")]
    public void EmbeddedCredentials_AreBlocked_AndHiddenInDisplay(string href)
    {
        var result = _inspector.Inspect(href, null);
        Assert.Equal(LinkVerdict.Block, result.Verdict);
        Assert.True(result.HasRisk(LinkRisk.EmbeddedCredentials));
        Assert.DoesNotContain("pass@", result.SafeDisplayUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("paypal", result.SafeDisplayUrl, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://[::1]/")]
    [InlineData("http://3232235777/")]
    public void IpHosts_AreWarned(string href)
    {
        var result = _inspector.Inspect(href, null);
        Assert.True(result.HasRisk(LinkRisk.IpAddressHost));
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
    }

    [Fact]
    public void NonDefaultPort_IsWarned()
    {
        var result = _inspector.Inspect("https://example.com:8443/", null);
        Assert.True(result.HasRisk(LinkRisk.NonDefaultPort));
        Assert.Contains(":8443", result.SafeDisplayUrl, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example.net/login", "https://www.paypal.com/login")]
    [InlineData("https://evil.example.net/login", "paypal.com")]
    [InlineData("https://paypal.com.evil.example/", "www.paypal.com")]
    public void DisplayTextShowingAnotherDomain_IsMismatch(string href, string display)
    {
        var result = _inspector.Inspect(href, display);
        Assert.True(result.HasRisk(LinkRisk.DisplayTextMismatch));
        Assert.Equal(LinkVerdict.Warn, result.Verdict);
    }

    [Theory]
    [InlineData("https://example.com/", "example.com")]
    [InlineData("https://www.example.com/a", "https://example.com/a")]
    [InlineData("https://example.com/", "Click here")]
    [InlineData("https://example.com/", "EXAMPLE.COM")]
    [InlineData("https://example.com/", "")]
    public void MatchingOrNonUrlDisplayText_IsNotMismatch(string href, string display)
    {
        var result = _inspector.Inspect(href, display);
        Assert.False(result.HasRisk(LinkRisk.DisplayTextMismatch));
    }

    [Fact]
    public void VeryLongUrl_IsFlagged_AndOversizedUrlIsBlocked()
    {
        var longHref = "https://example.com/?q=" + new string('a', LinkInspector.LongUrlThreshold);
        var result = _inspector.Inspect(longHref, null);
        Assert.True(result.HasRisk(LinkRisk.ExcessiveLength));
        Assert.Equal(LinkVerdict.Warn, result.Verdict);

        var hugeHref = "https://example.com/?q=" + new string('a', LinkInspector.MaxUrlLength);
        var huge = _inspector.Inspect(hugeHref, null);
        Assert.Equal(LinkVerdict.Block, huge.Verdict);
        Assert.True(huge.SafeDisplayUrl.Length <= 2048);
    }

    [Fact]
    public void NullHref_IsBlockedWithoutThrowing()
    {
        var result = _inspector.Inspect(null!, null);
        Assert.Equal(LinkVerdict.Block, result.Verdict);
    }
}
