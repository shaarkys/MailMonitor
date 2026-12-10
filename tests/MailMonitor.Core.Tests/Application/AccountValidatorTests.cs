using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Tests.Application.Fakes;

namespace MailMonitor.Core.Tests.Application;

public sealed class AccountValidatorTests
{
    [Fact]
    public void ValidAccounts_HaveNoErrors()
    {
        Assert.Empty(AccountValidator.Validate(TestAccounts.Mock()));
        Assert.Empty(AccountValidator.Validate(TestAccounts.Imap()));
        Assert.Empty(AccountValidator.Validate(TestAccounts.Graph()));
        Assert.Empty(AccountValidator.Validate(TestAccounts.Imap() with { Protocol = MailProtocol.Pop3, EmailAddress = null }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyDisplayName_IsInvalid(string name) =>
        AssertInvalid(TestAccounts.Mock() with { DisplayName = name }, "Display name");

    [Fact]
    public void ImapWithoutServer_IsInvalid() =>
        AssertInvalid(TestAccounts.Imap() with { Server = null }, "Server settings");

    [Theory]
    [InlineData("", "must not be empty")]
    [InlineData("imap example.com", "whitespace")]
    [InlineData("imaps://imap.example.com", "scheme")]
    [InlineData("imap.example.com/path", "scheme")]
    public void InvalidHost_IsRejected(string host, string expected) =>
        AssertInvalid(TestAccounts.Imap() with { Server = new ServerEndpoint(host, 993, TransportSecurity.ImplicitTls) }, expected);

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void PortOutOfRange_IsRejected(int port) =>
        AssertInvalid(TestAccounts.Imap() with { Server = new ServerEndpoint("imap.example.com", port, TransportSecurity.ImplicitTls) }, "port");

    [Fact]
    public void UndefinedTransportSecurity_IsRejected() =>
        AssertInvalid(TestAccounts.Imap() with { Server = new ServerEndpoint("imap.example.com", 993, (TransportSecurity)99) }, "Transport security");

    [Theory]
    [InlineData(MailProtocol.MicrosoftGraph, AuthenticationKind.Password)]
    [InlineData(MailProtocol.GmailApi, AuthenticationKind.AppPassword)]
    [InlineData(MailProtocol.GmailApi, AuthenticationKind.None)]
    public void ApiProtocols_RequireOAuth(MailProtocol protocol, AuthenticationKind kind) =>
        AssertInvalid(TestAccounts.Graph() with { Protocol = protocol, Authentication = new AuthenticationSettings { Kind = kind } }, "require OAuth");

    [Fact]
    public void OAuthWithoutSettings_IsRejected() =>
        AssertInvalid(TestAccounts.Graph() with { Authentication = new AuthenticationSettings { Kind = AuthenticationKind.OAuth2 } }, "OAuth settings");

    [Fact]
    public void PasswordForMock_IsRejected() =>
        AssertInvalid(TestAccounts.Mock() with { Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password } }, "only available for IMAP and POP3");

    [Fact]
    public void ImapWithoutAuthentication_IsRejected() =>
        AssertInvalid(TestAccounts.Imap() with { Authentication = new AuthenticationSettings { Kind = AuthenticationKind.None } }, "requires authentication");

    [Fact]
    public void PollIntervalBelowMinimum_IsRejected() =>
        AssertInvalid(TestAccounts.Mock() with { PollInterval = TimeSpan.FromSeconds(59) }, "Poll interval");

    [Fact]
    public void PollIntervalAtMinimum_IsAccepted() =>
        Assert.Empty(AccountValidator.Validate(TestAccounts.Mock() with { PollInterval = AccountSettings.MinimumPollInterval }));

    [Theory]
    [InlineData("no-at-sign")]
    [InlineData("@example.com")]
    [InlineData("user@")]
    [InlineData("a@b@example.com")]
    [InlineData("user name@example.com")]
    public void MalformedEmail_IsRejected(string email) =>
        AssertInvalid(TestAccounts.Mock() with { EmailAddress = email }, "E-mail address");

    [Fact]
    public void MissingEmail_IsAccepted() =>
        Assert.Empty(AccountValidator.Validate(TestAccounts.Mock() with { EmailAddress = null }));

    [Theory]
    [InlineData("red")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    public void InvalidColor_IsRejected(string color) =>
        AssertInvalid(TestAccounts.Mock() with { Color = color }, "Colour");

    [Fact]
    public void MultipleProblems_AreAllReported()
    {
        var account = TestAccounts.Imap() with
        {
            DisplayName = "",
            Server = new ServerEndpoint("", 0, TransportSecurity.ImplicitTls),
            PollInterval = TimeSpan.Zero,
        };

        var ex = Assert.Throws<AccountValidationException>(() => AccountValidator.EnsureValid(account));

        Assert.True(ex.Errors.Count >= 4);
        Assert.Equal(ex.Errors.Count, ex.Codes.Count);
        Assert.Contains(AccountValidationError.DisplayNameRequired, ex.Codes);
        Assert.Contains(AccountValidationError.HostRequired, ex.Codes);
        Assert.Contains(AccountValidationError.PortOutOfRange, ex.Codes);
        Assert.Contains(AccountValidationError.PollIntervalTooShort, ex.Codes);
        Assert.Equal(ex.Codes.Select(AccountValidator.Describe), ex.Errors);
    }

    [Fact]
    public void EveryCode_HasADistinctEnglishDescription()
    {
        var descriptions = Enum.GetValues<AccountValidationError>().Select(AccountValidator.Describe).ToList();

        Assert.Equal(descriptions.Count, descriptions.Distinct(StringComparer.Ordinal).Count());
    }

    private static void AssertInvalid(AccountSettings account, string expectedFragment)
    {
        var errors = AccountValidator.Validate(account);
        Assert.Contains(errors, e => e.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase));
    }
}
