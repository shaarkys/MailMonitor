using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The account-colour style option, its preview and the "save changes?" prompt of the settings window.</summary>
public sealed class SettingsAppearanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryConfigurationStore _store = new();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();

    [Fact]
    public async Task The_account_colour_style_is_loaded_and_saved()
    {
        _store.Current = _store.Current with { General = _store.Current.General with { AccountColorStyle = MessageListAccountColorStyle.LeftBorder } };
        GeneralSettings? applied = null;
        var vm = Create(s => applied = s);
        await vm.LoadAsync(Ct);
        Assert.Equal(MessageListAccountColorStyle.LeftBorder, vm.SelectedAccountColorStyle.Value);
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedAccountColorStyle = vm.AccountColorStyleOptions.Single(o => o.Value == MessageListAccountColorStyle.RowTint);
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(MessageListAccountColorStyle.RowTint, _store.Current.General.AccountColorStyle);
        Assert.Equal(MessageListAccountColorStyle.RowTint, applied?.AccountColorStyle);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public void The_style_options_are_all_localized_in_a_stable_order()
    {
        var vm = Create();

        Assert.Equal(
            [MessageListAccountColorStyle.Stripe, MessageListAccountColorStyle.RowTint, MessageListAccountColorStyle.LeftBorder, MessageListAccountColorStyle.None],
            vm.AccountColorStyleOptions.Select(o => o.Value));
        Assert.All(vm.AccountColorStyleOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
        Assert.Equal(Strings.Settings_AccountColorStyle_Stripe, vm.AccountColorStyleOptions[0].Label);
    }

    [Theory]
    [InlineData(MessageListAccountColorStyle.Stripe, true, false, false)]
    [InlineData(MessageListAccountColorStyle.RowTint, true, false, true)]
    [InlineData(MessageListAccountColorStyle.LeftBorder, false, true, false)]
    [InlineData(MessageListAccountColorStyle.None, false, false, false)]
    public void The_preview_follows_the_selected_style(MessageListAccountColorStyle style, bool stripe, bool edge, bool tint)
    {
        var vm = Create();

        vm.SelectedAccountColorStyle = vm.AccountColorStyleOptions.Single(o => o.Value == style);

        Assert.Equal(3, vm.PreviewRows.Count);
        Assert.Equal(stripe, vm.PreviewShowsStripe);
        Assert.Equal(edge, vm.PreviewShowsEdge);
        Assert.All(vm.PreviewRows, r => Assert.Equal(tint, r.RowBackground is not null));
        Assert.All(vm.PreviewRows, r => Assert.Equal(edge ? 3 : 0, r.EdgeThickness.Left));
        Assert.All(vm.PreviewRows, r => Assert.Equal(stripe, r.ShowStripe));
    }

    [Fact]
    public void The_preview_tint_follows_the_theme()
    {
        var vm = Create();
        vm.SelectedAccountColorStyle = vm.AccountColorStyleOptions.Single(o => o.Value == MessageListAccountColorStyle.RowTint);
        var light = vm.PreviewRows[0].RowBackground;

        vm.IsDarkTheme = true;

        Assert.NotEqual(light, vm.PreviewRows[0].RowBackground);
    }

    [Fact]
    public async Task Closing_without_edits_does_not_ask()
    {
        var vm = Create();
        await vm.LoadAsync(Ct);
        vm.IsDarkTheme = true; // the theme of the window is not a setting

        Assert.False(vm.HasUnsavedChanges);
        Assert.True(await vm.ConfirmCloseAsync());
        await _dialogs.DidNotReceiveWithAnyArgs().AskUnsavedChangesAsync(default!, default!);
    }

    [Theory]
    [InlineData(0, false, false)] // Cancel
    [InlineData(2, true, false)] // Don't save
    [InlineData(1, true, true)] // Save
    public async Task Closing_with_edits_asks_and_follows_the_answer(int choice, bool closes, bool saved)
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs((UnsavedChangesChoice)choice);
        var vm = Create();
        await vm.LoadAsync(Ct);
        vm.CompactMode = !vm.CompactMode;
        var savedEvents = 0;
        vm.Saved += (_, _) => savedEvents++;

        Assert.Equal(closes, await vm.ConfirmCloseAsync());

        await _dialogs.Received(1).AskUnsavedChangesAsync(Strings.Unsaved_Title, Strings.Settings_UnsavedMessage);
        Assert.Equal(saved ? 1 : 0, _store.SaveCount);
        Assert.Equal(0, savedEvents); // the window is already closing: Saved must not close it a second time
    }

    [Fact]
    public async Task Save_from_the_prompt_with_invalid_values_keeps_the_window_open()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var vm = Create();
        await vm.LoadAsync(Ct);
        vm.MaxConcurrentSyncsValue = 0;

        Assert.False(await vm.ConfirmCloseAsync());

        Assert.True(vm.HasError);
        Assert.Equal(0, _store.SaveCount);
        Assert.True(vm.HasUnsavedChanges);
    }

    private SettingsViewModel Create(Action<GeneralSettings>? applyLive = null) => new(
        new ConfigurationUpdater(_store),
        Substitute.For<ISyncCoordinator>(),
        applyLive ?? (_ => { }),
        NullLogger<SettingsViewModel>.Instance,
        dialogs: _dialogs);
}
