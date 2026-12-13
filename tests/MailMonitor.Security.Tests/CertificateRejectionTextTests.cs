using MailMonitor.Security.Text;

namespace MailMonitor.Security.Tests;

public sealed class CertificateRejectionTextTests
{
    private static readonly byte[] RealHash = [.. Enumerable.Range(0, 32).Select(i => (byte)(0x12 + i))];
    private static readonly DateTimeOffset From = new(2026, 3, 1, 8, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2026, 9, 1, 8, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Round_trips_all_fields()
    {
        var text = CertificateRejectionText.Format("RemoteCertificateChainErrors: UntrustedRoot", RealHash, From, To, "CN=Some CA", "CN=mail.example.com");

        Assert.True(CertificateRejectionText.TryParse(text, out var parsed));
        Assert.Equal("RemoteCertificateChainErrors: UntrustedRoot", parsed!.Reason);
        Assert.Equal(CertificateRejectionText.FormatFingerprint(RealHash), parsed.Fingerprint);
        Assert.Equal("2026-03-01 08:30:00Z", parsed.ValidFrom);
        Assert.Equal("2026-09-01 08:30:00Z", parsed.ValidTo);
        Assert.Equal("CN=Some CA", parsed.Issuer);
        Assert.Equal("CN=mail.example.com", parsed.Subject);
    }

    [Fact]
    public void A_subject_that_imitates_the_separators_cannot_replace_issuer_validity_or_fingerprint()
    {
        const string fake = "AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA";
        var spoof = "CN=imap.example.com; Issuer: CN=Public CA; Valid from 2020-01-01 00:00:00Z to 2030-01-01 00:00:00Z; SHA-256: " + fake;
        var text = CertificateRejectionText.Format("RemoteCertificateChainErrors", RealHash, From, To, spoof, spoof);

        Assert.True(CertificateRejectionText.TryParse(text, out var parsed));
        Assert.Equal(CertificateRejectionText.FormatFingerprint(RealHash), parsed!.Fingerprint);
        Assert.Equal("2026-03-01 08:30:00Z", parsed.ValidFrom);
        Assert.Equal("2026-09-01 08:30:00Z", parsed.ValidTo);
        Assert.StartsWith("CN=imap.example.com\\u003B Issuer: CN=Public CA", parsed.Issuer, StringComparison.Ordinal);
        Assert.Equal(parsed.Issuer, parsed.Subject);
        Assert.DoesNotContain(';', parsed.Subject);
    }

    [Fact]
    public void A_reason_cannot_close_the_parenthesis_early()
    {
        var text = CertificateRejectionText.Format("x). SHA-256: 00", RealHash, From, To, "CN=a", "CN=b");

        Assert.True(CertificateRejectionText.TryParse(text, out var parsed));
        Assert.Equal(CertificateRejectionText.FormatFingerprint(RealHash), parsed!.Fingerprint);
    }

    [Fact]
    public void Control_and_bidi_characters_in_names_are_escaped()
    {
        var text = CertificateRejectionText.Format("r", RealHash, From, To, "CN=a‮b", "CN=c\r\nd");

        Assert.True(CertificateRejectionText.TryParse(text, out var parsed));
        Assert.Equal("CN=a\\u202Eb", parsed!.Issuer);
        Assert.Equal("CN=c\\u000D\\u000Ad", parsed.Subject);
    }

    [Theory]
    [InlineData(0)] // cut right after the validity
    [InlineData(4)] // cut inside "; Issuer: "
    [InlineData(40)] // cut inside the issuer name
    [InlineData(117)] // cut inside "; Subject: "
    [InlineData(150)] // cut inside the subject name
    public void A_truncated_copy_still_yields_the_fingerprint_and_validity(int namesKept)
    {
        var text = CertificateRejectionText.Format("RemoteCertificateChainErrors", RealHash, From, To, "CN=" + new string('i', 100), "CN=" + new string('s', 100));
        var fixedPart = text.IndexOf("; Issuer: ", StringComparison.Ordinal);
        var truncated = text[..Math.Min(text.Length, fixedPart + namesKept)] + "…";

        Assert.True(CertificateRejectionText.TryParse(truncated, out var parsed), truncated);
        Assert.Equal(CertificateRejectionText.FormatFingerprint(RealHash), parsed!.Fingerprint);
        Assert.Equal("2026-09-01 08:30:00Z", parsed.ValidTo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("The server does not offer STARTTLS.")]
    [InlineData("The server certificate was rejected (x). Subject: CN=a; Issuer: CN=b; Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z; SHA-256: AB:CD")]
    [InlineData("prefix The server certificate was rejected (x). SHA-256: AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA; Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z")]
    [InlineData("The server certificate was rejected (x). SHA-256: AA:AA; Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z")]
    public void Other_or_malformed_text_is_not_parsed(string? text)
    {
        Assert.False(CertificateRejectionText.TryParse(text, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void Oversized_text_and_wrong_hash_length_are_rejected()
    {
        Assert.False(CertificateRejectionText.TryParse(new string('a', 5000), out _));
        Assert.Throws<ArgumentException>(() => CertificateRejectionText.Format("r", new byte[20], From, To, "a", "b"));
    }
}
