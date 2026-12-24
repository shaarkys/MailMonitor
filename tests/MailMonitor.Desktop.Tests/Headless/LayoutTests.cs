using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.Themes;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Layout checks with real text metrics (Skia + Inter): command bar fitting, icons on commands,
/// empty states and the master-detail accounts window.
/// </summary>
public sealed class LayoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", 800)]
    [InlineData("cs", 800)]
    [InlineData("cs", 1100)]
    [InlineData("en", 1400)]
    [InlineData("cs", 1400)]
    [InlineData("cs", 800, true)]
    [InlineData("cs", 1100, true)]
    [InlineData("en", 1400, true)]
    public async Task Command_bar_never_overlaps_the_search_box(string language, int width, bool markMode = false)
    {
        using var scope = new CultureScope(language);
        var (window, viewModel) = await OpenMainWindowAsync(width, markMode);
        if (markMode)
        {
            Assert.True(window.FindControl<Button>("DeleteMarkedButton")!.IsVisible);
        }

        try
        {
            var search = window.FindControl<TextBox>("SearchBox")!;
            var bar = window.FindControl<Border>("CommandBar")!;
            var searchBounds = BoundsIn(search, window);
            Assert.True(searchBounds.Width >= 160, $"search width {searchBounds.Width}");
            Assert.True(searchBounds.Right <= bar.Bounds.Right + 0.5, $"search {searchBounds} outside the bar {bar.Bounds}");

            foreach (var button in CommandButtons(window))
            {
                var bounds = BoundsIn(button, window);
                Assert.True(bounds.Width > 0, "every command stays visible");
                Assert.False(bounds.Intersects(searchBounds), $"{AutomationProperties.GetName(button)} {bounds} overlaps search {searchBounds}");
                Assert.True(bounds.Right <= searchBounds.Left, $"{AutomationProperties.GetName(button)} {bounds} runs under search {searchBounds}");
            }
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Wide_window_shows_every_label_and_narrow_window_hides_low_priority_labels_first()
    {
        using var scope = new CultureScope("en");
        var (wide, wideModel) = await OpenMainWindowAsync(1400);
        try
        {
            Assert.Equal(0, wide.HiddenCommandLabelCount);
            Assert.False(wide.IsCommandBarCompact);
        }
        finally
        {
            wide.CloseForExit();
            wideModel.Dispose();
        }

        var (narrow, narrowModel) = await OpenMainWindowAsync(800);
        try
        {
            Assert.True(narrow.HiddenCommandLabelCount > 0);
            var labels = narrow.FindControl<StackPanel>("CommandPanel")!.GetLogicalDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("commandLabel")).ToList();
            var refresh = labels.Single(l => l.Text == Resources.Strings.Toolbar_Refresh);
            var unreadOnly = labels.Single(l => l.Text == Resources.Strings.Filter_UnreadOnly);
            Assert.False(unreadOnly.IsVisible);
            Assert.True(refresh.IsVisible || narrow.IsCommandBarCompact);
        }
        finally
        {
            narrow.CloseForExit();
            narrowModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task The_preview_and_the_account_list_give_way_to_the_message_list_and_come_back()
    {
        var (window, viewModel) = await OpenMainWindowAsync(1200);
        try
        {
            window.Height = 900;
            Dispatcher.UIThread.RunJobs();
            var rows = window.FindControl<Grid>("ContentGrid")!.RowDefinitions;
            var columns = window.FindControl<Grid>("BodyGrid")!.ColumnDefinitions;

            // As after dragging the splitters.
            rows[2].Height = new GridLength(500);
            columns[0].Width = new GridLength(400);
            Dispatcher.UIThread.RunJobs();

            window.Height = 420;
            window.Width = 660;
            Dispatcher.UIThread.RunJobs();
            Assert.True(rows[0].ActualHeight >= 120, $"list {rows[0].ActualHeight}");
            Assert.InRange(rows[2].ActualHeight, 60, 400);
            Assert.True(BoundsIn(window.FindControl<GridSplitter>("PreviewSplitter")!, window).Bottom < window.Bounds.Height - 60);
            Assert.InRange(columns[0].ActualWidth, 80, 300);
            Assert.True(columns[2].ActualWidth >= 359, $"content {columns[2].ActualWidth}");

            // The wanted sizes are stored, not the reduced ones.
            var stored = window.CaptureUiPreferences(new UiPreferences());
            Assert.Equal((500d, 400d), (stored.PreviewPaneHeight, stored.NavigationPaneWidth));

            window.Height = 900;
            window.Width = 1200;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((500d, 400d), (rows[2].ActualHeight, columns[0].ActualWidth));
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", 1100)]
    [InlineData("en", 1100)]
    [InlineData("cs", 1400)]
    public async Task Medium_and_wide_windows_keep_the_main_command_labels(string language, int width)
    {
        using var scope = new CultureScope(language);
        var (window, viewModel) = await OpenMainWindowAsync(width);
        try
        {
            var labels = window.FindControl<StackPanel>("CommandPanel")!.GetLogicalDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("commandLabel")).ToList();
            Assert.False(window.IsCommandBarCompact);
            Assert.True(labels.Single(l => l.Text == Resources.Strings.Toolbar_Refresh).IsVisible);
            Assert.True(labels.Single(l => l.Text == Resources.Strings.Toolbar_Trash).IsVisible);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    /// <summary>Default main window width (MainWindow.axaml); every command label must fit at it.</summary>
    private const int DefaultWindowWidth = 1280;

    [AvaloniaTheory]
    [InlineData("cs")]
    [InlineData("en")]
    public async Task Default_window_width_shows_every_command_label(string language)
    {
        using var scope = new CultureScope(language);
        Assert.Equal(DefaultWindowWidth, new MainWindow().Width);
        var (window, viewModel) = await OpenMainWindowAsync(DefaultWindowWidth);
        try
        {
            Assert.True(window.HiddenCommandLabelCount == 0, window.CommandBarDiagnostics);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("cs", 640)]
    [InlineData("en", 640)]
    [InlineData("cs", 800)]
    [InlineData("en", 800)]
    [InlineData("cs", 1100)]
    [InlineData("cs", DefaultWindowWidth)]
    [InlineData("en", DefaultWindowWidth)]
    public async Task Message_columns_stay_readable_at_narrow_widths(string language, int width)
    {
        using var scope = new CultureScope(language);
        var (window, viewModel) = await OpenMainWindowAsync(width);
        try
        {
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            DataGridColumn Column(string tag) => grid.Columns.Single(c => (string?)c.Tag == tag);

            // Received and Size are either hidden or wide enough for their content, never squeezed.
            Assert.True(Column("Received").ActualWidth >= 110, $"Received is {Column("Received").ActualWidth}");
            var size = Column("Size");
            Assert.True(!size.IsVisible || size.ActualWidth >= 64, $"Size is {size.ActualWidth}");
            if (width >= 800)
            {
                Assert.True(Column("Subject").ActualWidth >= 180, $"Subject is {Column("Subject").ActualWidth}");
            }

            if (width >= DefaultWindowWidth)
            {
                Assert.Empty(window.AutoHiddenColumns);
            }
            else if (width <= 800)
            {
                Assert.Contains("Status", window.AutoHiddenColumns);
            }

            // Columns hidden for lack of space stay visible in the saved layout.
            var layout = window.CaptureUiPreferences(new MailMonitor.Core.Configuration.UiPreferences());
            Assert.All(layout.Columns.Where(c => c.Id is "Status" or "Account" or "Size"), c => Assert.True(c.IsVisible));
            Assert.All(layout.Columns.Where(c => c.Id is "Received" or "Size"), c => Assert.True(c.Width >= 64));
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Hidden_columns_come_back_when_the_window_grows()
    {
        var (window, viewModel) = await OpenMainWindowAsync(800);
        try
        {
            Assert.NotEmpty(window.AutoHiddenColumns);

            window.Width = 1400;
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(window.AutoHiddenColumns);
            Assert.True(window.FindControl<DataGrid>("MessageGrid")!.Columns.Single(c => (string?)c.Tag == "Status").IsVisible);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Every_command_has_an_icon_a_tooltip_and_an_accessible_name()
    {
        var (window, viewModel) = await OpenMainWindowAsync(800);
        try
        {
            var buttons = CommandButtons(window).ToList();
            Assert.Equal(11, buttons.Count);
            foreach (var button in buttons)
            {
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
                Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(button) as string), AutomationProperties.GetName(button));
                var icons = button.GetLogicalDescendants().OfType<PathIcon>().ToList();
                Assert.NotEmpty(icons);
                Assert.All(icons, icon => Assert.NotNull(icon.Data));
            }

            var menu = window.GetLogicalDescendants().OfType<Menu>().Single();
            var withIcons = menu.GetLogicalDescendants().OfType<MenuItem>().Count(m => m.Icon is PathIcon { Data: not null });
            Assert.True(withIcons >= 15, $"{withIcons} menu items have icons");
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }

    [AvaloniaFact]
    public void Every_icon_key_resolves_to_a_geometry()
    {
        Assert.All(IconKeys.All, key => Assert.NotNull(IconKeys.Find(key)));
        Assert.Null(IconKeys.Find("Icon.DoesNotExist"));
        Assert.Null(IconKeys.Find(null));
    }

    [AvaloniaFact]
    public async Task Main_window_without_accounts_shows_the_empty_state_with_actions()
    {
        var fixture = new MainViewModelFixture();
        using var viewModel = fixture.Create();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1100, Height = 700 };
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var empty = window.FindControl<StackPanel>("NoAccountsState")!;
            Assert.True(empty.IsEffectivelyVisible);
            Assert.False(window.FindControl<DataGrid>("MessageGrid")!.IsVisible);
            var add = window.FindControl<Button>("AddDemoButton")!;
            Assert.True(add.IsEffectivelyVisible);
            Assert.Same(viewModel.AddDemoAccountsCommand, add.Command);
            Assert.Contains(empty.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Resources.Strings.Empty_Title);

            // Nothing to refresh or pause without accounts, and the status bar does not claim monitoring.
            Assert.False(viewModel.RefreshSelectedCommand.CanExecute(null));
            Assert.False(viewModel.RefreshAllCommand.CanExecute(null));
            Assert.False(viewModel.TogglePauseCommand.CanExecute(null));
            Assert.Equal(Resources.Strings.Status_NoAccounts, viewModel.MonitoringStatusText);
        }
        finally
        {
            window.CloseForExit();
        }
    }

    [AvaloniaFact]
    public async Task Accounts_window_shows_the_selected_account_in_the_detail_pane()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work") with { AccessMode = AccessMode.ReadOnly };
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([personal, work]));
        var viewModel = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), Substitute.For<IAccountWizardLauncher>(), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow();
        try
        {
            window.Attach(viewModel);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var list = window.FindControl<ListBox>("AccountList")!;
            var title = window.FindControl<TextBlock>("DetailTitle")!;
            Assert.Equal(2, list.ItemCount);
            Assert.True(window.FindControl<DockPanel>("DetailPane")!.IsEffectivelyVisible);
            Assert.Equal("Personal", title.Text);

            list.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(work.Id, viewModel.SelectedItem?.Id);
            Assert.Equal("Work", title.Text);
            Assert.Equal("Work", window.FindControl<TextBox>("NameBox")!.Text);

            // Every supported protocol (including the demo provider) offers a connection test.
            Assert.True(window.FindControl<Button>("TestConnectionButton")!.IsVisible);
            Assert.Same(viewModel.TestConnectionCommand, window.FindControl<Button>("TestConnectionButton")!.Command);
            Assert.Same(viewModel.AddAccountCommand, window.FindControl<Button>("AddAccountButton")!.Command);
            Assert.False(window.FindControl<StackPanel>("EmptyDetailState")!.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Accounts_window_without_accounts_shows_the_empty_state()
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([]));
        var viewModel = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), Substitute.For<IAccountWizardLauncher>(), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow();
        try
        {
            window.Attach(viewModel);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.FindControl<StackPanel>("EmptyDetailState")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<TextBlock>("EmptyListState")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<DockPanel>("DetailPane")!.IsVisible);
            Assert.False(window.FindControl<ListBox>("AccountList")!.IsVisible);
            var actions = window.FindControl<StackPanel>("EmptyDetailState")!.GetLogicalDescendants().OfType<Button>().ToList();
            Assert.Contains(actions, b => ReferenceEquals(b.Command, viewModel.AddAccountCommand));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("cs")]
    public void Dialog_texts_wrap_instead_of_being_clipped(string language)
    {
        using var scope = new CultureScope(language);
        var dialog = MessageDialog.CreateConfirmation(
            Resources.Strings.Accounts_RemoveTitle,
            UiCulture.Format(Resources.Strings.Accounts_RemoveMessage, "Personal"),
            Resources.Strings.Accounts_RemoveButton,
            isDestructive: true);
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            var text = dialog.FindControl<SelectableTextBlock>("MessageText")!;
            var bounds = BoundsIn(text, dialog);
            Assert.True(bounds.Right <= dialog.Bounds.Width, $"{bounds} exceeds {dialog.Bounds.Width}");
            Assert.True(text.DesiredSize.Height > text.FontSize * 2, "the long message wraps onto several lines");
            var confirm = dialog.FindControl<Button>("ConfirmButton")!;
            var cancel = dialog.FindControl<Button>("CancelButton")!;
            Assert.True(cancel.IsDefault);
            Assert.False(confirm.IsDefault);
            Assert.True(BoundsIn(cancel, dialog).Right <= dialog.Bounds.Width);
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", 1400)]
    [InlineData("cs", 1400)]
    [InlineData("cs", 700)]
    [InlineData("cs", 700, true)]
    public async Task Message_actions_above_the_preview_fit_and_can_be_hidden(string language, int width, bool markMode = false)
    {
        using var scope = new CultureScope(language);
        var (window, viewModel) = await OpenMainWindowAsync(width, markMode);
        try
        {
            var bar = window.FindControl<Border>("MessageActionBar")!;
            var panel = window.FindControl<StackPanel>("MessageActionPanel")!;
            Assert.True(bar.IsVisible);
            var buttons = panel.Children.OfType<Button>().Where(b => b.IsVisible).ToList();
            Assert.Equal(markMode ? 7 : 6, buttons.Count);
            foreach (var button in buttons)
            {
                Assert.True(BoundsIn(button, bar).Right <= bar.Bounds.Width + 0.5, $"{AutomationProperties.GetName(button)} is cut off");
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)));
            }

            if (width >= 1400)
            {
                Assert.All(CommandLabelFitter.Labels(bar).Where(l => l.GetLogicalAncestors().OfType<Button>().First().IsVisible), l => Assert.True(l.IsVisible));
            }

            viewModel.AreMessageActionsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVisible);
            viewModel.AreMessageActionsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(bar.IsVisible);

            // A very low preview shows the message instead of the bar.
            window.Height = 420;
            window.FindControl<Grid>("ContentGrid")!.RowDefinitions[2].Height = new GridLength(80);
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<(MainWindow Window, MainWindowViewModel ViewModel)> OpenMainWindowAsync(int width, bool markMode = false)
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        var message = fixture.AddMessage(account, "Hello");
        if (markMode)
        {
            // Mark mode with one marked message shows the extra "Delete marked (1)" command.
            fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
            fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion } };
        }

        var viewModel = fixture.Create();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = width, Height = 700 };
        window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
        window.Width = width;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, viewModel);
    }

    private static IEnumerable<Control> CommandButtons(MainWindow window) =>
        window.FindControl<StackPanel>("CommandPanel")!.Children.Where(c => c is Button or ToggleButton && c.IsVisible);

    private static Rect BoundsIn(Visual visual, Visual root)
    {
        var origin = visual.TranslatePoint(default, root) ?? throw new InvalidOperationException("Not in the visual tree.");
        return new Rect(origin, visual.Bounds.Size);
    }

    /// <summary>Applies a UI language for one test and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo? _previousCulture = Resources.Strings.Culture;
        private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string language) => UiCulture.Apply(CultureInfo.GetCultureInfo(language));

        public void Dispose()
        {
            Resources.Strings.Culture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = null;
        }
    }
}
