using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Themes;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>
/// One row of the message list. Header values are untrusted server data and are cleaned of control,
/// bidirectional and invisible characters before display. Unknown values stay distinguishable
/// ("?" for an unknown flag/attachment state, empty for an unknown size). The read column shows the effective read state
/// (<see cref="CachedMessage.IsEffectivelyRead"/>: an unknown server state counts as unread) and the "new" state; both can
/// change in place (<see cref="ApplyReadState"/>) when the message is marked read or seen without reloading the list.
/// </summary>
internal sealed partial class MessageRowViewModel : ObservableObject
{
    public const string UnreadGlyph = "●";
    public const string NewGlyph = "✦";
    public const string UnknownGlyph = "?";
    public const string FlagGlyph = "⚑";
    public const string AttachmentGlyph = "📎";

    /// <param name="message">The cached message.</param>
    /// <param name="accountName">Display name of its account.</param>
    /// <param name="accountBrush">Solid account colour (Account column marker).</param>
    /// <param name="timeZone">Local time zone for the received date.</param>
    /// <param name="folderName">Display name of the folder, when known.</param>
    /// <param name="accountColor">
    /// The account's effective colour for row tints and edges (<see cref="ApplyAppearance"/>); null for an unknown account.
    /// </param>
    public MessageRowViewModel(
        CachedMessage message,
        string accountName,
        IBrush accountBrush,
        TimeZoneInfo timeZone,
        string? folderName = null,
        Color? accountColor = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(accountName);
        ArgumentNullException.ThrowIfNull(accountBrush);
        ArgumentNullException.ThrowIfNull(timeZone);
        Message = message;
        var summary = message.Summary;
        AccountName = accountName;
        AccountBrush = accountBrush;
        FolderId = summary.FolderIds.Count > 0 ? summary.FolderIds[0] : null;
        // Until the folder list is known, the IMAP inbox (its name "INBOX" is case-insensitive, RFC 3501) is still localized.
        FolderName = folderName
            ?? (string.Equals(FolderId, "INBOX", StringComparison.OrdinalIgnoreCase) ? Strings.Folder_Inbox : DisplayTextSanitizer.CleanSingleLine(FolderId, 200));

        SenderAddress = DisplayTextSanitizer.CleanSingleLine(summary.From?.Address, 320);
        var senderName = DisplayTextSanitizer.CleanSingleLine(summary.From?.DisplayName, 200);
        SenderName = senderName.Length > 0 ? senderName : SenderAddress.Length > 0 ? SenderAddress : Strings.Common_UnknownSender;

        var subject = DisplayTextSanitizer.CleanSingleLine(summary.Subject, 500);
        Subject = subject.Length > 0 ? subject : Strings.Common_NoSubject;

        ReceivedLocal = summary.ReceivedUtc == default ? DateTime.MinValue : DisplayFormat.ToLocal(summary.ReceivedUtc, timeZone);
        ReceivedText = DisplayFormat.LocalDateTime(summary.ReceivedUtc, timeZone);

        SizeSortKey = summary.SizeBytes ?? -1;
        SizeText = DisplayFormat.Size(summary.SizeBytes, summary.SizeIsApproximate);

        _isRead = message.IsEffectivelyRead;
        _isNew = message.Local.IsNew && !_isRead;
        IsMarkedForDelete = message.Local.MarkedForDelete;

        FlagText = summary.IsFlagged switch { true => FlagGlyph, null => UnknownGlyph, _ => string.Empty };
        FlagIconKey = summary.IsFlagged switch { true => IconKeys.Flagged, null => IconKeys.Unknown, _ => null };
        FlagToolTip = summary.IsFlagged switch { true => Strings.Flag_Flagged, null => Strings.Flag_Unknown, _ => Strings.Flag_NotFlagged };
        AttachmentText = summary.HasAttachments switch { true => AttachmentGlyph, null => UnknownGlyph, _ => string.Empty };
        AttachmentIconKey = summary.HasAttachments switch { true => IconKeys.Attachment, null => IconKeys.Unknown, _ => null };
        AttachmentToolTip = summary.HasAttachments switch
        {
            true => Strings.Attachment_Has,
            null => Strings.Attachment_Unknown,
            _ => Strings.Attachment_None,
        };

        // Rule highlight colours come from the local rule engine; anything that is not a valid colour is ignored.
        if (message.Local.HighlightColor is { Length: > 0 and <= 16 } highlight && Color.TryParse(highlight, out var color))
        {
            _highlightColor = color;
            HighlightBrush = new ImmutableSolidColorBrush(color);
        }

        _accountColor = accountColor;

        RuleMatchesText = string.Join(", ", message.Local.MatchedRules.Select(r => DisplayTextSanitizer.CleanSingleLine(r, 100)));
        Categories = [.. message.Local.Categories
            .Select(c => DisplayTextSanitizer.CleanSingleLine(c, 100))
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)];
        CategoriesText = string.Join(", ", Categories);
        if (RuleMatchesText.Length > 0)
        {
            RuleToolTip = CategoriesText.Length > 0
                ? UiCulture.Format(Strings.Row_RuleToolTipWithCategories, RuleMatchesText, CategoriesText)
                : UiCulture.Format(Strings.Row_RuleToolTip, RuleMatchesText);
        }

