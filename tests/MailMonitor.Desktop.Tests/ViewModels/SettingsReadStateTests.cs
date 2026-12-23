using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Settings > Reading (mark read on view) and Notifications (tray count).</summary>
public sealed class SettingsReadStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryConfigurationStore _store = new();

    [Fact]
    public async Task Defaults_are_local_marking_on_preview_and_the_new_count_in_the_tray()
    {
        var vm = Create();
        await vm.LoadAsync(Ct);

        Assert.Equal(MarkReadOnViewMode.PreviewAndWindow, vm.SelectedMarkReadOnView.Value);
        Assert.False(vm.MarkReadOnServerOnView);
        Assert.True(vm.CanMarkReadOnServer);
        Assert.Equal(TrayCountMode.New, vm.SelectedTrayCountMode.Value);
        Assert.Equal(3, vm.MarkReadOnViewOptions.Count);
        Assert.Equal(4, vm.TrayCountModeOptions.Count);
        Assert.All(vm.MarkReadOnViewOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
        Assert.All(vm.TrayCountModeOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
    }

    [Fact]
    public async Task Reading_and_tray_options_are_loaded_and_saved()
    {
        _store.Current = _store.Current with
        {
            General = _store.Current.General with
            {
                MarkReadOnView = MarkReadOnViewMode.MessageWindow,
                MarkReadOnServerOnView = true,
                TrayCountMode = TrayCountMode.Unread,
            },
        };
        GeneralSettings? applied = null;
        var vm = Create(s => applied = s);
        await vm.LoadAsync(Ct);
        Assert.Equal(MarkReadOnViewMode.MessageWindow, vm.SelectedMarkReadOnView.Value);
        Assert.True(vm.MarkReadOnServerOnView);
        Assert.Equal(TrayCountMode.Unread, vm.SelectedTrayCountMode.Value);
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedMarkReadOnView = vm.MarkReadOnViewOptions.Single(o => o.Value == MarkReadOnViewMode.Never);
        Assert.False(vm.CanMarkReadOnServer);
        vm.MarkReadOnServerOnView = false;
        vm.SelectedTrayCountMode = vm.TrayCountModeOptions.Single(o => o.Value == TrayCountMode.NewAndUnread);
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(MarkReadOnViewMode.Never, _store.Current.General.MarkReadOnView);
        Assert.False(_store.Current.General.MarkReadOnServerOnView);
        Assert.Equal(TrayCountMode.NewAndUnread, _store.Current.General.TrayCountMode);
        Assert.Equal(TrayCountMode.NewAndUnread, applied?.TrayCountMode);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Deleting_defaults_are_immediate_with_both_confirmations()
    {
        var vm = Create();
        await vm.LoadAsync(Ct);

        Assert.Equal(DeleteMode.Immediate, vm.SelectedDeleteMode.Value);
        Assert.True(vm.ConfirmMoveToTrash);
        Assert.True(vm.ConfirmPermanentDelete);
        Assert.Equal(2, vm.DeleteModeOptions.Count);
        Assert.All(vm.DeleteModeOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
    }

    [Fact]
    public async Task Deleting_options_are_loaded_and_saved()
    {
        _store.Current = _store.Current with
        {
            General = _store.Current.General with { DeleteMode = DeleteMode.MarkForDeletion, ConfirmMoveToTrash = false },
        };
        GeneralSettings? applied = null;
        var vm = Create(s => applied = s);
        await vm.LoadAsync(Ct);
        Assert.Equal(DeleteMode.MarkForDeletion, vm.SelectedDeleteMode.Value);
        Assert.False(vm.ConfirmMoveToTrash);
        Assert.True(vm.ConfirmPermanentDelete);
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedDeleteMode = vm.DeleteModeOptions.Single(o => o.Value == DeleteMode.Immediate);
        vm.ConfirmMoveToTrash = true;
        vm.ConfirmPermanentDelete = false;
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(DeleteMode.Immediate, _store.Current.General.DeleteMode);
        Assert.True(_store.Current.General.ConfirmMoveToTrash);
        Assert.False(_store.Current.General.ConfirmPermanentDelete);
        Assert.False(applied?.ConfirmPermanentDelete);
        Assert.False(vm.HasUnsavedChanges);
    }

    private SettingsViewModel Create(Action<GeneralSettings>? applyLive = null) => new(
        new ConfigurationUpdater(_store),
        Substitute.For<ISyncCoordinator>(),
        applyLive ?? (_ => { }),
        NullLogger<SettingsViewModel>.Instance,
        dialogs: Substitute.For<IDialogService>());
}
