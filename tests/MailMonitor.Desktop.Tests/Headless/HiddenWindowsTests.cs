using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.Views;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>Windows opened from the main window survive its trip to the tray.</summary>
public sealed class HiddenWindowsTests
{
    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("minimize")]
    [InlineData("tray")]
    public void They_come_back_with_the_main_window(string how)
    {
        using var viewModel = new MainViewModelFixture().Create();
        var main = Open(viewModel);
        var box = new TextBox();
        var settings = new Window { Content = box, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        main.ShowOwned(settings);
        box.Text = "not saved yet";

        Hide(main, how);
        Assert.False(main.IsVisible);
        Assert.False(settings.IsVisible);

        main.ShowAndActivate();
        Dispatcher.UIThread.RunJobs();
        Assert.True(settings.IsVisible);
        Assert.Same(main, settings.Owner);
        Assert.Equal("not saved yet", box.Text);

        // Again, to be sure nothing is remembered twice.
        Hide(main, how);
        main.ShowAndActivate();
        Assert.True(settings.IsVisible);
        Assert.Single(main.OwnedWindows);
        main.CloseForExit();
    }

    [AvaloniaFact]
    public void One_can_be_opened_alone_while_the_main_window_is_hidden_and_a_closed_one_stays_closed()
    {
        using var viewModel = new MainViewModelFixture().Create();
        var main = Open(viewModel);
        var accounts = new Window();
        var rules = new Window();
        main.ShowOwned(accounts);
        main.ShowOwned(rules);
        Assert.True(main.HideToTray());

        main.ShowOwned(accounts);
        Assert.True(accounts.IsVisible);
        Assert.False(main.IsVisible);
        accounts.Close();

        main.ShowAndActivate();
        Assert.False(accounts.IsVisible);
        Assert.True(rules.IsVisible);
        main.CloseForExit();
    }

    [AvaloniaFact]
    public void An_open_question_keeps_everything_in_view()
    {
        using var viewModel = new MainViewModelFixture().Create();
        var main = Open(viewModel);
        var settings = new Window();
        main.ShowOwned(settings);
        var question = new Window();
        _ = question.ShowDialog(settings);

        Assert.False(main.HideToTray());
        Assert.True(main.IsVisible && settings.IsVisible && question.IsVisible);

        question.Close();
        Assert.True(main.HideToTray());
        main.CloseForExit();
    }

    private static MainWindow Open(MailMonitor.Desktop.ViewModels.MainWindowViewModel viewModel)
    {
        var main = new MainWindow();
        main.Attach(viewModel, hideOnClose: () => true, hideOnMinimize: () => true, requestExit: () => { });
        main.Show();
        return main;
    }

    private static void Hide(MainWindow main, string how)
    {
        switch (how)
        {
            case "close":
                main.Close();
                break;
            case "minimize":
                main.WindowState = WindowState.Minimized;
                break;
            default:
                main.HideToTray();
                break;
        }

        Dispatcher.UIThread.RunJobs();
    }
}
