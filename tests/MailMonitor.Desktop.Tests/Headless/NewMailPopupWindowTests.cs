using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.Tests.ViewModels;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>The popup window, its controller and the delivery per setting; opt-in screenshots of the popup and the settings cards.</summary>
public sealed class NewMailPopupWindowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(NewMailPopupTests.Now);
    private readonly IFullScreenDetector _fullScreen = Substitute.For<IFullScreenDetector>();
    private readonly INewMailPopupActions _actions = Substitute.For<INewMailPopupActions>();
    private readonly NewMailPopupController _controller;

    public NewMailPopupWindowTests() =>
        _controller = new NewMailPopupController(new ImmediateDispatcher(), _time, _fullScreen, NullLogger<NewMailPopupController>.Instance);

    public void Dispose() => _controller.Dispose();

    [AvaloniaFact]
    public void One_window_without_activation_in_the_corner_grows_with_updates_and_closes_after_the_time()
    {
        _controller.Attach(_actions);
        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Home"), 10);
        Dispatcher.UIThread.RunJobs();
        var window = _controller.Window!;
        Assert.True(window.IsVisible);
        Assert.False(window.ShowActivated);
        Assert.False(window.ShowInTaskbar);
        Assert.True(window.Topmost);
        AssertInCorner(window);
        var height = window.Bounds.Height;

        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Work", count: 9, listed: 9), 10);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(window, _controller.Window);
        Assert.True(window.Bounds.Height > height);
        AssertInCorner(window);

        _time.Advance(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();
        Assert.Null(_controller.Window);
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void Mail_before_the_shell_is_ready_is_shown_when_it_attaches()
    {
        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Home", count: 2, listed: 2), 10);
        Assert.Null(_controller.Window);

        _controller.Attach(_actions);

        Assert.NotNull(_controller.Window);
        Assert.Equal(2, _controller.ViewModel!.Rows.Count);
        _controller.Shutdown();
        Assert.Null(_controller.Window);
        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Late"), 10);
        Assert.Null(_controller.Window);
    }

    [AvaloniaFact]
    public void A_removed_account_closes_its_popup_and_is_not_shown_later()
    {
        var (home, work) = (AccountId.New(), AccountId.New());
        _controller.Show(NewMailPopupTests.News(home, "Home"), 0);
        _controller.Show(NewMailPopupTests.News(work, "Work"), 0);
        _controller.RemoveAccount(home);

        _controller.Attach(_actions);
        Assert.Equal("Work", Assert.Single(_controller.ViewModel!.Rows).AccountName);

        _controller.RemoveAccount(work);
        Assert.Null(_controller.Window);
    }

    [AvaloniaFact]
    public void Nothing_is_shown_over_a_full_screen_application_except_a_requested_test()
    {
        _controller.Attach(_actions);
        _fullScreen.IsFullScreenActive().Returns(true);

        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Home"), 10);
        Assert.Null(_controller.Window);

        _controller.Show(NewMailPopupTests.News(AccountId.New(), "Sample"), 10, isTest: true);
        Assert.NotNull(_controller.Window);
        _controller.Shutdown();
    }

    [AvaloniaFact]
    public void Saved_settings_close_a_popup_they_no_longer_allow()
    {
        _controller.Attach(_actions);
        foreach (var settings in new[]
        {
            new GeneralSettings { NotificationsEnabled = false },
            new GeneralSettings { NotificationPopup = NotificationPopupMode.None },
            new GeneralSettings { HideNotificationDetails = true },
        })
        {
            _controller.Show(NewMailPopupTests.News(AccountId.New(), "Home"), 0);
            _controller.ApplySettings(new GeneralSettings());
            Assert.NotNull(_controller.Window);
            _controller.ApplySettings(settings);
            Assert.Null(_controller.Window);
        }
    }

    [AvaloniaTheory]
    [InlineData("Desktop", true)]
    [InlineData("InWindow", false)]
    [InlineData("None", false)]
    public async Task New_mail_is_delivered_as_configured(string mode, bool popup)
    {
        var store = new InMemoryConfigurationStore
        {
            Current = new AppConfiguration { General = new GeneralSettings { NotificationPopup = Enum.Parse<NotificationPopupMode>(mode) } },
        };
        var toasts = Substitute.For<Avalonia.Controls.Notifications.INotificationManager>();
        var inApp = new InAppNotificationService(new ImmediateDispatcher(), NullLogger<InAppNotificationService>.Instance);
        inApp.Attach(toasts);
        _controller.Attach(_actions);
        var service = new NewMailNotificationService(store, _controller, inApp, _time, NullLogger<NewMailNotificationService>.Instance);

        await service.ShowAsync(new NotificationContent("Title", "Body", NewMail: NewMailPopupTests.News(AccountId.New(), "Home")), Ct);

        Assert.Equal(popup, _controller.Window is not null);
        Assert.Equal(mode == "InWindow" ? 1 : 0, toasts.ReceivedCalls().Count());
        _controller.Shutdown();
    }

    [Theory]
    [InlineData(1.0, 1920 - 12 - 360, 1040 - 12 - 200)]
    [InlineData(1.5, 1920 - 18 - 540, 1040 - 18 - 300)]
    public void Position_respects_the_working_area_and_scaling(double scaling, int x, int y) =>
        Assert.Equal(new PixelPoint(x, y), NewMailPopupWindow.BottomRight(new PixelRect(0, 0, 1920, 1040), scaling, new Size(360, 200)));

    [Fact]
    public void Position_works_on_a_shifted_screen_and_never_leaves_a_small_one()
    {
        Assert.Equal(new PixelPoint(-1920 + 1548, 60 + 828), NewMailPopupWindow.BottomRight(new PixelRect(-1920, 60, 1920, 1040), 1, new Size(360, 200)));
        Assert.Equal(new PixelPoint(5, 7), NewMailPopupWindow.BottomRight(new PixelRect(5, 7, 300, 100), 1, new Size(360, 200)));
    }

    [Theory]
    [InlineData(1, false)] // not present
    [InlineData(2, true)] // busy: full-screen application
    [InlineData(3, true)] // Direct3D full screen
    [InlineData(4, true)] // presentation
    [InlineData(5, false)] // accepts notifications
    [InlineData(6, false)] // quiet time
    [InlineData(7, false)] // store application
    public void Shell_states_are_mapped(int state, bool fullScreen) => Assert.Equal(fullScreen, FullScreenDetector.IsFullScreenState(state));

    [Fact]
    public void The_real_full_screen_query_does_not_throw() => _ = new FullScreenDetector().IsFullScreenActive();

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Screenshots(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var variant = $"{language}-{theme.ToLowerInvariant()}";
        var czech = language == "cs";
        _controller.Attach(_actions);
        AccountId home = AccountId.New(), work = AccountId.New();
        NewMailDetails Details(AccountId id, string name, string color, int count, bool hidden, params (string From, string Subject, int Age)[] mails) => new(
            id, name, color, count,
            hidden ? [] : [.. mails.Select((m, i) => new NewMailMessage(new MessageKey(id, "s" + i), m.From, m.Subject, NewMailPopupTests.Now.AddMinutes(-m.Age)))],
            hidden);
        void Capture(string name)
        {
            ScreenshotTests.Save(_controller.Window!, $"popup-{name}-{variant}");
            _controller.ViewModel!.Close();
        }

        _controller.Show(Details(home, czech ? "Osobní" : "Personal", "#1565C0", 1, false, (czech ? "Jana Nováková" : "Jane Example", czech ? "Fotky z víkendu" : "Photos from the weekend", 0)), 0);
        Capture("one");

        _controller.Show(Details(home, czech ? "Osobní" : "Personal", "#1565C0", 2, false, ("Jana Nováková", czech ? "Fotky z víkendu" : "Photos from the weekend", 0), ("Shop example.com", czech ? "Vaše objednávka byla odeslána" : "Your order has shipped", 7)), 0);
        _controller.Show(Details(
            work, czech ? "Práce – velmi dlouhý název účtu" : "Work – a very long account name", "#C62828", 21, false,
            ("Build server", czech ? "Sestavení dokončeno" : "Build finished", 1),
            ("A sender with a really long display name GmbH", czech ? "Velmi dlouhý předmět, který se do jednoho řádku okna s oznámením nemůže vejít" : "A very long subject that cannot possibly fit into a single line of the popup window", 2),
            ("Petr", "Re: Re: Fwd: Q4", 3)), 0);
        Capture("many");

        _controller.Show(Details(home, czech ? "Osobní" : "Personal", "#1565C0", 3, true), 0);
        _controller.Show(Details(work, czech ? "Práce" : "Work", "#C62828", 12, true), 0);
        Capture("hidden");
        _controller.Shutdown();

        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var autoStart = Substitute.For<IAutoStartService>();
        autoStart.IsSupported.Returns(true);
        autoStart.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AutoStartStatus(AutoStartState.DisabledBySystem, true));
        var viewModel = new SettingsViewModel(
            environment.Services.GetRequiredService<ConfigurationUpdater>(),
            environment.Services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            environment.Services.GetRequiredService<ILogger<SettingsViewModel>>(),
            autoStart: autoStart,
            notificationTester: Substitute.For<INotificationTester>());
        await viewModel.LoadAsync(Ct);
        var window = new SettingsWindow();
        window.Attach(viewModel);
        window.Show();
        foreach (var card in new[] { "WindowCard", "NotificationsCard" })
        {
            Dispatcher.UIThread.RunJobs();
            window.FindControl<Border>(card)!.BringIntoView();
            ScreenshotTests.Save(window, $"settings-{card.ToLowerInvariant()}-{variant}");
        }

        // "Start minimized" locks the autostart option.
        viewModel.StartMinimized = true;
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("WindowCard")!.BringIntoView();
        ScreenshotTests.Save(window, $"settings-windowcard-startminimized-{variant}");
        window.Close();
    }

    private static void AssertInCorner(NewMailPopupWindow window)
    {
        var screen = window.Screens.Primary!;
        Assert.Equal(NewMailPopupWindow.BottomRight(screen.WorkingArea, screen.Scaling, window.Bounds.Size), window.Position);
    }
}
