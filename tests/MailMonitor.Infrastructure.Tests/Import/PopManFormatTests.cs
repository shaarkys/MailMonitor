using System.Text;
using MailMonitor.Core.Import;
using MailMonitor.Infrastructure.Import.PopMan;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>PopMan INI grammar, escaping, number semantics and encodings (popman.md §3.2–§3.4).</summary>
public sealed class PopManFormatTests
{
    [Fact]
    public void Ini_sections_are_case_insensitive_paths_and_first_duplicate_section_wins()
    {
        var notices = new List<ImportNotice>();
        // Interpolated so the significant trailing spaces survive editors that strip trailing whitespace.
        const string TrailingSpaces = "  ";
        var settings = PopManIniParser.Parse(Fixtures.Crlf($$"""
            [Accounts\Acc1]
            Name=First
            [accounts\ACC1]
            Name=Second
            [Settings]
            UpdateInterval=5
            UpdateInterval=7
            ;Comment=not a comment
            # no equals sign here
            =leading equals ignored
              Indented=value with trailing spaces{{TrailingSpaces}}
            [] ignored header
            After=still settings
            """), notices);

        var acc1 = settings.GetKey(@"ACCOUNTS\acc1");
        Assert.NotNull(acc1);
        Assert.Equal("First", new PopManKeyReader(acc1, true).GetString("Name"));
        Assert.Equal(2, settings.GetKey("Accounts")!.Children.Count);

        var reader = new PopManKeyReader(settings.GetKey("Settings"), caseSensitive: true);
        Assert.Equal(7, reader.GetUInt("UpdateInterval"));
        Assert.Equal("not a comment", reader.GetString(";Comment"));
        Assert.Equal("value with trailing spaces  ", reader.GetString("Indented"));
        Assert.Equal("still settings", reader.GetString("After"));
        Assert.DoesNotContain(notices, n => n.Code == ImportNoticeCodes.SourceLineEndingsNotCrlf);
    }

    [Fact]
    public void Ini_with_lf_only_line_endings_is_read_and_flagged()
    {
        var notices = new List<ImportNotice>();
        var settings = PopManIniParser.Parse("[Settings]\nUpdateInterval=3\n", notices);

        Assert.Equal(3, new PopManKeyReader(settings.GetKey("Settings"), true).GetUInt("UpdateInterval"));
        Assert.Contains(notices, n => n.Code == ImportNoticeCodes.SourceLineEndingsNotCrlf);
    }

    [Fact]
    public void Value_names_are_case_sensitive_for_ini_and_mismatches_are_reported()
    {
        var settings = PopManIniParser.Parse("[Settings]\r\nupdateinterval=3\r\n", []);
        var reader = new PopManKeyReader(settings.GetKey("Settings"), caseSensitive: true);

        Assert.Null(reader.GetUInt("UpdateInterval"));
        Assert.Contains("UpdateInterval", reader.CaseMismatches);
    }

    [Theory]
    [InlineData("a§§b", "a§b")]
    [InlineData("line§rbreak§nend", "line\rbreak\nend")]
    [InlineData("keep§x", "keep§x")]
    [InlineData("trailing§", "trailing")]
    [InlineData("§§n", "§n")]
    [InlineData("plain", "plain")]
    public void Section_sign_escapes_follow_popman(string raw, string expected) =>
        Assert.Equal(expected, PopManKeyReader.Unescape(raw));

    [Theory]
    [InlineData("42", 42)]
    [InlineData("  -17xyz", -17)]
    [InlineData("+5", 5)]
    [InlineData("abc", 0)]
    [InlineData("", 0)]
    [InlineData("99999999999999", -1)] // saturates to LONG_MAX, which PopMan maps to -1
    [InlineData("-99999999999999", int.MinValue)]
    public void Signed_numbers_use_strtol_semantics(string text, long expected)
    {
        var settings = PopManIniParser.Parse("[S]\r\nV=" + text + "\r\n", []);
        Assert.Equal(expected, new PopManKeyReader(settings.GetKey("S"), true).GetInt("V"));
    }

    [Theory]
    [InlineData("110", 110)]
    [InlineData("-1", uint.MaxValue)]
    [InlineData("99999999999", uint.MaxValue)]
    [InlineData("x", 0)]
    public void Unsigned_numbers_use_strtoul_semantics(string text, long expected)
    {
        var settings = PopManIniParser.Parse("[S]\r\nV=" + text + "\r\n", []);
        Assert.Equal(expected, new PopManKeyReader(settings.GetKey("S"), true).GetUInt("V"));
    }

