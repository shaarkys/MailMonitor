using MailMonitor.Security.Content;
using MailMonitor.Security.Text;

namespace MailMonitor.Security.Tests;

public sealed class AttachmentFileNameSanitizerTests
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\Windows\\System32\\evil.exe", "evil.exe")]
    [InlineData("C:\\Windows\\evil.exe", "evil.exe")]
    [InlineData("C:evil.exe", "evil.exe")]
    [InlineData("\\\\server\\share\\x.txt", "x.txt")]
    [InlineData("/absolute/unix/path.sh", "path.sh")]
    [InlineData("file.txt:Zone.Identifier", "file.txt")]
    [InlineData("file.txt::$DATA", "file.txt")]
    [InlineData("a<b>c|d?e*f\".txt", "a_b_c_d_e_f_.txt")]
    [InlineData("evil\u202Etxt.exe", "eviltxt.exe")]
    [InlineData("zero\u200Bwidth.txt", "zerowidth.txt")]
    [InlineData("a\u0000b\u0007c.txt", "abc.txt")]
    [InlineData("name. . .", "name")]
    [InlineData("trailing.txt   ", "trailing.txt")]
    [InlineData("multi    space.txt", "multi space.txt")]
    [InlineData("..", "attachment.bin")]
    [InlineData("...", "attachment.bin")]
    [InlineData("", "attachment.bin")]
    [InlineData("   ", "attachment.bin")]
    [InlineData("\u202E", "attachment.bin")]
    [InlineData("dir/", "attachment.bin")]
    public void Sanitize_ProducesSafeComponent(string input, string expected)
    {
        Assert.Equal(expected, AttachmentFileNameSanitizer.Sanitize(input));
    }

    [Fact]
    public void Sanitize_Null_ReturnsFallback()
    {
        Assert.Equal("attachment.bin", AttachmentFileNameSanitizer.Sanitize(null));
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("PRN.tar.gz", "_PRN.tar.gz")]
    [InlineData("aux", "_aux")]
    [InlineData("NUL.", "_NUL")]
    [InlineData("COM1.log", "_COM1.log")]
    [InlineData("com9", "_com9")]
    [InlineData("LPT1.txt", "_LPT1.txt")]
    [InlineData("lpt9.doc", "_lpt9.doc")]
    [InlineData("CONSOLE.txt", "CONSOLE.txt")]
    [InlineData("COM10.txt", "COM10.txt")]
    [InlineData("icon.png", "icon.png")]
    public void Sanitize_NeutralizesReservedDeviceNames(string input, string expected)
    {
        Assert.Equal(expected, AttachmentFileNameSanitizer.Sanitize(input));
    }

    [Fact]
    public void Sanitize_CapsLengthAndKeepsExtension()
    {
        var result = AttachmentFileNameSanitizer.Sanitize(new string('a', 300) + ".pdf");
        Assert.Equal(AttachmentFileNameSanitizer.MaxLength, result.Length);
        Assert.EndsWith(".pdf", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_CapsLengthWithoutSplittingSurrogatePairs()
    {
        var result = AttachmentFileNameSanitizer.Sanitize(string.Concat(Enumerable.Repeat("\U0001F600", 100)) + ".txt");
        Assert.True(result.Length <= AttachmentFileNameSanitizer.MaxLength);
        Assert.EndsWith(".txt", result, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(result[^5]));
    }

    [Fact]
    public void Sanitize_ResultNeverContainsSeparatorsOrColons()
    {
        string[] hostile = ["a/b\\c:d", "\\\\?\\C:\\x", "..\\..\\..", "x:/y", "\u2215fake\u2044slash.txt"];
        foreach (var name in hostile)
        {
            var result = AttachmentFileNameSanitizer.Sanitize(name);
            Assert.DoesNotContain('/', result);
            Assert.DoesNotContain('\\', result);
            Assert.DoesNotContain(':', result);
            Assert.NotEqual("..", result);
        }
    }

    [Theory]
    [InlineData("Quarterly report", "Quarterly report.eml")]
    [InlineData("Re: Report 1/2", "Re_ Report 1_2.eml")]
    [InlineData("CON", "_CON.eml")]
    [InlineData("  ", "message.eml")]
    [InlineData(null, "message.eml")]
    [InlineData("Invoice \u202Efdp.exe", "Invoice fdp.exe.eml")]
    [InlineData("multi\r\nline\tsubject", "multi line subject.eml")]
    public void SuggestEmlFileName_ProducesSafeName(string? subject, string expected)
    {
        Assert.Equal(expected, AttachmentFileNameSanitizer.SuggestEmlFileName(subject));
    }

    [Fact]
    public void SuggestEmlFileName_LimitsLength()
    {
        var result = AttachmentFileNameSanitizer.SuggestEmlFileName(new string('x', 1000));
        Assert.True(result.Length <= AttachmentFileNameSanitizer.MaxLength);
        Assert.EndsWith(".eml", result, StringComparison.Ordinal);
    }
}

public sealed class AttachmentRiskClassifierTests
{
    [Theory]
    [InlineData("setup.exe")]
    [InlineData("screen.SCR")]
    [InlineData("run.js")]
    [InlineData("macro.vbs")]
    [InlineData("go.bat")]
    [InlineData("go.cmd")]
    [InlineData("script.ps1")]
    [InlineData("installer.msi")]
    [InlineData("shortcut.lnk")]
    [InlineData("app.hta")]
    [InlineData("tool.jar")]
    [InlineData("disk.iso")]
    [InlineData("disk.img")]
    [InlineData("letter.docm")]
    [InlineData("sheet.xlsm")]
    public void DangerousExtensions_AreDetected(string name)
    {
        Assert.True(AttachmentRiskClassifier.HasDangerousExtension(name));
        Assert.True(AttachmentRiskClassifier.IsPotentiallyDangerous(name, name));
    }

    [Theory]
    [InlineData("invoice.pdf.exe")]
    [InlineData("photo.jpg.scr")]
    public void DoubleExtensions_AreDangerous(string name)
    {
        Assert.True(AttachmentRiskClassifier.IsPotentiallyDangerous(name, name));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("photo.jpeg")]
    [InlineData("notes.txt")]
    [InlineData("archive.tar.gz")]
    [InlineData("v1.2.docx")]
    public void OrdinaryFiles_AreNotDangerous(string name)
    {
        Assert.False(AttachmentRiskClassifier.IsPotentiallyDangerous(name, name));
    }

    [Fact]
    public void BidiDisguisedOriginalName_IsDangerous()
    {
        var original = "invoice\u202Efdp.exe";
        Assert.True(AttachmentRiskClassifier.IsPotentiallyDangerous(AttachmentFileNameSanitizer.Sanitize(original), original));
    }
}

public sealed class SafeHeaderFormatterTests
{
    [Fact]
    public void Format_UnfoldsAndEscapesControlAndBidiCharacters()
    {
        var headers = new[]
        {
            new KeyValuePair<string, string>("Subject", "Hello\r\n world"),
            new KeyValuePair<string, string>("X-Evil", "a\u0007b\u202Ec\u0000d"),
            new KeyValuePair<string, string>("X-Injected", "value\r\nFake-Header: yes"),
        };

        var result = SafeHeaderFormatter.Format(headers);
        var lines = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("Subject: Hello world", lines[0]);
        Assert.Equal("X-Evil: a\\u0007b\\u202Ec\\u0000d", lines[1]);
        Assert.StartsWith("X-Injected: value\\u000AFake-Header", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Format_CapsLineLength_AndHeaderCount()
    {
        var headers = Enumerable.Range(0, SafeHeaderFormatter.MaxHeaders + 10)
            .Select(i => new KeyValuePair<string, string>("X-H" + i, new string('v', 5000)))
            .ToList();
        var result = SafeHeaderFormatter.Format(headers);
        var lines = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, line => Assert.True(line.Length <= SafeHeaderFormatter.MaxLineLength));
        Assert.True(result.Length <= SafeHeaderFormatter.MaxTotalLength + 100);
        Assert.Contains("[further headers omitted]", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_HandlesEmptyNamesAndNullValues()
    {
        var result = SafeHeaderFormatter.Format([new KeyValuePair<string, string>("", null!)]);
        Assert.Equal("(empty): \n", result);
    }
}

public sealed class DisplayTextSanitizerTests
{
    [Fact]
    public void CleanMultiline_RemovesBidiInvisibleAndControlCharacters_KeepsTabsAndNewlines()
    {
        var input = "a\u202Ab\u202Ec\u2066d\u2069e\u200Bf\u200Fg\uFEFFh\u0001i\tj\r\nk\rl\u007F";
        Assert.Equal("abcdefghi\tj\nk\nl", DisplayTextSanitizer.CleanMultiline(input));
    }

    [Fact]
    public void CleanSingleLine_CollapsesWhitespace()
    {
        Assert.Equal("a b c", DisplayTextSanitizer.CleanSingleLine("  a\r\n\tb   c  "));
    }

    [Fact]
    public void CleanMultiline_ReportsTruncation_WithoutSplittingSurrogates()
    {
        var result = DisplayTextSanitizer.CleanMultiline("ab\U0001F600cd", 3, out var truncated);
        Assert.True(truncated);
        Assert.Equal("ab", result);
    }

    [Fact]
    public void EscapeInvisible_MakesHiddenCharactersVisible()
    {
        Assert.Equal("a\\u202Eb\\u000Ac", DisplayTextSanitizer.EscapeInvisible("a\u202Eb\nc"));
    }
}
