using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Settings > Notifications (popup) and Settings > Window (autostart).</summary>
public sealed class SettingsNotificationAndAutoStartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryConfigurationStore _store = new();
    private readonly IAutoStartService _autoStart = Substitute.For<IAutoStartService>();
    private readonly INotificationTester _tester = Substitute.For<INotificationTester>();
    private readonly ISystemDoNotDisturb _systemDnd = Substitute.For<ISystemDoNotDisturb>();
    private AutoStartStatus _status = new(AutoStartState.Off);

    public SettingsNotificationAndAutoStartTests()
    {
        _autoStart.IsSupported.Returns(true);
        _autoStart.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(_status));
        _autoStart.SetEnabledAsync(Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _status = new AutoStartStatus(call.ArgAt<bool>(0) ? AutoStartState.On : AutoStartState.Off, call.ArgAt<bool>(1));
            return Task.FromResult(_status);
        });
    }

    [Fact]
    public async Task Popup_defaults_and_changes_are_loaded_and_saved()
    {
        var vm = await LoadAsync();
        Assert.Equal(NotificationPopupMode.Desktop, vm.SelectedNotificationPopup.Value);
        Assert.Equal(10, vm.SelectedPopupSeconds.Value);
        Assert.Equal([5, 10, 20, 30, 0], vm.PopupSecondsOptions.Select(o => o.Value));
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedPopupSeconds = vm.PopupSecondsOptions[^1];
        vm.SelectedNotificationPopup = vm.NotificationPopupOptions.Single(o => o.Value == NotificationPopupMode.InWindow);
        Assert.True(vm.HasUnsavedChanges);
        Assert.False(vm.CanChoosePopupSeconds);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(NotificationPopupMode.InWindow, _store.Current.General.NotificationPopup);
        Assert.Equal(0, _store.Current.General.NotificationPopupSeconds);
    }

    [Fact]
    public async Task The_sound_is_chosen_played_and_saved()
    {
        _tester.SupportsSound.Returns(true);
        var vm = await LoadAsync();
        Assert.Equal("mail", vm.SelectedSound.Value);
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedSound = vm.NotificationSoundOptions.Single(o => o.Value == "reminder");
        vm.PlaySoundCommand.Execute(null);
        _tester.Received(1).PlaySound("reminder");
        Assert.True(vm.HasUnsavedChanges);

        vm.SelectedSound = vm.NotificationSoundOptions.Single(o => o.Value == "");
        Assert.False(vm.PlaySoundCommand.CanExecute(null));
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("", _store.Current.General.DefaultSoundName);
        Assert.Equal("", (await LoadAsync()).SelectedSound.Value);
    }

    [Fact]
    public async Task Hold_back_options_are_on_by_default_saved_and_follow_each_other()
    {
        _systemDnd.IsSupported.Returns(true);
        var vm = await LoadAsync();
        Assert.True(vm is { PopupRespectsFullScreen: true, PopupRespectsSystemDoNotDisturb: true, PopupSummaryAfterwards: true });
        Assert.True(vm is { CanFollowSystemDoNotDisturb: true, CanShowSummaryAfterwards: true, HasUnsavedChanges: false });

        vm.PopupRespectsFullScreen = false;
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.CanShowSummaryAfterwards);
        vm.PopupRespectsSystemDoNotDisturb = false;
        Assert.False(vm.CanShowSummaryAfterwards);
        vm.PopupSummaryAfterwards = false;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(_store.Current.General is
        {
            NotificationPopupRespectsFullScreen: false,
            NotificationPopupRespectsSystemDoNotDisturb: false,
            NotificationPopupSummaryAfterwards: false,
        });
    }

    [Fact]
    public async Task Without_system_support_the_option_is_disabled_and_its_value_kept()
    {
        var vm = await LoadAsync();
        Assert.False(vm.CanFollowSystemDoNotDisturb);
        vm.PopupRespectsFullScreen = false;
        Assert.False(vm.CanShowSummaryAfterwards);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(_store.Current.General.NotificationPopupRespectsSystemDoNotDisturb);
    }

    [Fact]
    public async Task A_custom_display_time_from_the_file_is_kept()
    {
        SetGeneral(g => g with { NotificationPopupSeconds = 15 });
        var vm = await LoadAsync();

        Assert.Equal(15, vm.SelectedPopupSeconds.Value);
        Assert.Equal([5, 10, 15, 20, 30, 0], vm.PopupSecondsOptions.Select(o => o.Value));
        vm.CompactMode = !vm.CompactMode;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(15, _store.Current.General.NotificationPopupSeconds);
    }

    [Fact]
    public async Task The_test_button_uses_the_unsaved_values_and_follows_the_options()
    {
        var vm = await LoadAsync();
        vm.SelectedPopupSeconds = vm.PopupSecondsOptions[0];
        vm.HideNotificationDetails = true;

        vm.TestNotificationCommand.Execute(null);

        _tester.Received(1).ShowTest(NotificationPopupMode.Desktop, 5, true);
        Assert.Equal(0, _store.SaveCount);

        vm.SelectedNotificationPopup = vm.NotificationPopupOptions.Single(o => o.Value == NotificationPopupMode.None);
        Assert.False(vm.TestNotificationCommand.CanExecute(null));
        vm.SelectedNotificationPopup = vm.NotificationPopupOptions[0];
        Assert.True(vm.TestNotificationCommand.CanExecute(null));
        vm.NotificationsEnabled = false;
        Assert.False(vm.TestNotificationCommand.CanExecute(null));
    }

    [Fact]
    public async Task Autostart_is_written_only_on_save_and_only_when_changed()
    {
        var vm = await LoadAsync();
        Assert.False(vm.StartWithSystem);
        Assert.True(vm.StartWithSystemMinimized); // the suggestion for a new entry

        vm.CompactMode = !vm.CompactMode;
        await vm.SaveCommand.ExecuteAsync(null);
        await _autoStart.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);

        vm.StartWithSystem = true;
        Assert.True(vm.HasUnsavedChanges);
        await _autoStart.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);
        await vm.SaveCommand.ExecuteAsync(null);

        await _autoStart.Received(1).SetEnabledAsync(true, true, Arg.Any<CancellationToken>());
        Assert.True(_store.Current.General.StartWithOperatingSystem);
        Assert.False(vm.HasUnsavedChanges);

        vm.StartWithSystemMinimized = false;
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);
        await _autoStart.Received(1).SetEnabledAsync(true, false, Arg.Any<CancellationToken>());

        vm.StartWithSystem = false;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(_store.Current.General.StartWithOperatingSystem);
    }

    [Fact]
    public async Task Start_minimized_covers_autostart_too_and_keeps_the_own_choice()
    {
        _status = new AutoStartStatus(AutoStartState.On, StartsMinimized: false);
        var vm = await LoadAsync();
        Assert.False(vm.AutoStartsMinimized);
        Assert.True(vm.CanChooseAutoStartMinimized);
        Assert.False(vm.ShowAutoStartMinimizedNote);

        vm.StartMinimized = true;
        Assert.True(vm.AutoStartsMinimized);
        Assert.False(vm.CanChooseAutoStartMinimized);
        Assert.True(vm.ShowAutoStartMinimizedNote);
        vm.AutoStartsMinimized = true; // what a binding may write back
        await vm.SaveCommand.ExecuteAsync(null);
        await _autoStart.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);

        vm.StartMinimized = false;
        Assert.False(vm.AutoStartsMinimized);
        vm.AutoStartsMinimized = true;
        Assert.True(vm.StartWithSystemMinimized);
        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task The_checkbox_shows_the_registration_not_the_stored_setting()
    {
        SetGeneral(g => g with { StartWithOperatingSystem = true });
        var vm = await LoadAsync();

        Assert.False(vm.StartWithSystem);
        Assert.False(vm.HasUnsavedChanges);

        _status = new AutoStartStatus(AutoStartState.On, StartsMinimized: false);
        SetGeneral(g => g with { StartWithOperatingSystem = false });
        vm = await LoadAsync();
        Assert.True(vm.StartWithSystem);
        Assert.False(vm.StartWithSystemMinimized);
    }

    [Fact]
    public async Task A_failed_change_is_reported_and_the_real_state_is_shown()
    {
        _autoStart.SetEnabledAsync(Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).ThrowsAsync(new UnauthorizedAccessException());
        var vm = await LoadAsync();
        var closed = false;
        vm.Saved += (_, _) => closed = true;
        vm.StartWithSystem = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Settings_AutoStart_ChangeFailed, vm.ErrorText);
        Assert.False(vm.StartWithSystem);
        Assert.False(closed);
        Assert.Equal(0, _store.SaveCount);
        Assert.False(_store.Current.General.StartWithOperatingSystem);
    }

    [Fact]
    public async Task An_entry_that_stays_off_after_enabling_is_a_failure()
    {
        _autoStart.SetEnabledAsync(Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AutoStartStatus(AutoStartState.Off)));
        var vm = await LoadAsync();
        vm.StartWithSystem = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Settings_AutoStart_ChangeFailed, vm.ErrorText);
        Assert.False(vm.StartWithSystem);
    }

    [Fact]
    public async Task An_entry_disabled_by_windows_is_saved_but_reported()
    {
        _autoStart.SetEnabledAsync(Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AutoStartStatus(AutoStartState.DisabledBySystem, true)));
        var vm = await LoadAsync();
        var closed = false;
        vm.Saved += (_, _) => closed = true;
        vm.StartWithSystem = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.StartWithSystem);
        Assert.Equal(Strings.Settings_AutoStart_DisabledBySystem, vm.AutoStartNote);
        Assert.Equal(Strings.Settings_AutoStart_DisabledBySystem, vm.ErrorText);
        Assert.False(closed);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(1, _store.SaveCount);

        // Nothing about autostart changed: a second Save closes the window.
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(closed);
    }

    [Fact]
    public async Task Another_registered_copy_is_named_and_left_alone()
    {
        SetGeneral(g => g with { StartWithOperatingSystem = true });
        _status = new AutoStartStatus(AutoStartState.OtherExecutable, true, @"D:\other\MailMonitor.exe");
        var vm = await LoadAsync();

        Assert.False(vm.StartWithSystem);
        Assert.Contains(@"D:\other\MailMonitor.exe", vm.AutoStartNote, StringComparison.Ordinal);
        vm.CompactMode = !vm.CompactMode;
        await vm.SaveCommand.ExecuteAsync(null);

        await _autoStart.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);
        Assert.True(_store.Current.General.StartWithOperatingSystem);
    }

    [Fact]
    public async Task An_unreadable_state_disables_the_option()
    {
        _autoStart.GetStatusAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new IOException());
        var vm = await LoadAsync();

        Assert.False(vm.CanChangeAutoStart);
        Assert.Equal(Strings.Settings_AutoStart_ReadFailed, vm.AutoStartNote);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Unsupported_autostart_is_hidden_and_never_called()
    {
        _autoStart.IsSupported.Returns(false);
        var vm = await LoadAsync();

        Assert.False(vm.IsAutoStartSupported);
        await vm.SaveCommand.ExecuteAsync(null);
        await _autoStart.DidNotReceiveWithAnyArgs().GetStatusAsync(Ct);
        await _autoStart.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);
    }

    private void SetGeneral(Func<GeneralSettings, GeneralSettings> change) =>
        _store.Current = _store.Current with { General = change(_store.Current.General) };

    private async Task<SettingsViewModel> LoadAsync()
    {
        var vm = new SettingsViewModel(
            new ConfigurationUpdater(_store),
            Substitute.For<ISyncCoordinator>(),
            _ => { },
            NullLogger<SettingsViewModel>.Instance,
            dialogs: Substitute.For<IDialogService>(),
            autoStart: _autoStart,
            notificationTester: _tester,
            systemDoNotDisturb: _systemDnd);
        await vm.LoadAsync(Ct);
        return vm;
    }
}
