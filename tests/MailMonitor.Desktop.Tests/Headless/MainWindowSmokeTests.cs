using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Composition;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Smoke tests with the real composition (mock provider, SQLite cache and JSON configuration in a
/// temporary directory, volatile secret store) rendered by the headless Avalonia platform.
/// </summary>
public sealed class MainWindowSmokeTests
{
    [AvaloniaFact]
    public async Task Main_window_opens_with_demo_data()
    {
        var root = Directory.CreateTempSubdirectory("mm-headless-");
        var provider = BuildServices(root.FullName);
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        MainWindow? window = null;
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await provider.GetRequiredService<IMailboxCache>().InitializeAsync(cancellationToken);
            var created = await DemoAccountSeeder.SeedIfEmptyAsync(provider.GetRequiredService<IAccountService>(), cancellationToken);
            Assert.Equal(3, created);

            foreach (var service in hostedServices)
            {
                await service.StartAsync(cancellationToken);
            }

            await provider.GetRequiredService<ISyncCoordinator>().RefreshAsync(null, cancellationToken);

            var viewModel = provider.GetRequiredService<MainWindowViewModel>();
            await viewModel.InitializeAsync(cancellationToken);
            window = new MainWindow();
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewModel.HasNoAccounts);
            Assert.NotEmpty(viewModel.Messages);
            Assert.Equal(4, viewModel.Navigation.Count);
            var grid = window.FindControl<DataGrid>("MessageGrid");
            Assert.NotNull(grid);
            Assert.NotNull(grid.ItemsSource);
            Assert.True(grid.IsVisible);
        }
        finally
        {
            window?.CloseForExit();
            foreach (var service in hostedServices)
            {
                await service.StopAsync(CancellationToken.None);
            }

            await provider.DisposeAsync();
            TryDelete(root);
        }
    }

    [AvaloniaFact]
    public async Task Layout_of_a_window_that_was_never_shown_is_kept_unchanged()
    {
        var basis = new UiPreferences
        {
            WindowWidth = 1234,
            WindowHeight = 777,
            WindowX = 40,
            WindowY = 60,
            WindowMaximized = true,
            NavigationPaneWidth = 300,
            PreviewPaneHeight = 250,
            Columns =
            [
                new ColumnLayout("Account", 0, 140, true),
                new ColumnLayout("Subject", 1, 400, true),
                new ColumnLayout("Size", 2, 90, true),
                new ColumnLayout("SenderAddress", 3, 210, false),
            ],
            SortColumn = "Size",
            SortDescending = false,
        };
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.ConfigurationStore.Current = new AppConfiguration { Ui = basis };
        using var viewModel = fixture.Create();
        await viewModel.InitializeAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow();
        window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });

        // Started in the tray and exited from there: the window is never shown.
        var captured = window.CaptureUiPreferences(viewModel.InitialUiPreferences);

        Assert.Equal(basis, captured);
        window.CloseForExit();
    }

    [AvaloniaFact]
    public async Task Shown_window_keeps_stored_widths_of_hidden_columns_and_accepts_lowercase_ids()
    {
        var basis = new UiPreferences
        {
            Columns = [new ColumnLayout("senderaddress", 3, 210, false), new ColumnLayout("size", 2, 95, true)],
            SortColumn = "size",
            SortDescending = false,
        };
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "Hello");
        fixture.ConfigurationStore.Current = new AppConfiguration { Ui = basis };
        using var viewModel = fixture.Create();
        await viewModel.InitializeAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow();
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var captured = window.CaptureUiPreferences(viewModel.InitialUiPreferences);

            Assert.Equal(ProductInfo.ProductName, window.Title);
            Assert.Equal("Size", captured.SortColumn);
            Assert.False(captured.SortDescending);
            var hidden = Assert.Single(captured.Columns, c => c.Id == "SenderAddress");
            Assert.False(hidden.IsVisible);
            Assert.Equal(210, hidden.Width);
            Assert.All(captured.Columns, c => Assert.True(c.Width >= 16, $"{c.Id} width {c.Width}"));
            Assert.True(captured.NavigationPaneWidth > 0);
        }
        finally
        {
            window.CloseForExit();
        }
    }

    [AvaloniaFact]
    public void Glyph_columns_have_descriptive_names()
    {
        var window = new MainWindow();
        var grid = window.FindControl<DataGrid>("MessageGrid")!;

        var read = grid.Columns.Single(c => Equals(c.Tag, "Read"));
        var header = Assert.IsType<Panel>(read.Header);
        var icon = Assert.IsType<PathIcon>(Assert.Single(header.Children));

        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Column_Read_Name, MainWindow.ColumnName(read));
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Column_Read_Name, Avalonia.Automation.AutomationProperties.GetName(header));
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Column_Read_Name, ToolTip.GetTip(header));
        Assert.NotNull(icon.Data);
        Assert.Equal(
            MailMonitor.Desktop.Resources.Strings.Column_Subject,
            MainWindow.ColumnName(grid.Columns.Single(c => Equals(c.Tag, "Subject"))));
    }

    [AvaloniaFact]
    public void Theme_switch_changes_the_window_variant()
    {
        var application = Avalonia.Application.Current!;
        var previous = application.RequestedThemeVariant;
        var window = new Window { Content = new TextBlock { Text = "x" } };
        try
        {
            window.Show();
            var themes = new ThemeManager(application);

            themes.ApplyTheme(ThemePreference.Dark);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);

            themes.ApplyTheme(ThemePreference.Light);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);

            themes.ApplyDensity(compact: true);
            Assert.True(application.TryGetResource(ThemeManager.AppFontSizeResource, ThemeVariant.Light, out var fontSize));
            Assert.Equal(12d, Assert.IsType<double>(fontSize));
        }
        finally
        {
            window.Close();
            application.RequestedThemeVariant = previous;
            new ThemeManager(application).ApplyDensity(compact: false);
        }
    }

    private static ServiceProvider BuildServices(string root)
    {
        string Dir(string name) => Path.Combine(root, name);
        var paths = new AppPaths("MailMonitorTest", root, isPortable: true, Dir("Config"), Dir("Storage"), Dir("Logs"), Dir("Secrets"));
        paths.EnsureCreated();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMailMonitorDesktop(paths);
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddSingleton(Substitute.For<IDialogService>());
        services.AddSingleton(Substitute.For<IClipboardService>());
        services.AddSingleton(Substitute.For<IWindowNavigator>());
        return services.BuildServiceProvider();
    }

    private static void TryDelete(DirectoryInfo directory)
    {
        try
        {
            directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // SQLite may release its file a moment later; a leftover temp directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }
}