        SetOperationStatus(message.Local.LastOperationKind, message.Local.LastOperationState);
    }

    public CachedMessage Message { get; }

    public MessageKey Key => Message.Summary.Key;

    public string AccountName { get; }

    public IBrush AccountBrush { get; }

    // ----- Account colour and rule highlight on the whole row ---------------------------------------------------------
    //
    // Priority, highest first: RuleRowBackground (explicit override), the rule highlight colour of the message
    // (Local.HighlightColor, from a rule annotation) as a row tint in every account-colour style, the account colour.
    // The account colour marks rows only as the configured MessageListAccountColorStyle says; a rule highlight always
    // wins over the account tint, stripe or edge.

    private readonly Color? _accountColor;
    private readonly Color? _highlightColor;
    private MessageListAppearance _appearance = MessageListAppearance.Default;
    private AccountColorBrushes? _brushes;

    /// <summary>The appearance the row was last styled with.</summary>
    internal MessageListAppearance Appearance => _appearance;

    /// <summary>
    /// Row background set by a rule annotation. When set it replaces every account tint, whatever
    /// <see cref="MessageListAccountColorStyle"/> is configured (rule highlight &gt; account tint).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowBackground))]
    public partial IBrush? RuleRowBackground { get; set; }

    /// <summary>
    /// Whole-row background: <see cref="RuleRowBackground"/>; else the (stronger) theme tint of the rule highlight colour
    /// (whatever account-colour style is configured); else, in <see cref="MessageListAccountColorStyle.RowTint"/>, the tint of the
    /// account colour; null (the list background) otherwise.
    /// </summary>
    public IBrush? RowBackground =>
        RuleRowBackground
        ?? (_brushes is not { } brushes
            ? null
            : _highlightColor is { } highlight
                ? brushes.HighlightTint(highlight, _appearance.IsDarkTheme)
                : _appearance.Style == MessageListAccountColorStyle.RowTint && _accountColor is { } account
                    ? brushes.Tint(account, _appearance.IsDarkTheme)
                    : null);

    /// <summary>Colour of the row's left edge in <see cref="MessageListAccountColorStyle.LeftBorder"/>: the rule highlight, else the account colour.</summary>
    public IBrush RowAccentBrush => HighlightBrush ?? AccountBrush;

    /// <summary>Applies the configured account-colour style and theme; raises change notifications only when they changed.</summary>
    internal void ApplyAppearance(MessageListAppearance appearance, AccountColorBrushes brushes)
    {
        ArgumentNullException.ThrowIfNull(brushes);
        if (appearance == _appearance && ReferenceEquals(brushes, _brushes))
        {
            return;
        }

        var themeChanged = appearance.IsDarkTheme != _appearance.IsDarkTheme;
        _appearance = appearance;
        _brushes = brushes;
        OnPropertyChanged(nameof(RowBackground));
        if (themeChanged)
        {
            OnPropertyChanged(nameof(RowOpacity));
        }
    }

    /// <summary>Provider identifier of the (first) folder that contains the message, if known.</summary>
    public string? FolderId { get; }

    /// <summary>Display name of <see cref="FolderId"/> (localized for well-known folders once the folder list is known).</summary>
    public string FolderName { get; }

    public string SenderName { get; }

    public string SenderAddress { get; }

    public string Subject { get; }

    public DateTime ReceivedLocal { get; }

    public string ReceivedText { get; }

    public long SizeSortKey { get; }

    public string SizeText { get; }

    private bool _isRead;
    private bool _isNew;

    /// <summary>The message is marked for deletion in this application (shown dimmed and struck through until "Delete marked").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity), nameof(MarkToolTip))]
    public partial bool IsMarkedForDelete { get; set; }

    /// <summary>Opacity of the whole row: a marked row is dimmed (less in the light theme, where dark text fades faster).</summary>
    public double RowOpacity => IsMarkedForDelete ? MarkedOpacityFor(_appearance.IsDarkTheme) : 1.0;

    /// <summary>Opacity of a row marked for deletion in the dark theme (keeps the text readable, see the screenshots).</summary>
    public const double MarkedRowOpacity = 0.55;

    /// <summary>
    /// Opacity of a row marked for deletion in the light theme: the normal text stays above 4.5:1 against the row
    /// background; the strike-through carries the "marked" signal.
    /// </summary>
    public const double MarkedRowOpacityLight = 0.8;

    /// <summary>The marked-row opacity for the theme variant.</summary>
    public static double MarkedOpacityFor(bool isDarkTheme) => isDarkTheme ? MarkedRowOpacity : MarkedRowOpacityLight;

    /// <summary>Tooltip of a marked row's subject; null when not marked.</summary>
    public string? MarkToolTip => IsMarkedForDelete ? Strings.Row_MarkedForDeletion : null;

    /// <summary>The effective read state shown (local override, else server; unknown counts as unread).</summary>
    public bool IsRead => _isRead;

    public bool IsUnread => !_isRead;

    /// <summary>Discovered after the initial synchronization and not seen yet (PopMan "new").</summary>
    public bool IsNew => _isNew;

    /// <summary>Unread but no longer new (the plain unread dot).</summary>
    public bool IsUnreadNotNew => !_isRead && !_isNew;

    public string ReadText => _isRead ? string.Empty : _isNew ? NewGlyph : UnreadGlyph;

    /// <summary>Sorts new first, then unread, then read.</summary>
    public int ReadSortKey => _isNew ? 0 : _isRead ? 2 : 1;

    public string ReadToolTip => _isNew ? Strings.Read_New
        : !_isRead ? Strings.Read_Unread
        : Message.Summary.IsRead != true ? Strings.Read_ReadLocally
        : Strings.Read_Read;

    /// <summary>
    /// Updates the read and "new" state in place (marked read or unread in this application, or seen). A read message is
    /// never new. Raises change notifications only when something changed.
    /// </summary>
    internal void ApplyReadState(bool isRead, bool isNew)
    {
        isNew &= !isRead;
        if (isRead == _isRead && isNew == _isNew)
        {
            return;
        }

        _isRead = isRead;
        _isNew = isNew;
        OnPropertyChanged(nameof(IsRead));
        OnPropertyChanged(nameof(IsUnread));
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(IsUnreadNotNew));
        OnPropertyChanged(nameof(ReadText));
        OnPropertyChanged(nameof(ReadSortKey));
        OnPropertyChanged(nameof(ReadToolTip));
        OnPropertyChanged(nameof(ReadIconKey));
    }

    public bool? IsFlagged => Message.Summary.IsFlagged;

    public bool IsFlaggedKnown => Message.Summary.IsFlagged == true;

    public string FlagText { get; }

    public string AttachmentText { get; }

    /// <summary>Icon resource key of the read-state column: new, unread or null when read.</summary>
    public string? ReadIconKey => _isRead ? null : _isNew ? IconKeys.NewMail : IconKeys.UnreadDot;

    public string? FlagIconKey { get; }

    public string FlagToolTip { get; }

    public string? AttachmentIconKey { get; }

    public string AttachmentToolTip { get; }

    /// <summary>Rule highlight colour bar; null when no rule highlighted the message.</summary>
    public IBrush? HighlightBrush { get; }

    public bool HasHighlight => HighlightBrush is not null;

    public string RuleMatchesText { get; }

    /// <summary>Categories assigned by rules (sanitized, de-duplicated).</summary>
    public IReadOnlyList<string> Categories { get; }

    /// <summary>Categories as one comma-separated text (Categories column).</summary>
    public string CategoriesText { get; }

    /// <summary>Subject tooltip naming the rules that matched (and their categories); null when no rule matched.</summary>
    public string? RuleToolTip { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOperationFailed), nameof(IsOperationPending), nameof(IsOperationAmbiguous),
        nameof(IsOperationConfirmed), nameof(IsOperationFailedNotAmbiguous), nameof(StatusIconKey), nameof(HasStatusIcon), nameof(StatusToolTip))]
    public partial OperationState? OperationState { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusToolTip))]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Status column tooltip: an uncertain outcome is explained (it is not retried; the next sync shows the real state).</summary>
    public string StatusToolTip => OperationState switch
    {
        Core.Providers.OperationState.Ambiguous => StatusText + Environment.NewLine + Strings.OperationState_AmbiguousHelp,
        Core.Providers.OperationState.Rejected => StatusText + Environment.NewLine + Strings.OperationState_RejectedHelp,
        _ => StatusText,
    };

    public bool IsOperationFailed => OperationState is Core.Providers.OperationState.Failed
        or Core.Providers.OperationState.Ambiguous or Core.Providers.OperationState.Rejected;

    public bool IsOperationPending => OperationState == Core.Providers.OperationState.Pending;

    /// <summary>Failed or rejected (drawn as an error); ambiguous outcomes get their own warning icon.</summary>
    public bool IsOperationFailedNotAmbiguous => IsOperationFailed && !IsOperationAmbiguous;

    public bool IsOperationAmbiguous => OperationState == Core.Providers.OperationState.Ambiguous;

    public bool IsOperationConfirmed => OperationState == Core.Providers.OperationState.Confirmed;

    /// <summary>Icon of the operation status column: pending, confirmed, failed/rejected or ambiguous.</summary>
    public string? StatusIconKey => OperationState switch
    {
        Core.Providers.OperationState.Pending => IconKeys.Pending,
        Core.Providers.OperationState.Confirmed => IconKeys.Confirmed,
        Core.Providers.OperationState.Ambiguous => IconKeys.Ambiguous,
        Core.Providers.OperationState.Failed or Core.Providers.OperationState.Rejected => IconKeys.Failed,
        _ => null,
    };

    public bool HasStatusIcon => StatusIconKey is not null;

    public void SetOperationStatus(MessageOperationKind? kind, OperationState? state)
    {
        OperationState = state;
        StatusText = DisplayFormat.OperationStatus(kind, state);
    }
}
