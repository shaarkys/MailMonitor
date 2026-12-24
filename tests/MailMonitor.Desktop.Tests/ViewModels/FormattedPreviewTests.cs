using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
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

/// <summary>Switching a message between text and the formatted view.</summary>
public sealed class FormattedPreviewTests : IDisposable
{
    private const string Html = "From: a@example.test\r\nContent-Type: text/html\r\n\r\n<p>Hello <a href='https://example.org/'>link</a></p>\r\n";
    private const string Text = "From: a@example.test\r\nContent-Type: text/plain\r\n\r\nHello\r\n";

    private readonly MainViewModelFixture _fixture = new(MainViewModelFixture.Account("A"));
    private readonly MainWindowViewModel _main;
    private readonly List<PreviewViewModel> _previews = [];
    private string _mime = Html;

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
            _fixture.Time, NullLogger.Instance, _fixture.Configuration, new FormattedViewOptions(supported, "unused"));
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
}
