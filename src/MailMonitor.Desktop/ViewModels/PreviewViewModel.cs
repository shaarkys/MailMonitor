using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Views;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>
/// Safe preview of one message, as text or (when the user chose it) formatted. The raw MIME is downloaded through the provider into a
/// capped memory buffer and rendered only via <see cref="SafeMessageReader"/>: HTML only as
/// rebuilt by the sanitizer and shown in the isolated <see cref="FormattedMessageView"/>, pictures from the internet only when the user allowed them, attachments listed but never opened, links shown with their real destination.
/// </summary>
internal sealed partial class PreviewViewModel : ObservableObject, IDisposable
{
    /// <summary>Largest message (raw MIME) the preview downloads.</summary>
    public const long MaxPreviewBytes = 10 * 1024 * 1024;

    private const int MaxPictures = 100;
    private const int MaxPictureBytes = 5 * 1024 * 1024;
    private const int MaxAllPicturesBytes = 20 * 1024 * 1024;
    private const int ParallelPictures = 6;

    private readonly IRemotePictureLoader? _pictureLoader;
    private readonly Func<MessageRowViewModel, Task<bool>>? _allowsAutomaticPictures;
    private readonly List<LoadedPicture> _loadedPictures = [];
    private readonly IMailProviderRegistry _providers;
    private readonly SafeMessageReader _reader;
    private readonly IExternalLauncher _launcher;
    private readonly IDialogService _dialogs;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConfigurationUpdater _configuration;
    private CancellationTokenSource? _loadCancellation;
    private SafeMessageView? _view;
    private bool _viewFullDownload;
    private bool _formattedFailed;
    private bool _automaticPictures;
    private MessageRowViewModel? _row;

