using System.Diagnostics;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Updates;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// Help > About (product name, version, environment, notices, optional project link), Help > Check for updates and the
/// Settings > Updates preferences. Updates are an option only: nothing checks, downloads or opens a network connection.
/// </summary>
public sealed class AboutAndUpdatesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mm-about-" + Guid.NewGuid().ToString("N"));
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IExternalLauncher _launcher = Substitute.For<IExternalLauncher>();
    private readonly IPlatformInfo _platform = Substitute.For<IPlatformInfo>();

    public AboutAndUpdatesTests()
    {
        Directory.CreateDirectory(_directory);
        _platform.OperatingSystem.Returns("TestOS 1.0");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string NoticesPath => Path.Combine(_directory, AboutViewModel.ThirdPartyNoticesFileName);

    private AboutViewModel CreateAbout(string? projectUrl = null, bool portable = false) =>
        new(Path.Combine(_directory, "data"), portable, _platform, _dialogs, _launcher, NullLogger<AboutViewModel>.Instance, NoticesPath, projectUrl);

    [Fact]
    public void About_shows_the_configured_product_name_version_and_environment()
    {
        var vm = CreateAbout();

        Assert.Equal(ProductInfo.ProductName, vm.ProductName);
        Assert.False(string.IsNullOrWhiteSpace(vm.ProductName));
        Assert.Contains(vm.ProductName, vm.Title, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(vm.Version));
        Assert.Contains(vm.Version, vm.VersionText, StringComparison.Ordinal);
        Assert.DoesNotContain("+", vm.Version, StringComparison.Ordinal);
        Assert.Contains("TestOS 1.0", vm.OperatingSystemText, StringComparison.Ordinal);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, vm.RuntimeText, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(_directory, "data"), vm.DataFolder);
        Assert.False(string.IsNullOrWhiteSpace(vm.DataFolderModeText));
        Assert.Contains("MIT", vm.LicenseText, StringComparison.Ordinal);
        using var main = new MainViewModelFixture().Create();
        Assert.Contains(vm.ProductName, main.AboutMenuText, StringComparison.Ordinal);
    }

    [Fact]
    public void The_source_revision_is_shown_when_the_build_embedded_one()
    {
        var vm = CreateAbout();

        // This build runs inside the Git work tree, so the Desktop project embedded the commit (SourceRevisionId).
        if (vm.SourceRevision is { } revision)
        {
            Assert.Contains(AboutViewModel.ShortRevision(revision), vm.VersionText, StringComparison.Ordinal);
            Assert.True(AboutViewModel.ShortRevision(revision).Length <= 12);
        }
        else
        {
            Assert.DoesNotContain("(", vm.VersionText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Portable_and_standard_data_folders_are_named()
    {
        Assert.NotEqual(CreateAbout(portable: true).DataFolderModeText, CreateAbout(portable: false).DataFolderModeText);
    }

    [Fact]
    public async Task The_notices_button_exists_only_when_the_file_is_shipped_and_shows_it_in_the_text_viewer()
    {
        Assert.False(CreateAbout().HasThirdPartyNotices);

        await File.WriteAllTextAsync(NoticesPath, "# Third-party notices\nExample component - MIT", Ct);
        var vm = CreateAbout();
        Assert.True(vm.HasThirdPartyNotices);

        await vm.ShowThirdPartyNoticesCommand.ExecuteAsync(null);

        await _dialogs.Received(1).ShowTextAsync(Arg.Any<string>(), Arg.Is<string>(t => t.Contains("Example component", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Notices_removed_after_opening_report_an_error_instead_of_throwing()
    {
        await File.WriteAllTextAsync(NoticesPath, "notices", Ct);
        var vm = CreateAbout();
        File.Delete(NoticesPath);

        await vm.ShowThirdPartyNoticesCommand.ExecuteAsync(null);

        Assert.True(vm.HasStatus);
        await _dialogs.DidNotReceiveWithAnyArgs().ShowTextAsync(default!, default!);
    }

    [Fact]
    public void The_shipped_notices_file_is_copied_next_to_the_application()
    {
        // The Desktop project copies THIRD-PARTY-NOTICES.md to its output; the test project's output contains the app.
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, AboutViewModel.ThirdPartyNoticesFileName)));
        Assert.StartsWith("MIT License", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LICENSE.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_build_names_the_project_website_and_keeps_the_commit_out_of_the_product_version()
    {
        Assert.NotNull(AboutViewModel.ParseProjectUrl(ProductInfo.ProjectUrl));
        var file = FileVersionInfo.GetVersionInfo(typeof(ProductInfo).Assembly.Location);
        Assert.Equal(ProductInfo.Version, file.ProductVersion);
        Assert.Equal(ProductInfo.ProductName, file.ProductName);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs")]
    public void The_licence_is_named_in_every_language(string culture) =>
        Assert.Contains(
            "MIT",
            MailMonitor.Desktop.Resources.Strings.ResourceManager.GetString("About_License", System.Globalization.CultureInfo.GetCultureInfo(culture)),
            StringComparison.Ordinal);

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///C:/Windows", false)]
    [InlineData("ftp://example.org/", false)]
    [InlineData("not a url", false)]
    [InlineData("https://example.org/project", true)]
    [InlineData("http://example.org/", true)]
    public void The_project_link_is_shown_only_for_http_and_https(string? url, bool shown)
    {
        var vm = CreateAbout(url);

        Assert.Equal(shown, vm.HasProjectUrl);
        Assert.Equal(shown, vm.ProjectUrlText.Length > 0);
    }

    [Fact]
    public async Task The_project_link_opens_only_on_request_through_the_safe_launcher()
    {
        _launcher.OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        var vm = CreateAbout("https://example.org/project");
        await _launcher.DidNotReceiveWithAnyArgs().OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());

        await vm.OpenProjectUrlCommand.ExecuteAsync(null);

        await _launcher.Received(1).OpenUrlAsync(new Uri("https://example.org/project"), Arg.Any<CancellationToken>());
        Assert.True(vm.HasStatus);
    }

    [Fact]
    public async Task Help_about_opens_the_about_window()
    {
        var fixture = new MainViewModelFixture();
        using var vm = fixture.Create();

        await vm.OpenAboutCommand.ExecuteAsync(null);

        await fixture.Navigator.Received(1).ShowAboutAsync();
    }

    [Fact]
    public async Task Check_for_updates_shows_the_changes_and_opens_the_download_page_only_on_request()
    {
        Assert.True(SemanticVersion.TryParse("9.8.7", out var version));
        var page = new Uri("https://github.com/o/r/releases/tag/v9.8.7");
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, new AvailableUpdate(version, page, "Fixed things")));
        var fixture = new MainViewModelFixture();
        using var monitor = new UpdateMonitor(checker, fixture.Configuration, fixture.Time, NullLogger<UpdateMonitor>.Instance);
        fixture.Updates = monitor;
        fixture.Launcher.OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        using var vm = fixture.Create();
        Assert.False(vm.HasUpdate);
        await checker.DidNotReceiveWithAnyArgs().CheckAsync(false, Arg.Any<CancellationToken>());

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        await fixture.Dialogs.Received(1).ConfirmAsync(
            Arg.Any<string>(),
            Arg.Is<string>(m => m.Contains("9.8.7", StringComparison.Ordinal) && m.Contains(ProductInfo.Version, StringComparison.Ordinal) && m.Contains("Fixed things", StringComparison.Ordinal)),
            Arg.Any<string>(),
            false);
        await fixture.Launcher.DidNotReceiveWithAnyArgs().OpenUrlAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
        Assert.Contains("9.8.7", vm.UpdateText, StringComparison.Ordinal);

        fixture.Dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(true);
        await vm.ShowAvailableUpdateCommand.ExecuteAsync(null);
        await fixture.Launcher.Received(1).OpenUrlAsync(page, Arg.Any<CancellationToken>());
        await checker.ReceivedWithAnyArgs(1).CheckAsync(false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(UpdateCheckStatus.UpToDate)]
    [InlineData(UpdateCheckStatus.NetworkError)]
    [InlineData(UpdateCheckStatus.ServerError)]
    [InlineData(UpdateCheckStatus.NotSupported)]
    public async Task Check_for_updates_says_what_happened(UpdateCheckStatus status)
    {
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new UpdateCheckResult(status));
        var fixture = new MainViewModelFixture();
        using var monitor = new UpdateMonitor(checker, fixture.Configuration, fixture.Time, NullLogger<UpdateMonitor>.Instance);
        fixture.Updates = monitor;
        using var vm = fixture.Create();

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);

        var expected = status switch
        {
            UpdateCheckStatus.UpToDate => Strings.Updates_UpToDate,
            UpdateCheckStatus.NetworkError => Strings.Updates_NetworkError,
            UpdateCheckStatus.ServerError => Strings.Updates_ServerError,
            _ => Strings.Updates_NotSupported,
        };
        await fixture.Dialogs.Received(1).ShowMessageAsync(Strings.Updates_Title, UiCulture.Format(expected, ProductInfo.ProductName, ProductInfo.Version));
        Assert.False(vm.HasUpdate);
    }

    [Fact]
    public async Task Update_preferences_round_trip_through_the_settings_window_without_any_network_request()
    {
        var store = new InMemoryConfigurationStore();
        using var updater = new ConfigurationUpdater(store);
        using var recorder = new HttpRequestRecorder();
        var vm = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        Assert.False(vm.CheckUpdatesAutomatically);
        Assert.False(vm.IncludePrereleaseUpdates);
        Assert.False(string.IsNullOrWhiteSpace(vm.UpdateSourceText));
        Assert.False(vm.HasUnsavedChanges);

        vm.CheckUpdatesAutomatically = true;
        vm.IncludePrereleaseUpdates = true;
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasUnsavedChanges);
        Assert.True(store.Current.Updates.CheckAutomatically);
        Assert.True(store.Current.Updates.IncludePrereleases);
        Assert.Equal(UpdateSettings.GitHubReleasesSource, store.Current.Updates.Source);

        var reloaded = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await reloaded.LoadAsync(Ct);
        Assert.True(reloaded.CheckUpdatesAutomatically);
        Assert.True(reloaded.IncludePrereleaseUpdates);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task The_navigation_layout_is_edited_in_settings_and_applied_live()
    {
        var store = new InMemoryConfigurationStore();
        using var updater = new ConfigurationUpdater(store);
        GeneralSettings? applied = null;
        var vm = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), s => applied = s, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        Assert.Equal(NavigationLayout.SidePanel, vm.SelectedNavigationLayout.Value);
        Assert.Equal(2, vm.NavigationLayoutOptions.Count);
        Assert.All(vm.NavigationLayoutOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));

        vm.SelectedNavigationLayout = vm.NavigationLayoutOptions.Single(o => o.Value == NavigationLayout.Tabs);
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(NavigationLayout.Tabs, store.Current.General.NavigationLayout);
        Assert.Equal(NavigationLayout.Tabs, applied?.NavigationLayout);
    }

    [Fact]
    public async Task Saving_the_settings_window_does_not_revert_a_layout_chosen_from_the_view_menu()
    {
        var store = new InMemoryConfigurationStore();
        using var updater = new ConfigurationUpdater(store);
        GeneralSettings? applied = null;
        var vm = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), s => applied = s, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        Assert.Equal(NavigationLayout.SidePanel, vm.SelectedNavigationLayout.Value);

        // View > Account tabs while the (non-modal) settings window is open; the shell does not forward the event here.
        await updater.UpdateGeneralAsync(g => g with { NavigationLayout = NavigationLayout.Tabs }, Ct);
        vm.CompactMode = !vm.CompactMode;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(NavigationLayout.Tabs, store.Current.General.NavigationLayout);
        Assert.Equal(NavigationLayout.Tabs, applied?.NavigationLayout);
    }

    [Fact]
    public async Task The_settings_window_follows_a_layout_saved_elsewhere_unless_edited_there()
    {
        var store = new InMemoryConfigurationStore();
        using var updater = new ConfigurationUpdater(store);
        var vm = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        vm.CompactMode = !vm.CompactMode;

        var saved = await updater.UpdateGeneralAsync(g => g with { NavigationLayout = NavigationLayout.Tabs }, Ct);
        vm.OnGeneralSettingsSavedElsewhere(saved);

        Assert.Equal(NavigationLayout.Tabs, vm.SelectedNavigationLayout.Value);
        Assert.True(vm.HasUnsavedChanges); // the compact-mode edit is kept

        // Picking the side panel here again is a real change and is saved.
        vm.SelectedNavigationLayout = vm.NavigationLayoutOptions.Single(o => o.Value == NavigationLayout.SidePanel);
        var other = await updater.UpdateGeneralAsync(g => g with { NavigationLayout = NavigationLayout.Tabs }, Ct);
        vm.OnGeneralSettingsSavedElsewhere(other);
        Assert.Equal(NavigationLayout.SidePanel, vm.SelectedNavigationLayout.Value);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(NavigationLayout.SidePanel, store.Current.General.NavigationLayout);

        vm.CompactMode = !vm.CompactMode;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(NavigationLayout.SidePanel, store.Current.General.NavigationLayout);
    }

    [Fact]
    public void No_desktop_type_holds_an_http_client()
    {
        // The update check lives in the infrastructure project: no view model or service of the desktop shell owns an HTTP client
        // (OAuth and mail traffic live in the provider and authentication projects).
        var offenders = typeof(AboutViewModel).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(f => typeof(HttpMessageInvoker).IsAssignableFrom(f.FieldType))
                .Select(f => t.FullName + "." + f.Name))
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>Records every outgoing HttpClient request of this process (System.Net.Http diagnostics) while it lives.</summary>
    private sealed class HttpRequestRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly IDisposable _subscription;
        private readonly List<IDisposable> _listeners = [];

        public HttpRequestRecorder() => _subscription = DiagnosticListener.AllListeners.Subscribe(this);

        public List<string> Requests { get; } = [];

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "HttpHandlerDiagnosticListener")
            {
                lock (_listeners)
                {
                    _listeners.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.Contains("Request", StringComparison.Ordinal) || value.Key.EndsWith(".Start", StringComparison.Ordinal))
            {
                lock (Requests)
                {
                    Requests.Add(value.Key);
                }
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            _subscription.Dispose();
            lock (_listeners)
            {
                _listeners.ForEach(l => l.Dispose());
            }
        }
    }
}
