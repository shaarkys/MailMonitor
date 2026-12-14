using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.Import.PopMan;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>"Paste PopMan rules…": conversion preview, notices for unsupported parts, safe defaults.</summary>
public sealed class PopManRulePasteTests
{
    private const string PastedRules =
        "define list Shops = {\"obchod.test\", \"shop.example.com\"}\r\n" +
        "\r\n" +
        "From contains any of Shops -> Color(#2E7D32), NotNew\r\n" +
        "\r\n" +
        "Subject contains \"Invoice\" -> Color(#F9A825), PrependSubject(\"[Invoice] \")\r\n" +
        "\r\n" +
        "Subject contains \"Neobvyklé přihlášení\" -> Delete\r\n" +
        "\r\n" +
        "Subject contains \"print me\" -> Print\r\n";

    private static readonly AccountSettings Account = MainViewModelFixture.Account("Personal");

    private static PopManRulePasteViewModel Create() =>
        new(new PopManRuleTextConverter(), [Account], NullLogger.Instance);

    [Fact]
    public async Task Pasted_rules_are_previewed_with_their_actions_and_unsupported_parts()
    {
        var vm = Create();
        Assert.False(vm.ConvertCommand.CanExecute(null));
        vm.Text = PastedRules;
        Assert.True(vm.ConvertCommand.CanExecute(null));

        await vm.ConvertAsync();

        Assert.False(vm.IsError);
        Assert.True(vm.Items.Count >= 3);
        Assert.All(vm.Items, i => Assert.Equal(RuleExecutionMode.Simulation, i.Rule.Mode));
        Assert.All(vm.Items, i => Assert.False(i.Rule.DestructiveActionsAuthorized));
        Assert.Contains(vm.Items, i => i.Rule.Actions.Any(a => a.Kind == RuleActionKind.SuppressNotification));
        Assert.Contains(vm.Items, i => i.Rule.Actions.Any(a => a.Kind == RuleActionKind.AssignCategory));
        var delete = vm.Items.Single(i => i.IsDestructive);
        Assert.Contains(Strings.RuleAction_MoveToTrash, delete.ActionsText, StringComparison.Ordinal);
        Assert.True(vm.Items.All(i => i.HasLine));

        // "Print" (external program) is never imported: it is listed, either as an unsupported rule or as a rule notice.
        Assert.True(vm.HasUnsupported || vm.Items.Any(i => i.HasNotices));
        Assert.StartsWith(UiCulture.Format(Strings.PopManPaste_Summary, vm.Items.Count, vm.Unsupported.Count), vm.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_selected_rules_are_returned_on_add()
    {
        var vm = Create();
        vm.Text = PastedRules;
        await vm.ConvertAsync();
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        foreach (var item in vm.Items)
        {
            item.IsSelected = false;
        }

        Assert.False(vm.AddCommand.CanExecute(null));
        vm.Items[0].IsSelected = true;
        Assert.True(vm.AddCommand.CanExecute(null));

        vm.AddCommand.Execute(null);

        Assert.Equal(1, closed);
        Assert.Same(vm.Items[0].Rule, Assert.Single(vm.Result));
    }

    [Fact]
    public async Task Text_without_rules_says_so()
    {
        var vm = Create();
        vm.Text = "this is not a rule";
        await vm.ConvertAsync();

        Assert.Empty(vm.Items);
        Assert.True(vm.IsError);
        Assert.Equal(Strings.PopManPaste_NoRules, vm.SummaryText);
        Assert.False(vm.AddCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failing_converter_is_reported_without_details()
    {
        var converter = Substitute.For<IRuleTextConverter>();
        converter.ConvertPopManRules(default!, default!).ReturnsForAnyArgs(_ => throw new FormatException("secret text"));
        var vm = new PopManRulePasteViewModel(converter, [Account], NullLogger.Instance) { Text = "x" };

        await vm.ConvertAsync();

        Assert.True(vm.IsError);
        Assert.Equal(Strings.PopManPaste_Failed, vm.SummaryText);
    }

    [Fact]
    public async Task Too_long_text_is_refused_before_parsing()
    {
        var converter = Substitute.For<IRuleTextConverter>();
        var vm = new PopManRulePasteViewModel(converter, [Account], NullLogger.Instance) { Text = new string('a', PopManRulePasteViewModel.MaxTextLength + 1) };

        await vm.ConvertAsync();

        Assert.Equal(Strings.PopManPaste_TooLong, vm.SummaryText);
        converter.DidNotReceiveWithAnyArgs().ConvertPopManRules(default!, default!);
    }

    [Fact]
    public async Task Unnamed_rules_get_a_localized_name_and_named_rules_keep_theirs()
    {
        var vm = Create();
        vm.Text = "Subject contains \"a\" -> Color(#2E7D32)\n\n[Name=\"Rule #7 custom\"] Subject contains \"b\" -> NotNew\n";

        await vm.ConvertAsync();

        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(UiCulture.Format(Strings.PopManPaste_DefaultRuleName, "1"), vm.Items[0].Rule.Name);
        Assert.Equal(vm.Items[0].Rule.Name, vm.Items[0].Name);
        Assert.Equal("Rule #7 custom", vm.Items[1].Rule.Name);
    }

    [Theory]
    [InlineData("Rule #12", true)]
    [InlineData("Rule #", false)]
    [InlineData("Rule #1a", false)]
    [InlineData("My rule", false)]
    [InlineData(null, false)]
    public void Only_the_mapper_fallback_name_is_localized(string? name, bool localized)
    {
        Assert.Equal(localized, PastedRuleItemViewModel.LocalizeDefaultName(name) is not null);
    }
}
