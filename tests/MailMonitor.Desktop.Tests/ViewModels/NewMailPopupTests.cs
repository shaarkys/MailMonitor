using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Content, display time and commands of the desktop new-mail popup.</summary>
public sealed class NewMailPopupTests : IDisposable
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private readonly INewMailPopupActions _actions = Substitute.For<INewMailPopupActions>();
    private readonly NewMailPopupViewModel _popup;
    private int _closed;

    public void Dispose() => _popup.Dispose();

    public NewMailPopupTests()
    {
        _popup = new NewMailPopupViewModel(new ImmediateDispatcher(), _time, _actions);
        _popup.Closed += (_, _) => _closed++;
    }

    [Fact]
    public void Shows_the_newest_five_messages_of_all_accounts_and_the_rest_as_a_count()
    {
        var home = AccountId.New();
        var work = AccountId.New();

        _popup.Show(News(home, "Home", count: 30, listed: 4), 10);
        _popup.Show(News(work, "Work", count: 3, listed: 3, start: Now.AddSeconds(-30)), 10);

        Assert.True(_popup.IsOpen);
        Assert.Equal(UiCulture.FormatCount("Popup_Title", 33), _popup.Title);
        Assert.Equal(["Home", "Work", "Home", "Work", "Home"], _popup.Rows.Select(r => r.AccountName));
        Assert.Equal(UiCulture.FormatCount("Notification_More", 28), _popup.MoreText);
    }

    [Fact]
    public void Hidden_details_show_only_accounts_and_counts_for_the_whole_popup()
    {
        _popup.Show(News(AccountId.New(), "Home", count: 1, listed: 1), 10);
        Assert.True(_popup.ShowsDetails);

        _popup.Show(News(AccountId.New(), "Work", count: 7, listed: 0, hidden: true), 10);

        Assert.False(_popup.ShowsDetails);
        Assert.Equal(["Home", "Work"], _popup.Rows.Select(r => r.Heading));
        Assert.All(_popup.Rows, r => Assert.Null(r.Key));
        Assert.DoesNotContain(_popup.Rows, r => r.AccessibleName.Contains("Sender", StringComparison.Ordinal) || r.AccessibleName.Contains("Subject", StringComparison.Ordinal));
        Assert.False(_popup.HasMore);
    }

    [Fact]
    public void Untrusted_texts_are_single_line_and_neutralized()
    {
        var account = AccountId.New();
        _popup.Show(
            new NewMailDetails(
                account,
                "Ho\u202Eme",
                "not a colour",
                2,
                [
                    new NewMailMessage(new MessageKey(account, "1"), "Bank\u202Egro.live\r\n", "Line one\r\nLine\u0007 two\u200B \u2066x\u2069" + new string('y', 500), Now),
                    new NewMailMessage(new MessageKey(account, "2"), " ", "\u200B\r\n", Now.AddMinutes(-1)),
                ],
                DetailsHidden: false),
            10);

        var first = _popup.Rows[0];
        Assert.Equal("Bankgro.live", first.Heading);
        Assert.Equal("Home", first.AccountName);
        Assert.StartsWith("Line one Line two xyyy", first.Text, StringComparison.Ordinal);
        Assert.True(first.Text.Length <= 201);
        Assert.Equal(Strings.Common_UnknownSender, _popup.Rows[1].Heading);
        Assert.Equal(Strings.Common_NoSubject, _popup.Rows[1].Text);
    }

    [Fact]
    public void Closes_after_the_display_time_and_an_update_starts_it_again()
    {
        _popup.Show(News(AccountId.New(), "Home"), 10);
        _time.Advance(TimeSpan.FromSeconds(9));
        _popup.Show(News(AccountId.New(), "Work"), 10);
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.True(_popup.IsOpen);

        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.False(_popup.IsOpen);
        Assert.Equal(1, _closed);

        // The next popup starts empty.
        _popup.Show(News(AccountId.New(), "Later"), 10);
        Assert.Single(_popup.Rows);
    }

    [Fact]
    public void The_pointer_pauses_the_display_time()
    {
        _popup.Show(News(AccountId.New(), "Home"), 5);
        _popup.SetPointerOver(true);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(_popup.IsOpen);

        _popup.SetPointerOver(false);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.True(_popup.IsOpen);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(_popup.IsOpen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Until_closed_never_closes_by_itself(int seconds)
    {
        _popup.Show(News(AccountId.New(), "Home"), seconds);
        _time.Advance(TimeSpan.FromDays(1));
        Assert.True(_popup.IsOpen);

        _popup.CloseCommand.Execute(null);
        Assert.False(_popup.IsOpen);
    }

    [Fact]
    public async Task Opening_a_message_removes_it_and_the_last_one_closes_the_popup()
    {
        _popup.Show(News(AccountId.New(), "Home", count: 2, listed: 2), 10);
        var (first, second) = (_popup.Rows[0], _popup.Rows[1]);

        await _popup.OpenRowCommand.ExecuteAsync(first);
        await _actions.Received(1).OpenMessageAsync(first.Key!.Value);
        Assert.Equal([second.Key], _popup.Rows.Select(r => r.Key));
        Assert.Equal(UiCulture.FormatCount("Popup_Title", 1), _popup.Title);

        await _popup.OpenRowCommand.ExecuteAsync(second);
        await _actions.Received(1).OpenMessageAsync(second.Key!.Value);
        Assert.False(_popup.IsOpen);
    }

    [Fact]
    public void A_removed_account_disappears_and_the_last_one_closes_the_popup()
    {
        var (home, work) = (AccountId.New(), AccountId.New());
        _popup.Show(News(home, "Home", count: 2, listed: 2), 0);
        _popup.Show(News(work, "Work", count: 7, listed: 0, hidden: true), 0);

        _popup.RemoveAccount(AccountId.New());
        Assert.Equal(UiCulture.FormatCount("Popup_Title", 9), _popup.Title);

        _popup.RemoveAccount(work);
        Assert.True(_popup.ShowsDetails);
        Assert.Equal(["Home", "Home"], _popup.Rows.Select(r => r.AccountName));
        Assert.Equal(UiCulture.FormatCount("Popup_Title", 2), _popup.Title);

        _popup.RemoveAccount(home);
        Assert.False(_popup.IsOpen);
        Assert.Empty(_popup.Rows);
        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task Title_and_mark_all_seen_run_the_action_and_close()
    {
        _popup.Show(News(AccountId.New(), "Home"), 10);
        _popup.OpenMainWindowCommand.Execute(null);
        _actions.Received(1).OpenMainWindow();
        Assert.False(_popup.IsOpen);

        _popup.Show(News(AccountId.New(), "Home"), 10);
        await _popup.MarkAllSeenCommand.ExecuteAsync(null);
        await _actions.Received(1).MarkAllSeenAsync();
        Assert.False(_popup.IsOpen);
    }

    [Fact]
    public async Task A_test_popup_changes_nothing_and_never_mixes_with_real_mail()
    {
        _popup.Show(News(AccountId.New(), "Sample"), 10, isTest: true);
        await _popup.MarkAllSeenCommand.ExecuteAsync(null);
        Assert.False(_popup.IsOpen);
        _popup.Show(News(AccountId.New(), "Sample"), 10, isTest: true);
        await _popup.OpenRowCommand.ExecuteAsync(_popup.Rows[0]);
        Assert.False(_popup.IsOpen);
        Assert.Empty(_actions.ReceivedCalls());

        _popup.Show(News(AccountId.New(), "Sample"), 10, isTest: true);
        _popup.Show(News(AccountId.New(), "Real"), 10);
        Assert.Equal("Real", Assert.Single(_popup.Rows).AccountName);
    }

    [Theory]
    [InlineData(1, "1 nová zpráva")]
    [InlineData(3, "3 nové zprávy")]
    [InlineData(5, "5 nových zpráv")]
    public void Czech_title_uses_the_right_plural(int count, string expected)
    {
        var previous = Strings.Culture;
        Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("cs");
        try
        {
            _popup.Show(News(AccountId.New(), "Domů", count), 10);
            Assert.Equal(expected, _popup.Title);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public async Task The_main_window_opens_a_message_that_is_not_listed()
    {
        var account = MainViewModelFixture.Account("Home");
        var fixture = new MainViewModelFixture(account);
        fixture.ConfigurationStore.Current = new AppConfiguration
        {
            General = new GeneralSettings { MessageOpenMode = MessageOpenMode.PreviewPaneOnly },
        };
        using var main = fixture.Create();
        await main.InitializeAsync(TestContext.Current.CancellationToken);
        var message = fixture.AddMessage(account, "Just arrived", isNew: true); // the list was not reloaded yet
        fixture.Cache.GetAsync(message.Summary.Key, Arg.Any<CancellationToken>()).Returns(message);

        Assert.True(await main.OpenMessageByKeyAsync(message.Summary.Key, TestContext.Current.CancellationToken));
        fixture.Navigator.Received(1).ShowMessageWindow(Arg.Is<MessageWindowViewModel>(w => w.Title == "Just arrived"), true);

        Assert.False(await main.OpenMessageByKeyAsync(new MessageKey(account.Id, "gone"), TestContext.Current.CancellationToken));
    }

    internal static NewMailDetails News(AccountId id, string name, int count = 1, int listed = 1, bool hidden = false, DateTimeOffset? start = null, string color = "#1565C0") => new(
        id,
        name,
        color,
        count,
        [.. Enumerable.Range(0, listed).Select(i => new NewMailMessage(new MessageKey(id, "m" + i), "Sender " + i, "Subject " + i, (start ?? Now).AddMinutes(-i)))],
        hidden);
}
