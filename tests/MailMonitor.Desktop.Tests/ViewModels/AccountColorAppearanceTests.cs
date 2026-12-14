using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Account colours in the message list: shared brushes, readable tints and the row background priority.</summary>
public sealed class AccountColorAppearanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Text brushes drawn on message rows (theme resources); the primary text colour comes from the Fluent theme.</summary>
    private static readonly string[] RowTextResources = ["MutedBrush", "ErrorBrush", "SuccessBrush", "SyncBrush"];

    [AvaloniaFact]
    public void Row_tints_keep_every_text_colour_readable_in_both_themes()
    {
        var application = Avalonia.Application.Current!;
        foreach (var (variant, dark) in new[] { (ThemeVariant.Light, false), (ThemeVariant.Dark, true) })
        {
            var surface = Resource(application, "ContentBackgroundBrush", variant);
            var texts = RowTextResources.Select(key => Resource(application, key, variant)).ToList();
            texts.Add(dark ? Colors.White : Color.FromRgb(0x1B, 0x1B, 0x1B)); // Fluent TextFillColorPrimary
            foreach (var hex in AccountColorPalette.Colors)
            {
                var color = AccountColorBrushes.Parse(hex)!.Value;

                // Account tints and the stronger rule highlight tints (the rule editor offers the same palette).
                foreach (var tint in new[] { AccountColorBrushes.TintColor(color, dark), AccountColorBrushes.HighlightTintColor(color, dark) })
                {
                    var background = Blend(tint, surface);
                    foreach (var text in texts)
                    {
                        var ratio = Contrast(text, background);
                        Assert.True(ratio >= 4.5, $"{hex} alpha {tint.A} {(dark ? "dark" : "light")} text {text}: contrast {ratio:F2}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Brushes_are_shared_per_colour_and_theme()
    {
        var brushes = new AccountColorBrushes();
        var color = AccountColorBrushes.Parse("#1565c0")!.Value;

        var solid = brushes.Solid(color);
        Assert.Same(solid, brushes.Solid(Color.FromArgb(0x80, color.R, color.G, color.B)));
        var light = brushes.Tint(color, darkTheme: false);
        Assert.Same(light, brushes.Tint(color, darkTheme: false));
        var dark = brushes.Tint(color, darkTheme: true);
        Assert.NotSame(light, dark);
        Assert.Equal(3, brushes.Count);
        Assert.Equal(AccountColorBrushes.LightTintAlpha, ((ISolidColorBrush)light).Color.A);
        Assert.Equal(AccountColorBrushes.DarkTintAlpha, ((ISolidColorBrush)dark).Color.A);
    }

    [Theory]
    [InlineData("#1565C0", true)]
    [InlineData("#1565c0", true)]
    [InlineData(null, false)]
    [InlineData("blue", false)]
    [InlineData("#80FF0000", false)]
    public void Only_rrggbb_colours_are_parsed(string? hex, bool parsed) =>
        Assert.Equal(parsed, AccountColorBrushes.Parse(hex).HasValue);

    [Fact]
    public void An_undefined_style_falls_back_to_the_stripe()
    {
        Assert.Equal(MessageListAccountColorStyle.Stripe, MessageListAppearance.Normalize((MessageListAccountColorStyle)42));
        Assert.Equal(MessageListAccountColorStyle.None, MessageListAppearance.Normalize(MessageListAccountColorStyle.None));
    }

    [Fact]
    public async Task The_configured_style_is_applied_to_every_row_with_shared_brushes()
    {
        var personal = MainViewModelFixture.Account("Personal") with { Color = "#2E7D32" };
        var work = MainViewModelFixture.Account("Work") with { Color = "#1565C0" };
        var fixture = new MainViewModelFixture(personal, work);
        fixture.ConfigurationStore.Current = fixture.ConfigurationStore.Current with
        {
            General = fixture.ConfigurationStore.Current.General with { AccountColorStyle = MessageListAccountColorStyle.RowTint },
        };
        fixture.AddMessage(personal, "One");
        fixture.AddMessage(personal, "Two");
        fixture.AddMessage(work, "Three");
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.Equal(MessageListAccountColorStyle.RowTint, vm.AccountColorStyle);
        Assert.True(vm.ShowAccountStripe);
        Assert.False(vm.ShowAccountEdge);
        var rows = vm.Messages.ToList();
        Assert.All(rows, r => Assert.NotNull(r.RowBackground));
        var personalRows = rows.Where(r => r.Subject is "One" or "Two").ToList();
        Assert.Same(personalRows[0].RowBackground, personalRows[1].RowBackground);
        Assert.NotEqual(((ISolidColorBrush)personalRows[0].RowBackground!).Color, ((ISolidColorBrush)rows.Single(r => r.Subject == "Three").RowBackground!).Color);
        Assert.Same(personalRows[0].AccountBrush, personalRows[1].AccountBrush);
        Assert.Same(personalRows[0].AccountBrush, personalRows[0].RowAccentBrush);

        // Theme switch: other tints, no reload.
        var lightTint = personalRows[0].RowBackground;
        vm.IsDarkTheme = true;
        Assert.NotSame(lightTint, personalRows[0].RowBackground);
        Assert.Equal(AccountColorBrushes.DarkTintAlpha, ((ISolidColorBrush)personalRows[0].RowBackground!).Color.A);

        // Other styles: no tint.
        vm.AccountColorStyle = MessageListAccountColorStyle.LeftBorder;
        Assert.All(rows, r => Assert.Null(r.RowBackground));
        Assert.False(vm.ShowAccountStripe);
        Assert.True(vm.ShowAccountEdge);
        vm.AccountColorStyle = MessageListAccountColorStyle.None;
        Assert.False(vm.ShowAccountStripe);
        Assert.False(vm.ShowAccountEdge);
    }

    [Fact]
    public async Task Saving_the_settings_changes_the_style_of_the_open_list()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "One");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        Assert.Equal(MessageListAccountColorStyle.Stripe, vm.AccountColorStyle);
        Assert.Null(vm.Messages[0].RowBackground);

        await fixture.Configuration.UpdateGeneralAsync(g => g with { AccountColorStyle = MessageListAccountColorStyle.RowTint }, Ct);

        Assert.Equal(MessageListAccountColorStyle.RowTint, vm.AccountColorStyle);
        Assert.NotNull(vm.Messages[0].RowBackground);
    }

    [Fact]
    public async Task Accounts_without_a_colour_get_distinct_fallback_colours_without_changing_the_settings()
    {
        var first = MainViewModelFixture.Account("First") with { Color = null, SortOrder = 0 };
        var second = MainViewModelFixture.Account("Second") with { Color = null, SortOrder = 1 };
        var fixture = new MainViewModelFixture(first, second);
        fixture.AddMessage(first, "One");
        fixture.AddMessage(second, "Two");
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        var nodes = vm.Navigation.OfType<AccountNodeViewModel>().ToList();
        Assert.Equal(Color.Parse(AccountColorPalette.Colors[0]), ((ISolidColorBrush)nodes.Single(n => n.Settings.Id == first.Id).MarkerBrush).Color);
        Assert.Equal(Color.Parse(AccountColorPalette.Colors[1]), ((ISolidColorBrush)nodes.Single(n => n.Settings.Id == second.Id).MarkerBrush).Color);
        Assert.Equal(Color.Parse(AccountColorPalette.Colors[0]), ((ISolidColorBrush)vm.Messages.Single(m => m.Subject == "One").AccountBrush).Color);
        Assert.Equal(Color.Parse(AccountColorPalette.Colors[1]), ((ISolidColorBrush)vm.Messages.Single(m => m.Subject == "Two").AccountBrush).Color);
        Assert.Equal(0, fixture.ConfigurationStore.SaveCount);
        Assert.All(fixture.AccountList, a => Assert.Null(a.Color));
    }

    [Fact]
    public void A_rule_background_overrides_the_rule_highlight_which_overrides_the_account_tint()
    {
        var brushes = new AccountColorBrushes();
        var account = Color.Parse("#2E7D32");
        var tint = new MessageListAppearance(MessageListAccountColorStyle.RowTint, IsDarkTheme: false);

        var plain = Row(highlight: null, account);
        plain.ApplyAppearance(tint, brushes);
        Assert.Equal(AccountColorBrushes.TintColor(account, false), ((ISolidColorBrush)plain.RowBackground!).Color);
        Assert.Same(plain.AccountBrush, plain.RowAccentBrush);

        var highlighted = Row(highlight: "#C62828", account);
        highlighted.ApplyAppearance(tint, brushes);
        Assert.Equal(AccountColorBrushes.HighlightTintColor(Color.Parse("#C62828"), false), ((ISolidColorBrush)highlighted.RowBackground!).Color);
        Assert.True(AccountColorBrushes.LightHighlightAlpha > AccountColorBrushes.LightTintAlpha);
        Assert.True(AccountColorBrushes.DarkHighlightAlpha > AccountColorBrushes.DarkTintAlpha);
        Assert.Same(highlighted.HighlightBrush, highlighted.RowAccentBrush);

        var changes = new List<string?>();
        highlighted.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        var rule = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Colors.Gold);
        highlighted.RuleRowBackground = rule;
        Assert.Same(rule, highlighted.RowBackground);
        Assert.Contains(nameof(MessageRowViewModel.RowBackground), changes);

        // The rule background stays in every style.
        highlighted.ApplyAppearance(new MessageListAppearance(MessageListAccountColorStyle.None, IsDarkTheme: true), brushes);
        Assert.Same(rule, highlighted.RowBackground);
        highlighted.RuleRowBackground = null;

        // A rule highlight is independent of the account colour style: it is tinted even with style None.
        Assert.Equal(AccountColorBrushes.HighlightTintColor(Color.Parse("#C62828"), true), ((ISolidColorBrush)highlighted.RowBackground!).Color);

        // Without a rule highlight, style None leaves the row background alone.
        plain.ApplyAppearance(new MessageListAppearance(MessageListAccountColorStyle.None, IsDarkTheme: true), brushes);
        Assert.Null(plain.RowBackground);
    }

    [Fact]
    public void A_rule_highlight_tints_the_row_in_the_stripe_style_while_the_account_keeps_the_stripe()
    {
        var brushes = new AccountColorBrushes();
        var account = Color.Parse("#1565C0");
        var stripe = new MessageListAppearance(MessageListAccountColorStyle.Stripe, IsDarkTheme: false);

        var plain = Row(highlight: null, account);
        plain.ApplyAppearance(stripe, brushes);
        Assert.Null(plain.RowBackground); // the account colour is only the stripe

        var highlighted = Row(highlight: "#C62828", account);
        highlighted.ApplyAppearance(stripe, brushes);
        Assert.Equal(AccountColorBrushes.HighlightTintColor(Color.Parse("#C62828"), false), ((ISolidColorBrush)highlighted.RowBackground!).Color);
        Assert.Equal(account, ((ISolidColorBrush)highlighted.AccountBrush).Color);
    }

    [Fact]
    public void Categories_and_matched_rules_are_shown_sanitized_in_the_row_tooltip()
    {
        var fixture = new MainViewModelFixture();
        var account = MainViewModelFixture.Account("Personal");
        var cached = fixture.AddMessage(account, "Subject");
        cached = cached with
        {
            Local = cached.Local with
            {
                Categories = ["Newsletter", "Newsletter", "Shop\u0007"],
                MatchedRules = ["Newsletters"],
            },
        };
        var row = new MessageRowViewModel(cached, "Personal", Brushes.Gray, TimeZoneInfo.Utc);

        Assert.Equal(["Newsletter", "Shop"], row.Categories);
        Assert.Equal("Newsletter, Shop", row.CategoriesText);
        Assert.Equal(UiCulture.Format(Strings.Row_RuleToolTipWithCategories, "Newsletters", "Newsletter, Shop"), row.RuleToolTip);

        var none = new MessageRowViewModel(fixture.AddMessage(account, "Other"), "Personal", Brushes.Gray, TimeZoneInfo.Utc);
        Assert.Null(none.RuleToolTip);
        Assert.Empty(none.CategoriesText);
    }

    [Fact]
    public void Applying_the_same_appearance_again_raises_nothing()
    {
        var brushes = new AccountColorBrushes();
        var row = Row(highlight: null, Color.Parse("#2E7D32"));
        var appearance = new MessageListAppearance(MessageListAccountColorStyle.RowTint, IsDarkTheme: false);
        row.ApplyAppearance(appearance, brushes);
        var changes = 0;
        row.PropertyChanged += (_, _) => changes++;

        row.ApplyAppearance(appearance, brushes);

        Assert.Equal(0, changes);
    }

    private static MessageRowViewModel Row(string? highlight, Color accountColor)
    {
        var fixture = new MainViewModelFixture();
        var account = MainViewModelFixture.Account("Personal");
        var cached = fixture.AddMessage(account, "Subject");
        cached = cached with { Local = cached.Local with { HighlightColor = highlight } };
        return new MessageRowViewModel(cached, "Personal", new Avalonia.Media.Immutable.ImmutableSolidColorBrush(accountColor), TimeZoneInfo.Utc, accountColor: accountColor);
    }

    private static Color Resource(Avalonia.Application application, string key, ThemeVariant variant)
    {
        Assert.True(application.TryGetResource(key, variant, out var value), key);
        return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
    }

    private static Color Blend(Color top, Color bottom)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte b) => (byte)Math.Round(t * a + b * (1 - a));
        return Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
    }

    private static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
