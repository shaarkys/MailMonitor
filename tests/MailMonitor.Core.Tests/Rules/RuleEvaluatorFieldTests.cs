using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleEvaluatorFieldTests
{
    [Theory]
    [InlineData(RuleOperator.Equals, "alice@example.com", true)]
    [InlineData(RuleOperator.Equals, "alice@example", false)]
    [InlineData(RuleOperator.Contains, "@exam", true)]
    [InlineData(RuleOperator.StartsWith, "alice@", true)]
    [InlineData(RuleOperator.StartsWith, "bob", false)]
    [InlineData(RuleOperator.EndsWith, ".com", true)]
    [InlineData(RuleOperator.EndsWith, ".org", false)]
    [InlineData(RuleOperator.Wildcard, "*@example.???", true)]
    [InlineData(RuleOperator.Wildcard, "*@example.??", false)]
    [InlineData(RuleOperator.Regex, @"^alice@.+\.com$", true)]
    [InlineData(RuleOperator.Regex, "^bob", false)]
    public void SenderAddress_SupportsAllTextOperators(RuleOperator op, string value, bool expected) =>
        Assert.Equal(expected, Matches(Condition(RuleField.SenderAddress, op, value)));

    [Fact]
    public void SenderDisplayName_Matches()
    {
        Assert.True(Matches(Condition(RuleField.SenderDisplayName, RuleOperator.Equals, "alice example")));
        Assert.False(Matches(Condition(RuleField.SenderDisplayName, RuleOperator.Equals, "Alice")));
    }

    [Fact]
    public void SenderDisplayName_MissingDisplayNameIsEmptyNotUnknown()
    {
        var context = Context(Message(m => m with { From = new MailAddress(null, "x@example.com") }));
        Assert.True(Matches(Condition(RuleField.SenderDisplayName, RuleOperator.Equals, string.Empty), context));
        Assert.True(Matches(Condition(RuleField.SenderDisplayName, RuleOperator.Contains, "Alice", negate: true), context));
    }

    [Fact]
    public void SenderDomain_UsesDomainPart()
    {
        Assert.True(Matches(Condition(RuleField.SenderDomain, RuleOperator.Equals, "EXAMPLE.COM")));
        Assert.False(Matches(Condition(RuleField.SenderDomain, RuleOperator.Equals, "alice@example.com")));
    }

    [Theory]
    [InlineData(RuleField.SenderAddress)]
    [InlineData(RuleField.SenderDisplayName)]
    [InlineData(RuleField.SenderDomain)]
    public void SenderFields_MissingSenderIsUnknownEvenWhenNegated(RuleField field)
    {
        var context = Context(Message(m => m with { From = null }));
        Assert.False(Matches(Condition(field, RuleOperator.Contains, "x"), context));
        Assert.False(Matches(Condition(field, RuleOperator.Contains, "x", negate: true), context));
    }

    [Fact]
    public void Subject_Matches()
    {
        Assert.True(Matches(SubjectContains("REPORT")));
        Assert.False(Matches(SubjectContains("invoice")));
    }

    [Fact]
    public void Recipient_AnyRecipientMatches()
    {
        Assert.True(Matches(Condition(RuleField.Recipient, RuleOperator.EndsWith, "@fabrikam.net")));
        Assert.True(Matches(Condition(RuleField.Recipient, RuleOperator.StartsWith, "bob@")));
        Assert.False(Matches(Condition(RuleField.Recipient, RuleOperator.Contains, "dave")));
    }

    [Fact]
    public void Recipient_NegatedMeansNoRecipientMatches()
    {
        Assert.False(Matches(Condition(RuleField.Recipient, RuleOperator.StartsWith, "bob@", negate: true)));
        Assert.True(Matches(Condition(RuleField.Recipient, RuleOperator.Contains, "dave", negate: true)));
    }

    [Fact]
    public void Recipient_NoRecipientsIsFalseNotUnknown()
    {
        var context = Context(Message(m => m with { To = [] }));
        Assert.False(Matches(Condition(RuleField.Recipient, RuleOperator.Contains, "a"), context));
        Assert.True(Matches(Condition(RuleField.Recipient, RuleOperator.Contains, "a", negate: true), context));
    }

    [Theory]
    [InlineData(RuleOperator.Equals, "2048", true)]
    [InlineData(RuleOperator.Equals, "2047", false)]
    [InlineData(RuleOperator.GreaterThan, "2047", true)]
    [InlineData(RuleOperator.GreaterThan, "2048", false)]
    [InlineData(RuleOperator.GreaterOrEqual, "2048", true)]
    [InlineData(RuleOperator.LessThan, "2049", true)]
    [InlineData(RuleOperator.LessThan, "2048", false)]
    [InlineData(RuleOperator.LessOrEqual, "2048", true)]
    [InlineData(RuleOperator.LessOrEqual, " 2047 ", false)]
    public void SizeBytes_NumericOperators(RuleOperator op, string value, bool expected) =>
        Assert.Equal(expected, Matches(Condition(RuleField.SizeBytes, op, value)));

    [Fact]
    public void SizeBytes_UnknownSizeNeverMatchesEvenWhenNegated()
    {
        var context = Context(Message(m => m with { SizeBytes = null }));
        Assert.False(Matches(Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, "0"), context));
        Assert.False(Matches(Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, "0", negate: true), context));
    }

    [Theory]
    [InlineData("1e3")]
    [InlineData("1,000")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void NumericValue_NotAnIntegerIsUnknownWithWarning(string value)
    {
        var (matched, warnings) = EvaluateCondition(Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, value));
        Assert.False(matched);
        Assert.Contains(warnings, w => w.Kind == RuleWarningKind.InvalidNumber);

        var (negatedMatched, _) = EvaluateCondition(Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, value, negate: true));
        Assert.False(negatedMatched);
    }

    [Fact]
    public void AgeMinutes_ComputedFromNowAndReceived()
    {
        Assert.True(Matches(Condition(RuleField.AgeMinutes, RuleOperator.Equals, "90")));
        Assert.True(Matches(Condition(RuleField.AgeMinutes, RuleOperator.GreaterThan, "60")));
        Assert.False(Matches(Condition(RuleField.AgeMinutes, RuleOperator.GreaterThan, "90")));
    }

    [Fact]
    public void AgeMinutes_FloorsPartialMinutes()
    {
        var context = Context(Message(m => m with { ReceivedUtc = Now.AddSeconds(-119) }));
        Assert.True(Matches(Condition(RuleField.AgeMinutes, RuleOperator.Equals, "1"), context));
    }

    [Fact]
    public void AgeMinutes_UnsetReceiveTimeIsUnknown()
    {
        var context = Context(Message(m => m with { ReceivedUtc = default }));
        Assert.False(Matches(Condition(RuleField.AgeMinutes, RuleOperator.GreaterThan, "0"), context));
        Assert.False(Matches(Condition(RuleField.AgeMinutes, RuleOperator.GreaterThan, "0", negate: true), context));
    }

    [Fact]
    public void Header_MatchesAnyValueCaseInsensitiveName()
    {
        Assert.True(Matches(Condition(RuleField.Header, RuleOperator.Equals, "no", headerName: "x-spam-flag")));
        Assert.True(Matches(Condition(RuleField.Header, RuleOperator.Contains, "b.example", headerName: "Received")));
        Assert.False(Matches(Condition(RuleField.Header, RuleOperator.Contains, "c.example", headerName: "Received")));
    }

    [Fact]
    public void Header_CaseSensitiveDictionaryStillMatchesNameCaseInsensitively()
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["List-Id"] = ["news.example"] };
        var context = Context(Message(m => m with { Headers = headers }));
        Assert.True(Matches(Condition(RuleField.Header, RuleOperator.Equals, "news.example", headerName: "LIST-ID"), context));
    }

    [Fact]
    public void Header_MissingHeaderIsUnknown()
    {
        Assert.False(Matches(Condition(RuleField.Header, RuleOperator.Contains, "x", headerName: "List-Id")));
        Assert.False(Matches(Condition(RuleField.Header, RuleOperator.Contains, "x", negate: true, headerName: "List-Id")));
    }

    [Fact]
    public void Header_MissingHeaderNameIsUnknownWithWarning()
    {
        var (matched, warnings) = EvaluateCondition(Condition(RuleField.Header, RuleOperator.Contains, "x", negate: true));
        Assert.False(matched);
        Assert.Contains(warnings, w => w.Kind == RuleWarningKind.MissingHeaderName);
    }

    [Fact]
    public void Body_NotRetrievedIsUnknown()
    {
        Assert.False(Matches(Condition(RuleField.Body, RuleOperator.Contains, "secret")));
        Assert.False(Matches(Condition(RuleField.Body, RuleOperator.Contains, "secret", negate: true)));
    }

    [Fact]
    public void Body_MatchesWhenRetrieved()
    {
        var context = Context(body: "Hello\nPlease find the invoice attached.");
        Assert.True(Matches(Condition(RuleField.Body, RuleOperator.Contains, "INVOICE"), context));
        Assert.True(Matches(Condition(RuleField.Body, RuleOperator.Wildcard, "hello*attached."), context));
        Assert.False(Matches(Condition(RuleField.Body, RuleOperator.Contains, "refund"), context));
    }

    [Theory]
    [InlineData(RuleField.HasAttachments, RuleOperator.IsTrue, true)]
    [InlineData(RuleField.HasAttachments, RuleOperator.IsFalse, false)]
    [InlineData(RuleField.IsRead, RuleOperator.IsTrue, false)]
    [InlineData(RuleField.IsRead, RuleOperator.IsFalse, true)]
    public void BooleanFields(RuleField field, RuleOperator op, bool expected) =>
        Assert.Equal(expected, Matches(Condition(field, op)));

    [Theory]
    [InlineData(RuleField.HasAttachments)]
    [InlineData(RuleField.IsRead)]
    public void BooleanFields_NullIsUnknownForBothOperatorsAndNegation(RuleField field)
    {
        var context = Context(Message(m => m with { HasAttachments = null, IsRead = null }));
        Assert.False(Matches(Condition(field, RuleOperator.IsTrue), context));
        Assert.False(Matches(Condition(field, RuleOperator.IsFalse), context));
        Assert.False(Matches(Condition(field, RuleOperator.IsTrue, negate: true), context));
        Assert.False(Matches(Condition(field, RuleOperator.IsFalse, negate: true), context));
    }

    [Fact]
    public void Account_MatchesIdOrDisplayName()
    {
        Assert.True(Matches(Condition(RuleField.Account, RuleOperator.Equals, Account.ToString())));
        Assert.False(Matches(Condition(RuleField.Account, RuleOperator.Equals, "Work")));
        Assert.True(Matches(Condition(RuleField.Account, RuleOperator.Equals, "work"), Context(accountName: "Work")));
    }

    [Fact]
    public void Folder_MatchesAnyFolderAndEmptyIsUnknown()
    {
        var labelled = Context(Message(m => m with { FolderIds = ["Label_1", "INBOX"] }));
        Assert.True(Matches(Condition(RuleField.Folder, RuleOperator.Equals, "inbox"), labelled));
        Assert.False(Matches(Condition(RuleField.Folder, RuleOperator.Equals, "Trash"), labelled));

        var noFolders = Context(Message(m => m with { FolderIds = [] }));
        Assert.False(Matches(Condition(RuleField.Folder, RuleOperator.Equals, "Trash"), noFolders));
        Assert.False(Matches(Condition(RuleField.Folder, RuleOperator.Equals, "Trash", negate: true), noFolders));
    }

    [Theory]
    [InlineData(RuleField.Subject, RuleOperator.GreaterThan)]
    [InlineData(RuleField.Subject, RuleOperator.IsTrue)]
    [InlineData(RuleField.SizeBytes, RuleOperator.Contains)]
    [InlineData(RuleField.SizeBytes, RuleOperator.Regex)]
    [InlineData(RuleField.IsRead, RuleOperator.Equals)]
    [InlineData((RuleField)99, RuleOperator.Equals)]
    [InlineData(RuleField.Subject, (RuleOperator)99)]
    public void OperatorFieldMismatch_IsUnknownWithWarning(RuleField field, RuleOperator op)
    {
        var (matched, warnings) = EvaluateCondition(Condition(field, op, "1", negate: true));
        Assert.False(matched);
        Assert.Contains(warnings, w => w.Kind == RuleWarningKind.OperatorNotSupported);
    }
}
