using System.Globalization;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Tests.Platform;

/// <summary>The tray badge number for each count mode and the tray tooltip.</summary>
public sealed class TrayIndicatorTests
{
    [Theory]
    [InlineData(TrayCountMode.None, 3, 7, 0, "None")]
    [InlineData(TrayCountMode.New, 3, 7, 3, "New")]
    [InlineData(TrayCountMode.New, 0, 7, 0, "None")]
    [InlineData(TrayCountMode.Unread, 3, 7, 7, "Unread")]
    [InlineData(TrayCountMode.Unread, 3, 0, 0, "None")]
    [InlineData(TrayCountMode.NewAndUnread, 3, 7, 3, "New")]
    [InlineData(TrayCountMode.NewAndUnread, 0, 7, 7, "Unread")]
    [InlineData(TrayCountMode.NewAndUnread, 0, 0, 0, "None")]
    [InlineData((TrayCountMode)42, 3, 7, 0, "None")]
    public void Badge_follows_the_count_mode(TrayCountMode mode, int totalNew, int totalUnread, int expectedCount, string expectedKindName)
    {
        var expectedKind = Enum.Parse<TrayBadgeKind>(expectedKindName);
        var badge = TrayIndicator.Badge(mode, totalNew, totalUnread);

        Assert.Equal(expectedKind != TrayBadgeKind.None, badge.IsVisible);
        if (badge.IsVisible)
        {
            Assert.Equal(expectedCount, badge.Count);
            Assert.Equal(expectedKind, badge.Kind);
        }
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    [InlineData(12345, "99+")]
    public void Badge_text_is_capped(int count, string expected) =>
        Assert.Equal(expected, new TrayBadge(count, TrayBadgeKind.New).Text);

    [Theory]
    [InlineData(16, 7, "7")]
    [InlineData(16, 9, "9")]
    [InlineData(16, 42, "9+")]
    [InlineData(20, 150, "9+")]
    [InlineData(24, 42, "42")]
    [InlineData(32, 150, "99+")]
    public void Small_icon_images_show_at_most_one_digit(int pixelSize, int count, string expected) =>
        Assert.Equal(expected, new TrayBadge(count, TrayBadgeKind.Unread).TextFor(pixelSize));

    [Fact]
    public void Invisible_badge_has_no_text()
    {
        Assert.Equal(string.Empty, TrayBadge.None.Text);
        Assert.Equal(string.Empty, new TrayBadge(0, TrayBadgeKind.Unread).Text);
        Assert.Equal(string.Empty, TrayBadge.None.TextFor(16));
    }

    [Fact]
    public void Tooltip_lists_totals_and_accounts_with_mail()
    {
        using var _ = new CultureScope("en");

        var text = TrayIndicator.ToolTip(
            "MailMonitor",
            2,
            5,
            [new AccountMailCount("Work", 2, 3), new AccountMailCount("Empty", 0, 0), new AccountMailCount("Home", 0, 2)],
            paused: false);

        Assert.Equal(
            string.Join(Environment.NewLine, "MailMonitor: 2 new, 5 unread", "Work: 2 new / 3 unread", "Home: 2 unread"),
            text);
    }

    [Fact]
    public void Accounts_with_new_mail_are_listed_first_when_the_space_is_short()
    {
        using var _ = new CultureScope("en");
        var accounts = new List<AccountMailCount>
        {
            new("Personal mailbox", 0, 11),
            new("Work mailbox", 0, 18),
            new("Shared archive mailbox", 0, 4),
            new("Large", 2, 170),
        };

        var text = TrayIndicator.ToolTip("MailMonitor", 2, 203, accounts, paused: true);

        var lines = text.Split(Environment.NewLine);
        Assert.Equal("Large: 2 new / 170 unread", lines[1]);
        Assert.True(text.Length <= TrayIndicator.MaxToolTipLength);
    }

    [Fact]
    public void Tooltip_says_paused()
    {
        using var _ = new CultureScope("en");

        var text = TrayIndicator.ToolTip("MailMonitor", 0, 0, [], paused: true);

        Assert.Equal("MailMonitor: 0 new, 0 unread – " + Strings.Status_Paused, text);
    }

    [Theory]
    [InlineData(1, "1 nová", "1 nepřečtená")]
    [InlineData(3, "3 nové", "3 nepřečtené")]
    [InlineData(5, "5 nových", "5 nepřečtených")]
    public void Tooltip_uses_czech_plural_forms(int count, string expectedNew, string expectedUnread)
    {
        using var _ = new CultureScope("cs");

        var text = TrayIndicator.ToolTip("MailMonitor", count, count, [], paused: false);

        Assert.Equal($"MailMonitor: {expectedNew}, {expectedUnread}", text);
    }

    [Fact]
    public void Czech_tooltip_fits_four_typical_accounts()
    {
        using var _ = new CultureScope("cs");
        var accounts = new List<AccountMailCount>
        {
            new("Seznam", 0, 5),
            new("Gmail", 3, 7),
            new("Práce", 0, 0),
            new("Domů POP3", 0, 2),
        };

        var text = TrayIndicator.ToolTip("MailMonitor", 3, 14, accounts, paused: false);

        Assert.True(text.Length <= TrayIndicator.MaxToolTipLength, text.Length.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(
            ["MailMonitor: 3 nové, 14 nepřečtených", "Gmail: 3 nové / 7 nepřečtených", "Seznam: 5 nepřečtených", "Domů POP3: 2 nepřečtené"],
            text.Split(Environment.NewLine));
    }

    [Fact]
    public void Tooltip_stays_within_the_windows_limit_and_shows_at_most_five_accounts()
    {
        using var _ = new CultureScope("en");
        var accounts = Enumerable.Range(1, 8)
            .Select(i => new AccountMailCount($"A very long account name number {i} that goes on", 1000 + i, 20000 + i))
            .ToList();

        var text = TrayIndicator.ToolTip("MailMonitor", 99999, 999999, accounts, paused: true);

        Assert.True(text.Length <= TrayIndicator.MaxToolTipLength, text.Length.ToString(CultureInfo.InvariantCulture));
        Assert.StartsWith("MailMonitor: 99999 new", text, StringComparison.Ordinal);
        var lines = text.Split(Environment.NewLine);
        Assert.InRange(lines.Length, 1, 1 + TrayIndicator.MaxAccountLines);
        Assert.All(lines.Skip(1), l => Assert.Contains("…", l, StringComparison.Ordinal));

        // Short lines: never more than five accounts, and whole lines only (no line is cut in the middle).
        var many = Enumerable.Range(1, 8).Select(i => new AccountMailCount("A" + i, 1, 1)).ToList();
        var shortText = TrayIndicator.ToolTip("M", 8, 8, many, paused: false);
        var shortLines = shortText.Split(Environment.NewLine);
        Assert.True(shortText.Length <= TrayIndicator.MaxToolTipLength);
        Assert.InRange(shortLines.Length, 5, 1 + TrayIndicator.MaxAccountLines);
        Assert.All(shortLines.Skip(1), l => Assert.Equal(l.Split(':')[0] + ": 1 new / 1 unread", l));
    }

    [Fact]
    public void Tooltip_removes_control_characters_from_account_names()
    {
        using var _ = new CultureScope("en");

        var text = TrayIndicator.ToolTip("MailMonitor", 1, 1, [new AccountMailCount("Evil\nname\u202E", 1, 1)], paused: false);

        var lines = text.Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain('\u202E', text);
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo? _previousCulture = Strings.Culture;
        private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string language) => UiCulture.Apply(CultureInfo.GetCultureInfo(language));

        public void Dispose()
        {
            Strings.Culture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = null;
        }
    }
}
