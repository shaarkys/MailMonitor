using MailMonitor.Core.AccountSetup;

namespace MailMonitor.Infrastructure.Tests.AccountDiscovery;

public sealed class EmailAddressNormalizerTests
{
    [Theory]
    [InlineData("user@example.com", "user", "example.com")]
    [InlineData("  User.Name+tag@EXAMPLE.Com  ", "User.Name+tag", "example.com")]
    [InlineData("user@example.com.", "user", "example.com")]
    [InlineData("jan@bücher.example", "jan", "xn--bcher-kva.example")]
    [InlineData("jan@PŘÍKLAD.example", "jan", "xn--pklad-zsa96e.example")]
    [InlineData("jiří@example.org", "jiří", "example.org")]
    public void Normalizes_valid_addresses(string input, string local, string domain)
    {
        Assert.True(EmailAddressNormalizer.TryNormalize(input, out var address));
        Assert.Equal(local, address.LocalPart);
        Assert.Equal(domain, address.Domain);
        Assert.Equal(local + "@" + domain, address.Address);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no-at-sign")]
    [InlineData("@example.com")]
    [InlineData("user@")]
    [InlineData("user@localhost")]
    [InlineData("user@[192.0.2.1]")]
    [InlineData("user@192.0.2.1")]
    [InlineData("user@10.0.0")]
    [InlineData("user@[::1]")]
    [InlineData("us er@example.com")]
    [InlineData("\"quoted\"@example.com")]
    [InlineData("a..b@example.com")]
    [InlineData(".a@example.com")]
    [InlineData("user@exa_mple.com")]
    [InlineData("user@-example.com")]
    [InlineData("user@example..com")]
    [InlineData("user@example.com:993")]
    [InlineData("user@example.com/path")]
    [InlineData("user\n@example.com")]
    [InlineData("a@b@example.com")]
    public void Rejects_malformed_addresses(string? input)
    {
        Assert.False(EmailAddressNormalizer.TryNormalize(input, out var address));
        Assert.Null(address);
    }

    [Fact]
    public void Rejects_overlong_parts()
    {
        Assert.False(EmailAddressNormalizer.TryNormalize(new string('a', 65) + "@example.com", out _));
        Assert.False(EmailAddressNormalizer.TryNormalize("a@" + new string('b', 64) + ".example", out _));
        Assert.False(EmailAddressNormalizer.TryNormalize("a@" + string.Join('.', Enumerable.Repeat(new string('c', 60), 5)), out _));
    }

    [Theory]
    [InlineData("imap.example.com", true)]
    [InlineData("IMAP.Example.COM.", true)]
    [InlineData("192.0.2.10", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("user@imap.example.com", false)]
    [InlineData("imap.example.com:993", false)]
    [InlineData("example", false)]
    [InlineData("%EMAILDOMAIN%", false)]
    public void Validates_host_names(string host, bool valid)
    {
        Assert.Equal(valid, EmailAddressNormalizer.TryNormalizeHostName(host, out _));
    }
}
