using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The question before a link is opened, and the option to skip it for links without a warning.</summary>
public sealed class OpenLinkTests : IDisposable
{
    private const string Safe = "https://example.org/page";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryConfigurationStore _store = new();
    private readonly IExternalLauncher _launcher = Substitute.For<IExternalLauncher>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly PreviewViewModel _preview;

    public OpenLinkTests()
    {
        _launcher.OpenUrlAsync(default!, default).ReturnsForAnyArgs(true);
        _preview = new PreviewViewModel(
            Substitute.For<IMailProviderRegistry>(),
            new SafeMessageReader(new LinkInspector(), TimeProvider.System, NullLogger<SafeMessageReader>.Instance),
            _launcher,
            _dialogs,
            TimeProvider.System,
            NullLogger.Instance,
            new ConfigurationUpdater(_store));
    }

    public void Dispose() => _preview.Dispose();

    [Theory]
    [InlineData(false, false, 0, true)]
    [InlineData(true, false, 1, true)]
    [InlineData(true, true, 1, false)]
    public async Task A_safe_link_asks_and_can_turn_the_question_off(bool confirmed, bool skip, int opened, bool asksLater)
    {
        _dialogs.ConfirmWithSkipAsync(default!, default!, default!, default!).ReturnsForAnyArgs((confirmed, skip));

        await _preview.OpenLinkAsync(Link(Safe, "Read more"));

        await _launcher.ReceivedWithAnyArgs(opened).OpenUrlAsync(default!, Ct);
        Assert.Equal(asksLater, _store.Current.General.ConfirmOpenLinks);
    }

    [Fact]
    public async Task With_the_question_off_only_a_link_without_a_warning_opens_at_once()
    {
        _store.Current = _store.Current with { General = new GeneralSettings { ConfirmOpenLinks = false } };

        await _preview.OpenLinkAsync(Link(Safe, "Read more"));
        await _launcher.ReceivedWithAnyArgs(1).OpenUrlAsync(default!, Ct);
        Assert.Empty(_dialogs.ReceivedCalls());

        var misleading = Link("https://evil.example.net/", "www.mybank.example");
        Assert.True(misleading.HasWarning);
        await _preview.OpenLinkAsync(misleading);
        await _dialogs.ReceivedWithAnyArgs(1).ConfirmAsync(default!, default!, default!, default);
        await _dialogs.DidNotReceiveWithAnyArgs().ConfirmWithSkipAsync(default!, default!, default!, default!);

        await _preview.OpenLinkAsync(Link("javascript:alert(1)", "x"));
        await _launcher.ReceivedWithAnyArgs(1).OpenUrlAsync(default!, Ct);
    }

    [Fact]
    public async Task An_open_settings_window_takes_over_the_choice_made_in_the_question()
    {
        var updater = new ConfigurationUpdater(_store);
        var settings = new SettingsViewModel(updater, Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await settings.LoadAsync(Ct);
        Assert.True(settings.ConfirmOpenLinks);

        settings.OnGeneralSettingsSavedElsewhere(await updater.UpdateGeneralAsync(g => g with { ConfirmOpenLinks = false }, Ct));

        Assert.False(settings.ConfirmOpenLinks);
        Assert.False(settings.HasUnsavedChanges);
        settings.OnGeneralSettingsSavedElsewhere(await updater.UpdateGeneralAsync(g => g with { ShowFormattedMessages = true }, Ct));
        Assert.True(settings.ShowFormattedMessages);
        Assert.False(settings.HasUnsavedChanges);
        settings.CompactMode = !settings.CompactMode;
        await settings.SaveCommand.ExecuteAsync(null);
        Assert.False(_store.Current.General.ConfirmOpenLinks);
        Assert.True(_store.Current.General.ShowFormattedMessages);

        settings.ShowFormattedMessages = false;
        settings.LoadRemotePictures = true;
        Assert.True(settings.HasUnsavedChanges);
        await settings.SaveCommand.ExecuteAsync(null);
        Assert.False(_store.Current.General.ShowFormattedMessages);
        Assert.True(_store.Current.General.LoadRemotePictures);
    }

    [AvaloniaFact]
    public void The_dialog_shows_an_unchecked_option()
    {
        var dialog = MessageDialog.CreateConfirmation(Strings.Link_ConfirmTitle, "https://example.org/page", Strings.Link_Open, isDestructive: false);
        dialog.ShowSkipOption(Strings.Link_SkipConfirmation);
        dialog.Show();
        var box = dialog.FindControl<CheckBox>("SkipBox")!;
        Assert.True(box.IsVisible);
        Assert.False(dialog.SkipInFuture);
        box.IsChecked = true;
        Assert.True(dialog.SkipInFuture);
        if (Headless.ScreenshotTests.Enabled)
        {
            Headless.ScreenshotTests.Save(dialog, "link-question");
        }

        dialog.Close();
    }

    private static LinkItemViewModel Link(string href, string text) =>
        new(new ExtractedLink(href, text, default, new LinkInspector().Inspect(href, text)), _ => Task.CompletedTask);
}