    [Fact]
    public void Utf8_bom_is_decoded_as_utf8()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("[Settings]\r\nName=Žluťoučký\r\n")).ToArray();
        var decoded = PopManTextDecoder.DecodeAnsiFile(bytes, codePageOverride: null);

        Assert.Contains("Žluťoučký", decoded.Text, StringComparison.Ordinal);
        Assert.Equal(ImportNoticeCodes.SourceEncodingUtf8, decoded.Notice.Code);
    }

    [Fact]
    public void Valid_utf8_without_bom_is_detected_and_flagged_for_confirmation()
    {
        var decoded = PopManTextDecoder.DecodeAnsiFile(Encoding.UTF8.GetBytes("Name=Müller"), codePageOverride: null);

        Assert.Equal("Name=Müller", decoded.Text);
        Assert.Equal(ImportNoticeCodes.SourceEncodingUtf8Detected, decoded.Notice.Code);
        Assert.Equal(ImportNoticeSeverity.Warning, decoded.Notice.Severity);
    }

    [Fact]
    public void Manual_code_page_override_decodes_legacy_bytes()
    {
        var bytes = Fixtures.Windows1250.GetBytes("Name=Příliš žluťoučký kůň");
        var decoded = PopManTextDecoder.DecodeAnsiFile(bytes, 1250);

        Assert.Equal("Name=Příliš žluťoučký kůň", decoded.Text);
        Assert.Equal("1250", decoded.Notice.Argument);
    }

    [Fact]
    public void Legacy_bytes_without_override_use_an_ansi_code_page()
    {
        // 0xE4 is "ä" in Windows-1252 and invalid as UTF-8; the ANSI code page of the host decides the rest.
        var decoded = PopManTextDecoder.DecodeAnsiFile([(byte)'a', 0xE4], codePageOverride: null);

        Assert.Equal(ImportNoticeCodes.SourceEncodingCodePage, decoded.Notice.Code);
        Assert.Equal(2, decoded.Text.Length);
    }

    [Fact]
    public void Unsupported_code_page_override_is_rejected()
    {
        var exception = Assert.Throws<ImportSourceException>(() => PopManTextDecoder.DecodeAnsiFile([0x41], 65001));
        Assert.Equal(ImportNoticeCodes.SourceEncodingCodePage, exception.Code);
    }

    [Fact]
    public void Rules_file_without_bom_is_latin1_and_with_bom_is_utf8()
    {
        Assert.Equal("é", PopManTextDecoder.DecodeRulesFile([0xE9]));
        Assert.Equal("é", PopManTextDecoder.DecodeRulesFile([0xEF, 0xBB, 0xBF, 0xC3, 0xA9]));
    }

    [Theory]
    [InlineData(@"C:\Tools\PopMan\PopMan.exe -minimize", @"C:\Tools\PopMan")]
    [InlineData(@"C:\Program Files\Pop Man\PopMan.exe -minimize", @"C:\Program Files\Pop Man")]
    [InlineData(@"""C:\Program Files\Pop Man\PopMan.exe"" -minimize", @"C:\Program Files\Pop Man")]
    [InlineData(@"C:\Tools\Other.exe -minimize", null)]
    [InlineData(@"\\server\share\PopMan.exe -minimize", null)]
    [InlineData(@"C:\Tools\..\PopMan.exe", null)]
    [InlineData(@"PopMan.exe -minimize", null)]
    public void Auto_start_command_yields_the_portable_folder(string command, string? expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(expected, PopManImportSource.TryGetPortableFolder(command));
    }

    [Theory]
    [InlineData("Rules.txt", true)]
    [InlineData(@"sub\MyRules.txt", true)]
    [InlineData(@"..\..\Windows\win.ini", false)]
    [InlineData(@"sub\..\..\x.txt", false)]
    [InlineData(@"C:\Windows\win.ini", false)]
    [InlineData(@"\\server\share\rules.txt", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:rules.txt", false)]
    [InlineData("MailCache.dat", false)]
    [InlineData("PopManLogFile.log", false)]
    [InlineData("anything.log", false)]
    [InlineData("BlackList.dat", false)]
    [InlineData("MailCache.dat.", false)]
    [InlineData("MailCache.dat ", false)]
    [InlineData(@"sub.\MailCache.dat", false)]
    [InlineData("PopManLogFile.log. .", false)]
    [InlineData("MAILCA~1.DAT", false)]
    [InlineData(@"sub\\Rules.txt", false)]
    [InlineData("", false)]
    public void Rules_file_name_is_confined_to_the_data_folder(string name, bool accepted)
    {
        var dataFolder = InMemoryImportFileSystem.PathOf("PopMan", "Data");
        var resolved = PopManImportSource.ResolveRulesFile(dataFolder, name);

        Assert.Equal(accepted, resolved is not null);
        if (resolved is not null)
        {
            Assert.StartsWith(dataFolder, resolved, StringComparison.OrdinalIgnoreCase);
        }
    }
}