    public PreviewViewModel(
        IMailProviderRegistry providers,
        SafeMessageReader reader,
        IExternalLauncher launcher,
        IDialogService dialogs,
        TimeProvider timeProvider,
        ILogger logger,
        ConfigurationUpdater configuration,
        FormattedViewOptions? formattedView = null,
        IRemotePictureLoader? pictureLoader = null,
        Func<MessageRowViewModel, Task<bool>>? allowsAutomaticPictures = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configuration);
        _configuration = configuration;
        _pictureLoader = pictureLoader;
        _allowsAutomaticPictures = allowsAutomaticPictures;
        FormattedOptions = formattedView is { IsSupported: true } ? formattedView : null;
        _providers = providers;
        _reader = reader;
        _launcher = launcher;
        _dialogs = dialogs;
        _time = timeProvider;
        _logger = logger;
        PlaceholderText = Strings.Preview_SelectMessage;
    }

    public ObservableCollection<AttachmentItemViewModel> Attachments { get; } = [];

    public ObservableCollection<LinkItemViewModel> Links { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage), nameof(KeepsFormattedView))]
    public partial string? PlaceholderText { get; set; }

    public bool HasMessage => PlaceholderText is null;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string From { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string To { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subject { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Body { get; set; } = string.Empty;

    /// <summary>Null when the formatted view cannot be used on this computer.</summary>
    public FormattedViewOptions? FormattedOptions { get; private set; }

    /// <summary>The formatted body of the shown message, if it has one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowFormatted), nameof(IsFormattedVisible), nameof(IsTextVisible))]
    public partial FormattedMessage? Formatted { get; private set; }

    /// <summary>The user's choice (kept in the settings); a message without HTML is always shown as text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormattedVisible), nameof(IsTextVisible), nameof(KeepsFormattedView))]
    public partial bool ShowFormatted { get; private set; }

    public bool CanShowFormatted => FormattedOptions is not null && Formatted is not null;

    public bool IsFormattedVisible => ShowFormatted && CanShowFormatted;

    public bool IsTextVisible => !IsFormattedVisible;

    /// <summary>The browser component stays alive between two messages, but not without a message or in text mode.</summary>
    public bool KeepsFormattedView => ShowFormatted && HasMessage && FormattedOptions is not null;

    [RelayCommand]
    private async Task ToggleFormattedAsync()
    {
        ShowFormatted = !ShowFormatted;
        OnFormattedChanged();
        var value = ShowFormatted;
        try
        {
            await _configuration.UpdateGeneralAsync(g => g with { ShowFormattedMessages = value }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreviewLog.SettingFailed(_logger, ex.GetType().Name);
        }
    }

    /// <summary>Takes over the choice made in the settings or in another window.</summary>
    internal void ApplyShowFormatted(bool value)
    {
        if (FormattedOptions is not null && ShowFormatted != value)
        {
            ShowFormatted = value;
            OnFormattedChanged();
        }
    }

    /// <summary>Takes over the setting for pictures from the internet; turning it off does not remove shown pictures.</summary>
    internal void ApplyLoadRemotePictures(bool value)
    {
        _automaticPictures = value;
        StartAutomaticPictures();
    }

    private void OnFormattedChanged()
    {
        UpdateNotice();
        UpdatePictureState();
        StartAutomaticPictures();
    }

    // ----- Pictures from the internet (ADR 0018) -----------------------------------------------

    /// <summary>Raised on the UI thread for every picture added to <see cref="LoadedPictures"/>.</summary>
    public event EventHandler<LoadedPicture>? PictureLoaded;

    /// <summary>The downloaded pictures of the shown message.</summary>
    public IReadOnlyList<LoadedPicture> LoadedPictures => _loadedPictures;

    /// <summary>The most recent picture download (for tests).</summary>
    public Task CurrentPictures { get; private set; } = Task.CompletedTask;

    private PictureState Pictures
    {
        get;
        set
        {
            field = value;
            UpdatePictureState();
        }
    }

    /// <summary>The formatted message refers to pictures that were not requested yet.</summary>
    public bool CanLoadPictures =>
        _pictureLoader is not null && IsFormattedVisible && Pictures == PictureState.NotRequested && Formatted is { RemotePictures.Count: > 0 };

    /// <summary>The user's click: only for the shown message.</summary>
    [RelayCommand(CanExecute = nameof(CanLoadPictures))]
    private Task LoadPicturesAsync()
    {
        if (CanLoadPictures && _loadCancellation is { } cancellation)
        {
            Pictures = PictureState.Loading;
            CurrentPictures = DownloadPicturesAsync(_pictureLoader!, Formatted!.RemotePictures, cancellation.Token);
        }

        return CurrentPictures;
    }

    private void StartAutomaticPictures()
    {
        if (_automaticPictures && CanLoadPictures && _row is { } row && _loadCancellation is { } cancellation)
        {
            CurrentPictures = LoadAutomaticallyAsync(row, cancellation.Token);
        }
    }

    private async Task LoadAutomaticallyAsync(MessageRowViewModel row, CancellationToken cancellationToken)
    {
        // Loading in a junk folder would confirm the address to the sender.
        var allowed = _allowsAutomaticPictures is null || await _allowsAutomaticPictures(row).ConfigureAwait(true);
        if (allowed && _automaticPictures && !cancellationToken.IsCancellationRequested && CanLoadPictures)
        {
            await LoadPicturesAsync().ConfigureAwait(true);
        }
    }

    private async Task DownloadPicturesAsync(IRemotePictureLoader loader, IReadOnlyList<RemotePicture> pictures, CancellationToken cancellationToken)
    {
        var bytes = 0;
        using var slots = new SemaphoreSlim(ParallelPictures);
        try
        {
            // The same picture is often used several times.
            await Task.WhenAll(pictures.GroupBy(p => p.Address).Take(MaxPictures).Select(LoadGroupAsync)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreviewLog.PicturesFailed(_logger, ex.GetType().Name);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            Pictures = PictureState.Done;
        }

        // Runs on the UI thread except for the download itself.
        async Task LoadGroupAsync(IGrouping<Uri, RemotePicture> group)
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                var limit = Math.Min(MaxPictureBytes, MaxAllPicturesBytes - bytes);
                var data = limit <= 0
                    ? null
                    : await Task.Run(() => loader.LoadAsync(group.Key, limit, cancellationToken), cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var target in group)
                {
                    // Every use counts: each one is embedded in the page.
                    if (data is null || bytes + data.Data.Length > MaxAllPicturesBytes)
                    {
                        return;
                    }

                    bytes += data.Data.Length;
                    var picture = new LoadedPicture(target, data);
                    _loadedPictures.Add(picture);
                    PictureLoaded?.Invoke(this, picture);
                }
            }
            finally
            {
                slots.Release();
            }
        }
    }

    private void UpdatePictureState()
    {
        OnPropertyChanged(nameof(CanLoadPictures));
        LoadPicturesCommand.NotifyCanExecuteChanged();
        if (_view is not { BlockedRemoteResources: > 0 and var blocked })
        {
            BlockedResourcesText = string.Empty;
            return;
        }

        BlockedResourcesText = Pictures switch
        {
            PictureState.Loading => Strings.Preview_PicturesLoading,
            PictureState.Done when _loadedPictures.Count > 0 =>
                UiCulture.Format(Strings.Preview_PicturesLoaded, _loadedPictures.Count, Formatted?.RemotePictures.Count ?? 0),
            PictureState.Done => Strings.Preview_PicturesFailed,
            _ => UiCulture.FormatCount(nameof(Strings.Preview_BlockedResources_One)[..^4], blocked)
                + (CanLoadPictures ? ". " + Strings.Preview_PicturesWarning : string.Empty),
        };
    }

    /// <summary>Falls back to the text; the stored choice is kept.</summary>
    internal void OnFormattedViewFailed()
    {
        PreviewLog.FormattedViewFailed(_logger);
        FormattedOptions = null;
        _formattedFailed = true;
        OnPropertyChanged(nameof(CanShowFormatted));
        OnPropertyChanged(nameof(IsFormattedVisible));
        OnPropertyChanged(nameof(IsTextVisible));
        OnPropertyChanged(nameof(KeepsFormattedView));
        UpdateNotice();
        UpdatePictureState();
    }

    /// <summary>A click in the formatted view: the same checks and question as for the link list.</summary>
    internal Task OpenFormattedLinkAsync(Uri address) =>
        Formatted?.TryGetLink(address) is { } link ? OpenLinkAsync(new LinkItemViewModel(link, OpenLinkAsync)) : Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string NoticeText { get; set; } = string.Empty;

    public bool HasNotice => NoticeText.Length > 0;

    /// <summary>"Rules: A, B" for the shown message (local rule annotation); empty when no rule matched.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRuleInfo))]
    public partial string RuleMatchesText { get; private set; } = string.Empty;

    /// <summary>Tooltip of the rule line: the matched rule names, one per line.</summary>
    [ObservableProperty]
    public partial string? RuleMatchesToolTip { get; private set; }

    /// <summary>Categories assigned by rules (chips).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRuleInfo))]
    public partial IReadOnlyList<string> RuleCategories { get; private set; } = [];

    /// <summary>The rule highlight colour of the shown message, if any.</summary>
    [ObservableProperty]
    public partial Avalonia.Media.IBrush? RuleHighlightBrush { get; private set; }

    public bool HasRuleInfo => RuleMatchesText.Length > 0 || RuleCategories.Count > 0;

    /// <summary>Shows the rule annotation of <paramref name="row"/> (also after the list was reloaded, without reloading the body).</summary>
    public void ApplyRuleInfo(MessageRowViewModel? row)
    {
        var names = row?.Message.Local.MatchedRules
            .Select(r => DisplayTextSanitizer.CleanSingleLine(r, 100))
            .Where(r => r.Length > 0)
            .ToList() ?? [];
        RuleMatchesText = names.Count == 0 ? string.Empty : UiCulture.Format(Strings.Preview_RuleMatches, string.Join(", ", names));
        RuleMatchesToolTip = names.Count == 0 ? null : string.Join(Environment.NewLine, names);
        RuleCategories = row?.Categories ?? [];
        RuleHighlightBrush = row?.HighlightBrush;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBlockedResources))]
    public partial string BlockedResourcesText { get; set; } = string.Empty;

    public bool HasBlockedResources => BlockedResourcesText.Length > 0;

    public bool HasAttachments => Attachments.Count > 0;

    public bool HasLinks => Links.Count > 0;

    public bool HasSidePanel => HasAttachments || HasLinks;

    /// <summary>The most recent load (for tests).</summary>
    public Task CurrentLoad { get; private set; } = Task.CompletedTask;

    public void Clear(string? placeholder = null)
    {
        CancelLoad();
        ResetContent();
        PlaceholderText = placeholder ?? Strings.Preview_SelectMessage;
    }

    /// <summary>Loads the preview for <paramref name="row"/>; a newer call cancels an older one.</summary>
    public Task ShowAsync(MessageRowViewModel row, AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(account);
        CancelLoad();
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        CurrentLoad = LoadAsync(row, account, cancellation.Token);
        return CurrentLoad;
    }

    public void Dispose() => CancelLoad();

    private void CancelLoad()
    {
        if (_loadCancellation is { } previous)
        {
            previous.Cancel();
            previous.Dispose();
            _loadCancellation = null;
        }
    }

    private void ResetContent()
    {
        From = To = Subject = DateText = Body = NoticeText = BlockedResourcesText = string.Empty;
        _view = null;
        _row = null;
        _loadedPictures.Clear();
        Formatted = null;
        Pictures = PictureState.NotRequested;
        ApplyRuleInfo(null);
        Attachments.Clear();
        Links.Clear();
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasLinks));
        OnPropertyChanged(nameof(HasSidePanel));
    }

    private async Task LoadAsync(MessageRowViewModel row, AccountSettings account, CancellationToken cancellationToken)
    {
        ResetContent();
        PlaceholderText = null;
        IsLoading = true;
        From = row.SenderName;
        Subject = row.Subject;
        DateText = row.ReceivedText;
        ApplyRuleInfo(row);
        var fullDownload = account.Protocol == MailProtocol.Pop3;
        if (fullDownload)
        {
            // POP3 has no partial fetch: the whole message is downloaded (up to MaxPreviewBytes).
            NoticeText = Strings.Preview_Pop3FullDownload;
        }

        try
        {
            if (FormattedOptions is not null)
            {
                var (formatted, pictures) = await ReadingChoicesAsync().ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                ShowFormatted = formatted;
                _automaticPictures = pictures;
            }

            var view = await Task.Run(() => DownloadAndReadAsync(row, account, cancellationToken), cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            _row = row;
            Apply(view, fullDownload);
            StartAutomaticPictures();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreviewLog.LoadFailed(_logger, row.Key.AccountId, ex.GetType().Name, (ex as MailProviderException)?.Category);
            Body = string.Empty;
            NoticeText = fullDownload ? Strings.Preview_Pop3FullDownload + " " + DescribeFailure(ex) : DescribeFailure(ex);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    private async Task<SafeMessageView> DownloadAndReadAsync(MessageRowViewModel row, AccountSettings account, CancellationToken cancellationToken)
    {
        await using var buffer = new LimitedMemoryStream(MaxPreviewBytes);
        using (var lease = _providers.AcquireProvider(account))
        {
            await lease.Provider.DownloadRawMessageAsync(row.Key, buffer, MaxPreviewBytes, cancellationToken).ConfigureAwait(false);
        }

        buffer.Position = 0;
        return await _reader.ReadAsync(buffer, SafeReadOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    private void Apply(SafeMessageView view, bool fullDownload)
    {
        if (view.From.Length > 0)
        {
            From = DisplayTextSanitizer.CleanSingleLine(view.From, 500);
        }

        To = DisplayTextSanitizer.CleanSingleLine(view.To, 1000);
        if (view.Subject.Length > 0)
        {
            Subject = DisplayTextSanitizer.CleanSingleLine(view.Subject, 1000);
        }

        if (view.DateUtc is { } date)
        {
            DateText = DisplayFormat.LocalDateTime(date, _time.LocalTimeZone);
        }

        Body = view.BodySource == BodySource.None ? Strings.Preview_NoTextBody : view.PlainText;

        _view = view;
        _viewFullDownload = fullDownload;
        Formatted = view.Formatted;
        UpdateNotice();
        UpdatePictureState();

        foreach (var attachment in view.Attachments)
        {
            Attachments.Add(new AttachmentItemViewModel(attachment));
        }

        foreach (var link in view.Links)
        {
            Links.Add(new LinkItemViewModel(link, OpenLinkAsync));
        }

        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasLinks));
        OnPropertyChanged(nameof(HasSidePanel));
    }

    private void UpdateNotice()
    {
        if (_view is not { } view)
        {
            return;
        }

        var notices = new List<string>();
        if (_viewFullDownload)
        {
            notices.Add(Strings.Preview_Pop3FullDownload);
        }

        if (IsFormattedVisible)
        {
            if (view.Formatted is { OmittedImages: > 0 and var omitted })
            {
                notices.Add(UiCulture.Format(Strings.Preview_OmittedImages, omitted));
            }
        }
        else
        {
            if (view.BodySource == BodySource.ConvertedFromHtml)
            {
                notices.Add(Strings.Preview_ConvertedFromHtml);
            }

            if (ShowFormatted && view.HasHtml)
            {
                notices.Add(_formattedFailed ? Strings.Preview_FormattedFailed : Strings.Preview_FormattedTooLarge);
            }
        }

        if (view.Truncated)
        {
            notices.Add(Strings.Preview_Truncated);
        }

        NoticeText = string.Join(" ", notices);
    }

    private async Task<(bool Formatted, bool Pictures)> ReadingChoicesAsync()
    {
        try
        {
            var general = (await _configuration.LoadAsync(CancellationToken.None).ConfigureAwait(true)).General;
            return (general.ShowFormattedMessages, general.LoadRemotePictures);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreviewLog.SettingFailed(_logger, ex.GetType().Name);
            return (ShowFormatted, false);
        }
    }

    private static string DescribeFailure(Exception ex) => ex switch
    {
        MessageTooLargeException => Strings.Preview_Error_TooLarge,
        MailProviderException { Category: ProviderErrorCategory.LimitExceeded } => Strings.Preview_Error_TooLarge,
        MailProviderException { Category: ProviderErrorCategory.NotFound } => Strings.Preview_Error_NotFound,
        MailProviderException provider => UiCulture.Format(Strings.Preview_Error_Provider, provider.Category),
        MessageProcessingTimeoutException => Strings.Preview_Error_Timeout,
        _ => Strings.Preview_Error_Generic,
    };

    /// <summary>
    /// Opening a link needs a confirmation that shows the full destination. The user can turn that off for links without a
    /// warning; the link list still shows where they lead. A link with a warning always asks.
    /// </summary>
    internal async Task OpenLinkAsync(LinkItemViewModel link)
    {
        ArgumentNullException.ThrowIfNull(link);
        var inspection = link.Inspection;
        if (!link.CanOpen || inspection.Uri is not { } uri)
        {
            return;
        }

        var canSkip = inspection.Verdict == LinkVerdict.Allowed;
        if ((!canSkip || await IsConfirmationWantedAsync().ConfigureAwait(true)) && !await ConfirmLinkAsync(link, canSkip).ConfigureAwait(true))
        {
            return;
        }

        if (!await _launcher.OpenUrlAsync(uri, CancellationToken.None).ConfigureAwait(true))
        {
            await _dialogs.ShowMessageAsync(Strings.Link_ConfirmTitle, Strings.Link_OpenFailed).ConfigureAwait(true);
        }
    }

    private async Task<bool> IsConfirmationWantedAsync()
    {
        try
        {
            return (await _configuration.LoadAsync(CancellationToken.None).ConfigureAwait(true)).General.ConfirmOpenLinks;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreviewLog.SettingFailed(_logger, ex.GetType().Name);
            return true;
        }
    }

    private async Task<bool> ConfirmLinkAsync(LinkItemViewModel link, bool canSkip)
    {
        var inspection = link.Inspection;
        var message = UiCulture.Format(
            Strings.Link_ConfirmMessage,
            inspection.SafeDisplayUrl,
            inspection.DisplayHostAscii,
            inspection.DisplayHostUnicode,
            link.RisksText.Length > 0 ? link.RisksText : Strings.Common_None);
        if (!canSkip)
        {
            return await _dialogs.ConfirmAsync(Strings.Link_ConfirmTitle, message, Strings.Link_Open, isDestructive: false).ConfigureAwait(true);
        }

        var (confirmed, skipInFuture) = await _dialogs
            .ConfirmWithSkipAsync(Strings.Link_ConfirmTitle, message, Strings.Link_Open, Strings.Link_SkipConfirmation).ConfigureAwait(true);
        if (confirmed && skipInFuture)
        {
            try
            {
                await _configuration.UpdateGeneralAsync(g => g with { ConfirmOpenLinks = false }, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The link still opens; the question simply comes again next time.
                PreviewLog.SettingFailed(_logger, ex.GetType().Name);
            }
        }

        return confirmed;
    }
}

/// <summary>A downloaded picture and the placeholder it belongs to.</summary>
internal sealed record LoadedPicture(RemotePicture Target, RemotePictureData Data);

internal enum PictureState
{
    NotRequested = 0,
    Loading = 1,
    Done = 2,
}

/// <summary>An attachment shown by name only; it cannot be opened or executed from the preview.</summary>
internal sealed class AttachmentItemViewModel(AttachmentInfo info)
{
    public string FileName { get; } = info.SanitizedFileName;

    public string ContentType { get; } = DisplayTextSanitizer.CleanSingleLine(info.ContentType, 100);

    public string SizeText { get; } = DisplayFormat.Size(info.ApproximateSizeBytes, approximate: true);

    public bool IsPotentiallyDangerous { get; } = info.IsPotentiallyDangerous;

    public string Description => IsPotentiallyDangerous
        ? $"{FileName} ({ContentType}, {SizeText}) – {Strings.Attachment_Dangerous}"
        : $"{FileName} ({ContentType}, {SizeText})";
}

/// <summary>A link with its real destination host (ASCII and Unicode) and risk flags.</summary>
internal sealed partial class LinkItemViewModel
{
    private readonly Func<LinkItemViewModel, Task> _open;

    public LinkItemViewModel(ExtractedLink link, Func<LinkItemViewModel, Task> open)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(open);
        Inspection = link.Inspection;
        _open = open;
        DisplayText = DisplayTextSanitizer.EscapeInvisible(link.DisplayText, 200);
        RisksText = DescribeRisks(link.Inspection.Risks);
    }

    public LinkInspection Inspection { get; }

    public string DisplayText { get; }

    public string Destination => Inspection.SafeDisplayUrl;

    public string HostText => string.Equals(Inspection.DisplayHostAscii, Inspection.DisplayHostUnicode, StringComparison.Ordinal)
        ? Inspection.DisplayHostAscii
        : $"{Inspection.DisplayHostAscii} ({Inspection.DisplayHostUnicode})";

    public string RisksText { get; }

    public bool CanOpen => Inspection.IsOpenable
        && Inspection.Uri is { } uri
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public bool IsBlocked => !CanOpen;

    public bool HasWarning => Inspection.Verdict == LinkVerdict.Warn;

    public string VerdictText => Inspection.Verdict switch
    {
        LinkVerdict.Block => Strings.Link_Blocked,
        LinkVerdict.Warn => Strings.Link_Warning,
        _ => Strings.Link_Allowed,
    };

    public string AutomationName => $"{DisplayText} → {HostText}, {VerdictText}";

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private Task OpenAsync() => _open(this);

    internal static string DescribeRisks(LinkRisk risks)
    {
        if (risks == 0)
        {
            return string.Empty;
        }

        var names = new List<string>();
        foreach (var risk in Enum.GetValues<LinkRisk>())
        {
            if (risk != 0 && (risks & risk) == risk)
            {
                names.Add(Strings.ResourceManager.GetString("Risk_" + risk, Strings.Culture) ?? risk.ToString());
            }
        }

        return string.Join(", ", names);
    }
}

internal static partial class PreviewLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The formatted view failed; messages are shown as text")]
    public static partial void FormattedViewFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loading the pictures of a message failed ({ErrorType})")]
    public static partial void PicturesFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading or saving a preview setting failed ({ErrorType})")]
    public static partial void SettingFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Preview of a message of account {AccountId} failed ({ErrorType}, category {Category})")]
    public static partial void LoadFailed(ILogger logger, AccountId accountId, string errorType, ProviderErrorCategory? category);
}
