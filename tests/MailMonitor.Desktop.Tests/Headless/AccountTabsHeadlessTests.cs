using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// The account tabs layout in the real main window (tree hidden, tab strip, folder combo box, Ctrl+Tab), Help > About and
/// the Settings "Updates" card, with opt-in screenshots (same harness and output directory as <see cref="ScreenshotTests"/>).
/// </summary>
public sealed class AccountTabsHeadlessTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DemoEnvironment Environment, MainWindowViewModel ViewModel, MainWindow Window)> OpenAsync(
        NavigationLayout layout, double width, double height = 720)
    {
        var environment = await DemoEnvironment.CreateAsync(
            seedDemoAccounts: true,
            Ct,
            beforeStart: services => services.GetRequiredService<ConfigurationUpdater>()
                .UpdateGeneralAsync(g => g with { NavigationLayout = layout }, Ct));
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow { Width = width, Height = height };
        window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (environment, viewModel, window);
    }

    private static async Task CloseAsync(DemoEnvironment environment, MainWindowViewModel viewModel, MainWindow window)
    {
        window.CloseForExit();
        viewModel.Dispose();
        await environment.DisposeAsync();
    }

    private static async Task SelectFirstAccountWithFoldersAsync(MainWindowViewModel viewModel)
    {
        var account = viewModel.AccountTabs.OfType<AccountNodeViewModel>().First(a => a.IsFolderTree);
        viewModel.SelectedTab = account;
        await account.FolderLoad;
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressCtrlTab(MainWindow window, bool shift)
    {
        var modifiers = shift ? RawInputModifiers.Control | RawInputModifiers.Shift : RawInputModifiers.Control;
        window.KeyPressQwerty(PhysicalKey.Tab, modifiers);
        window.KeyReleaseQwerty(PhysicalKey.Tab, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task The_tabs_layout_hides_the_tree_and_shows_the_tab_strip()
    {
        var (environment, viewModel, window) = await OpenAsync(NavigationLayout.Tabs, 1280);
        try
        {
            Assert.False(window.FindControl<TreeView>("NavigationTree")!.IsVisible);
            Assert.False(window.FindControl<GridSplitter>("NavigationSplitter")!.IsVisible);
            Assert.True(window.FindControl<Border>("AccountTabStrip")!.IsVisible);
            Assert.Equal(0, window.FindControl<Grid>("BodyGrid")!.ColumnDefinitions[0].ActualWidth);
            var tabs = window.FindControl<ListBox>("AccountTabList")!;
            Assert.Equal(viewModel.AccountTabs.Count, tabs.ItemCount);
            Assert.Same(viewModel.SelectedTab, tabs.SelectedItem);
            Assert.False(window.FindControl<ComboBox>("TabFolderBox")!.IsVisible);

            await SelectFirstAccountWithFoldersAsync(viewModel);

            var combo = window.FindControl<ComboBox>("TabFolderBox")!;
            Assert.True(combo.IsVisible);
            Assert.True(combo.ItemCount >= 2);
            Assert.Same(viewModel.SelectedTab, tabs.SelectedItem);
        }
        finally
        {
            await CloseAsync(environment, viewModel, window);
        }
    }

    [AvaloniaFact]
    public async Task Ctrl_tab_switches_account_tabs_only_in_the_tabs_layout()
    {
        var (environment, viewModel, window) = await OpenAsync(NavigationLayout.Tabs, 1280);
        try
        {
            window.FindControl<DataGrid>("MessageGrid")!.Focus();
            Assert.IsType<AllAccountsNodeViewModel>(viewModel.SelectedTab);

            PressCtrlTab(window, shift: false);
            Assert.Same(viewModel.AccountTabs[1], viewModel.SelectedTab);
            Assert.Same(viewModel.AccountTabs[1], viewModel.SelectedNode);
            PressCtrlTab(window, shift: false);
            Assert.Same(viewModel.AccountTabs[2], viewModel.SelectedTab);
            PressCtrlTab(window, shift: true);
            Assert.Same(viewModel.AccountTabs[1], viewModel.SelectedTab);
            PressCtrlTab(window, shift: true);
            PressCtrlTab(window, shift: true);
            Assert.Same(viewModel.AccountTabs[^1], viewModel.SelectedTab);

            // The side panel: Ctrl+Tab keeps its usual meaning and does not change the selection.
            var selected = viewModel.SelectedNode;
            viewModel.NavigationLayout = NavigationLayout.SidePanel;
            Dispatcher.UIThread.RunJobs();
            PressCtrlTab(window, shift: false);
            Assert.Same(selected, viewModel.SelectedNode);
        }
        finally
        {
            await CloseAsync(environment, viewModel, window);
        }
    }

    [AvaloniaFact]
    public async Task Switching_layouts_keeps_the_selection_and_the_tree_width()
    {
        var (environment, viewModel, window) = await OpenAsync(NavigationLayout.SidePanel, 1280);
        try
        {
            var body = window.FindControl<Grid>("BodyGrid")!;
            var treeWidth = body.ColumnDefinitions[0].ActualWidth;
            Assert.True(treeWidth > 0);
            var account = viewModel.Navigation.OfType<AccountNodeViewModel>().Last();
            viewModel.SelectedNode = account;

            viewModel.NavigationLayout = NavigationLayout.Tabs;
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
            Assert.Same(account, viewModel.SelectedTab);
            Assert.Same(account, window.FindControl<ListBox>("AccountTabList")!.SelectedItem);
            Assert.Equal(0, body.ColumnDefinitions[0].ActualWidth);
            Assert.Equal(treeWidth, window.CaptureUiPreferences(new UiPreferences()).NavigationPaneWidth);

            viewModel.NavigationLayout = NavigationLayout.SidePanel;
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
            Assert.Same(account, viewModel.SelectedNode);
            Assert.Equal(treeWidth, body.ColumnDefinitions[0].ActualWidth);
            Assert.True(window.FindControl<TreeView>("NavigationTree")!.IsVisible);
        }
        finally
        {
            await CloseAsync(environment, viewModel, window);
        }
    }

    [AvaloniaFact]
    public async Task A_narrow_window_keeps_the_tabs_on_one_scrollable_row()
    {
        var (environment, viewModel, window) = await OpenAsync(NavigationLayout.Tabs, 640);
        try
        {
            await SelectFirstAccountWithFoldersAsync(viewModel);
            window.CaptureRenderedFrame()?.Dispose();
            var tabs = window.FindControl<ListBox>("AccountTabList")!;
            var items = tabs.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Assert.Equal(viewModel.AccountTabs.Count, items.Count);

            // One row: every tab has the same top, and the strip is not taller than one tab.
            Assert.Single(items.Select(i => Math.Round(i.Bounds.Top)).Distinct());
            Assert.True(tabs.Bounds.Height < items[0].Bounds.Height * 1.8, $"strip {tabs.Bounds.Height}, tab {items[0].Bounds.Height}");

            // What does not fit scrolls horizontally instead of being cut off for good.
            var scroller = tabs.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(scroller.Extent.Width >= scroller.Viewport.Width);
            Assert.Equal(ScrollBarVisibility.Auto, scroller.HorizontalScrollBarVisibility);
            Assert.True(window.FindControl<ComboBox>("TabFolderBox")!.IsVisible);

            // The clipped side shows a chevron; the plain mouse wheel over the strip scrolls it sideways.
            Assert.True(scroller.Extent.Width > scroller.Viewport.Width, "the demo tabs should not fit at 640 px");
            scroller.Offset = scroller.Offset.WithX(0);
            Dispatcher.UIThread.RunJobs();
            var left = window.FindControl<Button>("TabScrollLeftButton")!;
            var right = window.FindControl<Button>("TabScrollRightButton")!;
            Assert.False(left.IsVisible);
            Assert.True(right.IsVisible);

            var point = tabs.TranslatePoint(new Avalonia.Point(tabs.Bounds.Width / 2, tabs.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(point, new Avalonia.Vector(0, -1));
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroller.Offset.X > 0, $"offset {scroller.Offset.X}");
            Assert.True(left.IsVisible);

            for (var i = 0; i < 20 && right.IsVisible; i++)
            {
                right.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Equal(scroller.Extent.Width - scroller.Viewport.Width, scroller.Offset.X, 1);
            Assert.False(right.IsVisible);

            for (var i = 0; i < 20 && left.IsVisible; i++)
            {
                left.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Equal(0, scroller.Offset.X, 1);
            Assert.False(left.IsVisible);
        }
        finally
        {
            await CloseAsync(environment, viewModel, window);
        }
    }

    [AvaloniaFact]
    public async Task The_saved_folder_is_restored_in_the_tabs_window()
    {
        var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        try
        {
            var accounts = await environment.Services.GetRequiredService<IAccountService>().GetAccountsAsync(Ct);
            var account = accounts.First(a => (a.View?.FolderDisplay ?? Core.Accounts.FolderDisplayMode.FolderTree) == Core.Accounts.FolderDisplayMode.FolderTree);
            await environment.Services.GetRequiredService<ConfigurationUpdater>().UpdateGeneralAsync(g => g with { NavigationLayout = NavigationLayout.Tabs }, Ct);
            await environment.Services.GetRequiredService<ConfigurationUpdater>().UpdateUiAsync(
                u => u with { SelectedNavigation = new NavigationSelection { AccountId = account.Id, FolderId = "inbox" } }, Ct);

            using var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
            await viewModel.InitializeAsync(Ct);
            await viewModel.FolderRestore;
            var window = new MainWindow { Width = 1280, Height = 720 };
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var folder = Assert.IsType<FolderNodeViewModel>(viewModel.SelectedNode);
                Assert.Equal("inbox", folder.FolderId);
                Assert.Equal(account.Id, viewModel.SelectedTab?.AccountId);
                Assert.Same(folder, (window.FindControl<ComboBox>("TabFolderBox")!.SelectedItem as TabFolderOption)?.Node);
            }
            finally
            {
                window.CloseForExit();
            }
        }
        finally
        {
            await environment.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task The_about_window_shows_the_product_and_the_notices_button()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var viewModel = environment.Services.GetRequiredService<AboutViewModel>();
        var window = new AboutWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(viewModel.Title, window.Title);
            Assert.Equal(ProductInfo.ProductName, window.FindControl<TextBlock>("ProductNameText")!.Text);
            Assert.Contains(ProductInfo.Version, window.FindControl<SelectableTextBlock>("VersionText")!.Text, StringComparison.Ordinal);
            Assert.True(window.FindControl<Button>("NoticesButton")!.IsVisible);
            Assert.Equal(ProductInfo.ProjectUrl is not null, window.FindControl<Button>("ProjectLinkButton")!.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    // ----- Screenshots ----------------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("en", "Dark", 1280)]
    [InlineData("cs", "Light", 800)]
    public async Task Main_window_with_account_tabs(string language, string theme, int width)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var (environment, viewModel, window) = await OpenAsync(NavigationLayout.Tabs, width);
        try
        {
            await SelectFirstAccountWithFoldersAsync(viewModel);
            var grid = window.FindControl<DataGrid>("MessageGrid")!;
            grid.SelectedIndex = 0;
            await ScreenshotTests.WaitForPreviewAsync(viewModel, grid);
            Assert.True(window.FindControl<ComboBox>("TabFolderBox")!.IsVisible);
            ScreenshotTests.Save(window, $"main-tabs-{language}-{theme.ToLowerInvariant()}-{width}");
        }
        finally
        {
            await CloseAsync(environment, viewModel, window);
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task About_window(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var window = new AboutWindow();
        window.Attach(environment.Services.GetRequiredService<AboutViewModel>());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"about-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Settings_updates_card(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;
        var viewModel = new SettingsViewModel(
            services.GetRequiredService<ConfigurationUpdater>(),
            services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            services.GetRequiredService<ILogger<SettingsViewModel>>());
        await viewModel.LoadAsync(Ct);
        // Rendered with the documented defaults (both off): the note says nothing checks yet.
        Assert.False(viewModel.CheckUpdatesAutomatically);
        Assert.False(viewModel.IncludePrereleaseUpdates);
        var window = new SettingsWindow { Height = 900 };
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("UpdatesCard")!.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"settings-updates-{language}-{theme.ToLowerInvariant()}");

        // The appearance card with the navigation layout option.
        window.FindControl<ComboBox>("NavigationLayoutBox")!.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        ScreenshotTests.Save(window, $"settings-navigation-layout-{language}-{theme.ToLowerInvariant()}");
        window.Close();
    }
}
