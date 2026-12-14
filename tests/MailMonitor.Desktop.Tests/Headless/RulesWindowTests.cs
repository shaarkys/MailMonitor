using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// The rules window and rule-driven display with the real composition (mock provider, SQLite cache): the demo rules
/// annotate the synchronized messages, suppressed messages are not announced, and the opt-in screenshots of the rules
/// window, the paste dialog and the highlighted message list.
/// </summary>
public sealed class RulesWindowTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records the toasts the notification coordinator would show.</summary>
    private sealed class RecordingNotifications : INotificationService
    {
        public ConcurrentQueue<NotificationContent> Shown { get; } = new();

        public bool IsSupported => true;

        public Task ShowAsync(NotificationContent content, CancellationToken cancellationToken)
        {
            Shown.Enqueue(content);
            return Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public async Task A_rule_that_suppresses_notifications_silences_its_account_end_to_end()
    {
        var notifications = new RecordingNotifications();
        AccountId? silenced = null;
        var ruleId = Guid.NewGuid();
        var environment = await DemoEnvironment.CreateAsync(
            seedDemoAccounts: true,
            Ct,
            configureServices: services => services.AddSingleton<INotificationService>(notifications),
            beforeStart: async services =>
            {
                var configuration = services.GetRequiredService<ConfigurationUpdater>();
                var accounts = await services.GetRequiredService<IAccountService>().GetAccountsAsync(Ct);
                silenced = accounts[0].Id;
                await configuration.UpdateGeneralAsync(g => g with { NotifyOnInitialSync = true }, Ct);
                await configuration.UpdateRulesAsync(
                    _ =>
                    [
                        new MailRule
                        {
                            Id = ruleId,
                            Name = "Quiet",

                            // Silencing applies only in active mode (a rule in simulation never changes what is announced).
                            Mode = RuleExecutionMode.Active,
                            AccountScope = [accounts[0].Id],
                            Conditions = new RuleConditionGroup
                            {
                                Conditions = [new RuleCondition { Field = RuleField.SenderAddress, Operator = RuleOperator.Contains, Value = "@" }],
                            },
                            Actions = [new RuleAction { Kind = RuleActionKind.SuppressNotification }],
                        },
                    ],
                    Ct);
            });
        IReadOnlyList<CachedMessage> silencedMessages = [];
        await using (environment)
        {
            // The hosted coordinator's own first cycle may still be running its rules and notifications when the
            // environment's refresh returns (that refresh then finds nothing new); wait, bounded, for both outcomes.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                silencedMessages = await environment.Services.GetRequiredService<IMailboxCache>()
                    .QueryAsync(new MessageQuery { Accounts = [silenced!.Value], UnreadOnly = true }, Ct);
                if (silencedMessages.Count > 0
                    && silencedMessages.All(m => m.Local.MatchedRules.Contains("Quiet"))
                    && !notifications.Shown.IsEmpty)
                {
                    break;
                }

                await Task.Delay(100, Ct);
            }
        }

        // Disposing stopped the hosted services, which waits for in-flight notification work.
        Assert.NotEmpty(silencedMessages);
        Assert.All(silencedMessages, m => Assert.Contains("Quiet", m.Local.MatchedRules));
        Assert.NotEmpty(notifications.Shown); // the other demo accounts still notify
        Assert.DoesNotContain(notifications.Shown, n => n.ActivationArgument == "account:" + silenced);
    }

    [AvaloniaFact]
    public async Task The_demo_rules_highlight_and_categorize_synchronized_messages()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, seedDemoRules: true);
        var cache = environment.Services.GetRequiredService<IMailboxCache>();

        // The hosted sync coordinator starts its own first cycle concurrently with the environment's refresh; the rule
        // processor of that background cycle may still be running when the refresh returns, so wait (bounded) for it.
        IReadOnlyList<CachedMessage> messages = [];
        List<CachedMessage> phishing = [];
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            messages = await cache.QueryAsync(new MessageQuery { Limit = 5000 }, Ct);
            phishing = [.. messages.Where(m => m.Summary.From?.Address?.EndsWith("@example-bank.test", StringComparison.OrdinalIgnoreCase) == true)];
            if ((phishing.Count > 0 && phishing.All(m => m.Local.MatchedRules.Count > 0)) || DateTime.UtcNow > deadline)
            {
                break;
            }

            await Task.Delay(100, Ct);
        }

        Assert.NotEmpty(phishing);
        Assert.All(phishing, m => Assert.Equal("#C62828", m.Local.HighlightColor, ignoreCase: true));
        Assert.All(phishing, m => Assert.Contains(Strings.Demo_Rule_PhishingCategory, m.Local.Categories));

        // The phishing rule only simulates "move to Trash": nothing was moved.
        Assert.All(phishing, m => Assert.NotEqual(Core.Providers.MessageOperationKind.MoveToTrash, m.Local.LastOperationKind));
        Assert.Contains(messages, m => string.Equals(m.Local.HighlightColor, "#2E7D32", StringComparison.OrdinalIgnoreCase));
    }

    [AvaloniaFact]
    public async Task The_rules_window_lists_the_rules_and_asks_before_closing_with_unsaved_edits()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, seedDemoRules: true);
        environment.Dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var viewModel = environment.Services.GetRequiredService<RulesViewModel>();
        await viewModel.LoadAsync(Ct);
        var window = new RulesWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var list = window.FindControl<ListBox>("RuleList")!;
        Assert.Equal(3, list.ItemCount);
        Assert.Same(viewModel.Items[0], list.SelectedItem);

        viewModel.SelectedItem!.Name = "Edited";
        Dispatcher.UIThread.RunJobs();
        window.Close();
        await window.PendingClose;
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsVisible); // Cancel keeps the window open
        await environment.Dialogs.Received(1).AskUnsavedChangesAsync(Strings.Unsaved_Title, Arg.Any<string>());

        viewModel.SelectedItem.RevertEdits();
        window.Close();
        await window.PendingClose;
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsVisible);
    }

    // ----- Screenshots ---------------------------------------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Rules_window_list_and_editor(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, seedDemoRules: true);
        var (viewModel, window) = await OpenRulesAsync(environment);
        try
        {
            await viewModel.SelectRuleAsync(DemoRules.NewslettersId);
            Dispatcher.UIThread.RunJobs();
            ScreenshotTests.Save(window, $"rules-editor-{language}-{theme.ToLowerInvariant()}");

            // The actions card further down.
            window.FindControl<Control>("ActionsCard")?.BringIntoView();
            ScreenshotTests.Save(window, $"rules-editor-actions-{language}-{theme.ToLowerInvariant()}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Rules_window_destructive_authorization(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, seedDemoRules: true);
        var (viewModel, window) = await OpenRulesAsync(environment);
        try
        {
            await viewModel.SelectRuleAsync(DemoRules.PhishingId);
            var editor = viewModel.SelectedItem!;
            editor.IsActiveMode = true;
            editor.Revalidate();
            Dispatcher.UIThread.RunJobs();
            window.FindControl<Control>("AuthorizationPanel")!.BringIntoView();
            ScreenshotTests.Save(window, $"rules-destructive-{language}-{theme.ToLowerInvariant()}");
            editor.RevertEdits();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Rules_window_test_results_and_history(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, seedDemoRules: true);
        var (viewModel, window) = await OpenRulesAsync(environment);
        try
        {
            await viewModel.SelectRuleAsync(DemoRules.PhishingId);
            viewModel.SelectedTabIndex = 1;
            await viewModel.Test.RunCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(viewModel.Test.Results);
            ScreenshotTests.Save(window, $"rules-test-{language}-{theme.ToLowerInvariant()}");

            viewModel.SelectedTabIndex = 2;
            await viewModel.History.LastRefresh;
            Dispatcher.UIThread.RunJobs();
            ScreenshotTests.Save(window, $"rules-history-{language}-{theme.ToLowerInvariant()}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task PopMan_paste_preview(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var accounts = await environment.Services.GetRequiredService<IAccountService>().GetAccountsAsync(Ct);
        var viewModel = new PopManRulePasteViewModel(
            environment.Services.GetRequiredService<IRuleTextConverter>(),
            accounts,
            environment.Services.GetRequiredService<ILogger<RulesViewModel>>())
        {
            Text =
                "define list Shops = {\"obchod.test\", \"shop.example.com\"}\n\n" +
                "From contains any of Shops -> Color(#2E7D32), NotNew\n\n" +
                "Subject contains \"Invoice\" or Subject contains \"Faktura\" -> Color(#F9A825), PrependSubject(\"[Invoice] \")\n\n" +
                "[Name=\"Phishing\"] Subject contains \"Neobvyklé přihlášení\" -> Delete\n\n" +
                "Subject contains \"print me\" -> Print\n",
        };
        await viewModel.ConvertAsync();
        var window = new PopManRulePasteWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"popman-paste-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark", MessageListAccountColorStyle.Stripe)]
    [InlineData("cs", "Light", MessageListAccountColorStyle.Stripe)]
    [InlineData("en", "Dark", MessageListAccountColorStyle.RowTint)]
    [InlineData("cs", "Light", MessageListAccountColorStyle.RowTint)]
    public async Task Main_window_with_rule_highlights(string language, string theme, MessageListAccountColorStyle style)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(
            seedDemoAccounts: true,
            Ct,
            seedDemoRules: true,
            beforeStart: async services =>
            {
                await services.GetRequiredService<ConfigurationUpdater>().UpdateGeneralAsync(g => g with { AccountColorStyle = style }, Ct);

                // Without the large demo account the list interleaves the two smaller ones, which carry the rule examples.
                var accounts = services.GetRequiredService<IAccountService>();
                var large = (await accounts.GetAccountsAsync(Ct)).First(a => a.AccessMode == AccessMode.ReadOnly);
                await accounts.RemoveAsync(large.Id, Ct);
            });
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            var highlighted = viewModel.Messages.Select((row, index) => (row, index)).FirstOrDefault(p => p.row.RuleToolTip is not null);
            Assert.NotNull(highlighted.row);
            grid.SelectedIndex = highlighted.index;
            await ScreenshotTests.WaitForPreviewAsync(viewModel, grid);
            ScreenshotTests.Save(window, $"main-rules-{style.ToString().ToLowerInvariant()}-{language}-{theme.ToLowerInvariant()}-1280x720");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    private static async Task<(RulesViewModel ViewModel, RulesWindow Window)> OpenRulesAsync(DemoEnvironment environment)
    {
        var viewModel = environment.Services.GetRequiredService<RulesViewModel>();
        await viewModel.LoadAsync(Ct);
        var window = new RulesWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (viewModel, window);
    }
}
