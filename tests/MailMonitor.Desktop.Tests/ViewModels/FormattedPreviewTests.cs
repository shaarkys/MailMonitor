using Avalonia.Headless.XUnit;
using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Switching a message between text and the formatted view.</summary>
public sealed class FormattedPreviewTests : IDisposable
{
    private const string Html = "From: a@example.test\r\nContent-Type: text/html\r\n\r\n<p>Hello <a href='https://example.org/'>link</a></p>\r\n";
    private const string Text = "From: a@example.test\r\nContent-Type: text/plain\r\n\r\nHello\r\n";

    private readonly MainViewModelFixture _fixture = new(MainViewModelFixture.Account("A"));
    private readonly MainWindowViewModel _main;
    private readonly List<PreviewViewModel> _previews = [];
    private readonly IRemotePictureLoader _pictures = Substitute.For<IRemotePictureLoader>();
    private string _mime = Html;
    private bool _isJunk;

    public FormattedPreviewTests()
    {
        var provider = Substitute.For<IMailProvider>();
        provider.DownloadRawMessageAsync(Arg.Any<MessageKey>(), Arg.Any<Stream>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Stream>().WriteAsync(Encoding.UTF8.GetBytes(_mime)).AsTask());
        _fixture.Providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ => new MailProviderLease(provider));
        _fixture.Launcher.OpenUrlAsync(default!, default).ReturnsForAnyArgs(true);
        _fixture.AddMessage(_fixture.AccountList[0], "Hello");
        _main = _fixture.Create();
    }

    public void Dispose()
    {
        _previews.ForEach(p => p.Dispose());
        _main.Dispose();
    }

    private async Task<PreviewViewModel> ShowAsync(bool supported = true)
    {
        if (_main.Messages.Count == 0)
        {
            await _main.InitializeAsync(TestContext.Current.CancellationToken);
        }

        var preview = new PreviewViewModel(
            _fixture.Providers, new SafeMessageReader(new LinkInspector(), TimeProvider.System), _fixture.Launcher, _fixture.Dialogs,
            _fixture.Time, NullLogger.Instance, _fixture.Configuration, new FormattedViewOptions(supported, "unused"),
            _pictures, _ => Task.FromResult(!_isJunk));
        _previews.Add(preview);
        await preview.ShowAsync(_main.Messages[0], _fixture.AccountList[0]);
        return preview;
    }

    [Fact]
    public async Task Text_is_the_default_and_the_choice_is_remembered()
    {
        var preview = await ShowAsync();
        Assert.True(preview.CanShowFormatted);
        Assert.True(preview.IsTextVisible);
        Assert.False(preview.KeepsFormattedView);
        Assert.Contains(Strings.Preview_ConvertedFromHtml, preview.NoticeText, StringComparison.Ordinal);

        await preview.ToggleFormattedCommand.ExecuteAsync(null);
        Assert.True(preview.IsFormattedVisible);
        Assert.False(preview.IsTextVisible);
        Assert.Empty(preview.NoticeText);
        Assert.True(_fixture.ConfigurationStore.Current.General.ShowFormattedMessages);

        // Another window (or the next start) uses it as well.
        Assert.True((await ShowAsync()).IsFormattedVisible);

        // The setting applies to a message that is already shown.
        preview.ApplyShowFormatted(false);
        Assert.True(preview.IsTextVisible);
        preview.ApplyShowFormatted(true);
        Assert.True(preview.IsFormattedVisible);

        await preview.ToggleFormattedCommand.ExecuteAsync(null);
        Assert.True(preview.IsTextVisible);
        Assert.False((await ShowAsync()).IsFormattedVisible);
    }

    [Fact]
    public async Task A_text_message_and_a_computer_without_the_component_show_text()
    {
        _fixture.ConfigurationStore.Current = _fixture.ConfigurationStore.Current with { General = new() { ShowFormattedMessages = true } };
        var unsupported = await ShowAsync(supported: false);
        Assert.False(unsupported.CanShowFormatted);
        Assert.True(unsupported.IsTextVisible);

        _mime = Text;
        var text = await ShowAsync();
        Assert.False(text.CanShowFormatted);
        Assert.True(text.IsTextVisible);
        Assert.Empty(text.NoticeText);
    }

    [Fact]
    public async Task A_failed_view_falls_back_to_the_text_and_says_so()
    {
        var preview = await ShowAsync();
        await preview.ToggleFormattedCommand.ExecuteAsync(null);

        preview.OnFormattedViewFailed();

        Assert.True(preview.IsTextVisible);
        Assert.False(preview.KeepsFormattedView);
        Assert.Contains(Strings.Preview_FormattedFailed, preview.NoticeText, StringComparison.Ordinal);
        Assert.Contains("Hello", preview.Body, StringComparison.Ordinal);
        Assert.True(_fixture.ConfigurationStore.Current.General.ShowFormattedMessages);
    }

    [Fact]
    public async Task A_link_in_the_page_is_asked_about_and_other_addresses_are_ignored()
    {
        _fixture.Dialogs.ConfirmWithSkipAsync(default!, default!, default!, default!).ReturnsForAnyArgs((false, false));
        var preview = await ShowAsync();

        await preview.OpenFormattedLinkAsync(new Uri("https://example.org/"));
        await preview.OpenFormattedLinkAsync(new Uri("https://link.invalid/0"));
        Assert.Empty(_fixture.Dialogs.ReceivedCalls());

        await preview.OpenFormattedLinkAsync(new Uri(preview.Formatted!.LinkBase + "0"));
        await _fixture.Dialogs.ReceivedWithAnyArgs(1).ConfirmWithSkipAsync(default!, default!, default!, default!);
        await _fixture.Launcher.DidNotReceiveWithAnyArgs().OpenUrlAsync(default!, TestContext.Current.CancellationToken);
    }

    private const string Pictures = "From: a@example.test\r\nContent-Type: text/html\r\n\r\n<p>Hello</p><img src='https://p.example/a.png'>"
        + "<img src='https://p.example/b.png'><img src='https://p.example/a.png'>\r\n";

    private void Use(GeneralSettings general) =>
        _fixture.ConfigurationStore.Current = _fixture.ConfigurationStore.Current with { General = general };

    private int Downloads => _pictures.ReceivedCalls().Count();

    [AvaloniaFact] // several downloads finish on the UI thread, as in the application
    public async Task Pictures_are_loaded_only_after_a_click_and_the_sender_is_mentioned()
    {
        _mime = Pictures;
        _pictures.LoadAsync(new Uri("https://p.example/a.png"), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new RemotePictureData("image/png", [1, 2]));
        var preview = await ShowAsync();
        Assert.False(preview.CanLoadPictures); // text view
        await preview.ToggleFormattedCommand.ExecuteAsync(null);

        Assert.True(preview.CanLoadPictures);
        Assert.Contains(Strings.Preview_PicturesWarning, preview.BlockedResourcesText, StringComparison.Ordinal);
        Assert.Equal(0, Downloads);

        var shown = new List<LoadedPicture>();
        preview.PictureLoaded += (_, picture) => shown.Add(picture);
        await preview.LoadPicturesCommand.ExecuteAsync(null);

        Assert.Equal(2, Downloads); // the repeated picture only once
        Assert.Equal(2, shown.Count);
        Assert.Equal(shown, preview.LoadedPictures);
        Assert.False(preview.CanLoadPictures);
        Assert.Equal(UiCulture.Format(Strings.Preview_PicturesLoaded, 2, 3), preview.BlockedResourcesText);

        // The click counts for this message only.
        await preview.ShowAsync(_main.Messages[0], _fixture.AccountList[0]);
        Assert.Empty(preview.LoadedPictures);
        Assert.True(preview.CanLoadPictures);
        Assert.Equal(2, Downloads);
    }

    [AvaloniaFact] // several downloads finish on the UI thread, as in the application
    public async Task The_setting_loads_pictures_without_a_click_but_not_in_text_view_or_junk()
    {
        _mime = Pictures;
        _pictures.LoadAsync(default!, default, TestContext.Current.CancellationToken).ReturnsForAnyArgs(new RemotePictureData("image/png", [1]));
        Use(new() { LoadRemotePictures = true });
        await (await ShowAsync()).CurrentPictures;
        Assert.Equal(0, Downloads);

        Use(new() { LoadRemotePictures = true, ShowFormattedMessages = true });
        _isJunk = true;
        var junk = await ShowAsync();
        await junk.CurrentPictures;
        Assert.Equal(0, Downloads);
        Assert.True(junk.CanLoadPictures);

        _isJunk = false;
        var preview = await ShowAsync();
        await preview.CurrentPictures;
        Assert.Equal(3, preview.LoadedPictures.Count);
        Assert.Equal(2, Downloads);

        // Turned on while a message is shown.
        Use(new() { ShowFormattedMessages = true });
        var open = await ShowAsync();
        Assert.Empty(open.LoadedPictures);
        open.ApplyLoadRemotePictures(true);
        await open.CurrentPictures;
        Assert.Equal(3, open.LoadedPictures.Count);
    }

    [AvaloniaFact] // several downloads finish on the UI thread, as in the application
    public async Task Another_message_cancels_the_download_and_a_failure_is_shown()
    {
        _mime = Pictures;
        Use(new() { ShowFormattedMessages = true });
        var pending = new TaskCompletionSource<RemotePictureData?>();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pictures.LoadAsync(Arg.Any<Uri>(), Arg.Any<int>(), Arg.Do<CancellationToken>(t => started.TrySetResult(t))).Returns(pending.Task);
        var preview = await ShowAsync();
        var download = preview.LoadPicturesCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Preview_PicturesLoading, preview.BlockedResourcesText);
        var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await preview.ShowAsync(_main.Messages[0], _fixture.AccountList[0]);
        Assert.True(token.IsCancellationRequested);
        pending.SetResult(new RemotePictureData("image/png", [1]));
        await download;
        Assert.Empty(preview.LoadedPictures);
        Assert.True(preview.CanLoadPictures);

        _pictures.LoadAsync(default!, default, TestContext.Current.CancellationToken).ReturnsForAnyArgs((RemotePictureData?)null);
        await preview.LoadPicturesCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Preview_PicturesFailed, preview.BlockedResourcesText);
    }

    [Fact]
    public async Task Junk_and_unknown_folders_do_not_allow_automatic_pictures()
    {
        var account = _fixture.AccountList[0];
        var provider = Substitute.For<IMailProvider>();
        provider.GetFoldersAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new MailProviderException(ProviderErrorCategory.Network, "x"));
        _fixture.Providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ => new MailProviderLease(provider));
        _fixture.AddMessage(account, "inbox", folderId: "INBOX");
        _fixture.AddMessage(account, "junk", folderId: "Spam");
        _fixture.AddMessage(account, "other", folderId: "Work");
        await _main.InitializeAsync(TestContext.Current.CancellationToken);
        Task<bool> Allowed(string subject) => _main.AllowsAutomaticPicturesAsync(_main.Messages.Single(m => m.Subject == subject));

        Assert.True(await Allowed("inbox"));
        Assert.False(await Allowed("other")); // the folder list is not available
        Assert.False(await Allowed("Hello")); // no folder known

        provider.GetFoldersAsync(Arg.Any<CancellationToken>()).Returns([new MailFolder("Spam", "Spam", FolderRole.Junk, FolderKind.Folder), new MailFolder("Work", "Work", FolderRole.None, FolderKind.Folder)]);
        Assert.True(await Allowed("other"));
        Assert.False(await Allowed("junk"));

        // Created on the server later: the list is loaded again, and an unknown folder is never trusted.
        _fixture.AddMessage(account, "below junk", folderId: "Spam/2026");
        _fixture.AddMessage(account, "unknown", folderId: "Gone");
        provider.GetFoldersAsync(Arg.Any<CancellationToken>()).Returns(
            [new MailFolder("Spam", "Spam", FolderRole.Junk, FolderKind.Folder), new MailFolder("Spam/2026", "2026", FolderRole.None, FolderKind.Folder, "Spam")]);
        Assert.False(await _main.AllowsAutomaticPicturesAsync(Row("below junk", "Spam/2026")));
        Assert.False(await _main.AllowsAutomaticPicturesAsync(Row("unknown", "Gone")));
        provider.GetFoldersAsync(Arg.Any<CancellationToken>()).Returns([]);
        Assert.False(await _main.AllowsAutomaticPicturesAsync(Row("unknown", "Gone")));

        MessageRowViewModel Row(string subject, string folder) => new(
            _fixture.Messages.Single(m => m.Summary.Subject == subject && m.Summary.FolderIds[0] == folder), "A", AccountColorBrushes.Neutral, TimeZoneInfo.Utc, null, null);
    }

    [Fact]
    public async Task Repeated_pictures_count_towards_the_total_size()
    {
        _mime = "From: a@example.test\r\nContent-Type: text/html\r\n\r\n" + string.Concat(Enumerable.Repeat("<img src='https://p.example/a.png'>\r\n", 50));
        _pictures.LoadAsync(default!, default, TestContext.Current.CancellationToken).ReturnsForAnyArgs(new RemotePictureData("image/png", new byte[5 * 1024 * 1024]));
        Use(new() { ShowFormattedMessages = true });
        var preview = await ShowAsync();
        await preview.LoadPicturesCommand.ExecuteAsync(null);
        Assert.Equal(4, preview.LoadedPictures.Count);
        Assert.Equal(1, Downloads);
    }
}
