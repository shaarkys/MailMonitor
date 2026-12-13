using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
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
/// ("?" for an unknown read/flag/attachment state, empty for an unknown size).
/// </summary>
internal sealed partial class MessageRowViewModel : ObservableObject
{
    public const string UnreadGlyph = "●";
    public const string UnknownGlyph = "?";
    public const string FlagGlyph = "⚑";
    public const string AttachmentGlyph = "📎";

    public MessageRowViewModel(CachedMessage message, string accountName, IBrush accountBrush, TimeZoneInfo timeZone, string? folderName = null)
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

        ReadText = summary.IsRead switch { false => UnreadGlyph, null => UnknownGlyph, _ => string.Empty };
        ReadSortKey = summary.IsRead switch { false => 0, null => 1, _ => 2 };
        ReadToolTip = summary.IsRead switch { false => Strings.Read_Unread, null => Strings.Read_Unknown, _ => Strings.Read_Read };

        ReadIconKey = summary.IsRead switch { false => IconKeys.UnreadDot, null => IconKeys.Unknown, _ => null };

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
        HighlightBrush = message.Local.HighlightColor is { Length: > 0 and <= 16 } highlight && Color.TryParse(highlight, out var color)
            ? new ImmutableSolidColorBrush(color)
            : null;

        RuleMatchesText = string.Join(", ", message.Local.MatchedRules.Select(r => DisplayTextSanitizer.CleanSingleLine(r, 100)));
        SetOperationStatus(message.Local.LastOperationKind, message.Local.LastOperationState);
    }

    public CachedMessage Message { get; }

    public MessageKey Key => Message.Summary.Key;

    public string AccountName { get; }

    public IBrush AccountBrush { get; }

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

    public string ReadText { get; }

    public int ReadSortKey { get; }

    public string ReadToolTip { get; }

    public bool IsUnread => Message.Summary.IsRead == false;

    public bool IsReadUnknown => Message.Summary.IsRead is null;

    public bool? IsFlagged => Message.Summary.IsFlagged;

    public bool IsFlaggedKnown => Message.Summary.IsFlagged == true;

    public string FlagText { get; }

    public string AttachmentText { get; }

    /// <summary>Icon resource key of the read-state column (null when read).</summary>
    public string? ReadIconKey { get; }

    public string? FlagIconKey { get; }

    public string FlagToolTip { get; }

    public string? AttachmentIconKey { get; }

    public string AttachmentToolTip { get; }

    /// <summary>Rule highlight colour bar; null when no rule highlighted the message.</summary>
    public IBrush? HighlightBrush { get; }

    public bool HasHighlight => HighlightBrush is not null;

    public string RuleMatchesText { get; }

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
