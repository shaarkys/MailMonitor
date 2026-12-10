using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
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

    public MessageRowViewModel(CachedMessage message, string accountName, IBrush accountBrush, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(accountName);
        ArgumentNullException.ThrowIfNull(accountBrush);
        ArgumentNullException.ThrowIfNull(timeZone);
        Message = message;
        var summary = message.Summary;
        AccountName = accountName;
        AccountBrush = accountBrush;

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

        FlagText = summary.IsFlagged switch { true => FlagGlyph, null => UnknownGlyph, _ => string.Empty };
        AttachmentText = summary.HasAttachments switch { true => AttachmentGlyph, null => UnknownGlyph, _ => string.Empty };

        RuleMatchesText = string.Join(", ", message.Local.MatchedRules.Select(r => DisplayTextSanitizer.CleanSingleLine(r, 100)));
        SetOperationStatus(message.Local.LastOperationKind, message.Local.LastOperationState);
    }

    public CachedMessage Message { get; }

    public MessageKey Key => Message.Summary.Key;

    public string AccountName { get; }

    public IBrush AccountBrush { get; }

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

    public bool? IsFlagged => Message.Summary.IsFlagged;

    public string FlagText { get; }

    public string AttachmentText { get; }

    public string RuleMatchesText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOperationFailed), nameof(IsOperationPending))]
    public partial OperationState? OperationState { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    public bool IsOperationFailed => OperationState is Core.Providers.OperationState.Failed
        or Core.Providers.OperationState.Ambiguous or Core.Providers.OperationState.Rejected;

    public bool IsOperationPending => OperationState == Core.Providers.OperationState.Pending;

    public void SetOperationStatus(MessageOperationKind? kind, OperationState? state)
    {
        OperationState = state;
        StatusText = DisplayFormat.OperationStatus(kind, state);
    }
}
