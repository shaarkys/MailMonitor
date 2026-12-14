using System.Globalization;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.Platform;

/// <summary>What the number badge of the tray icon counts (it decides the badge colour).</summary>
internal enum TrayBadgeKind
{
    None = 0,
    New = 1,
    Unread = 2,
}

/// <summary>
/// The number badge of the tray icon: 1 to 99, "99+" above; none for zero. The smallest icon images (below
/// <see cref="FullTextMinPixelSize"/>, i.e. the 100 % and 125 % DPI tray sizes) show 1 to 9 and "9+" above, because
/// two or three digits are not legible at 16 to 20 pixels. The tooltip always has the exact numbers.
/// </summary>
internal readonly record struct TrayBadge(int Count, TrayBadgeKind Kind)
{
    public const int MaxShownCount = 99;
    public const int MaxCompactCount = 9;
    public const int FullTextMinPixelSize = 24;

    public static TrayBadge None { get; } = new(0, TrayBadgeKind.None);

    public bool IsVisible => Kind != TrayBadgeKind.None && Count > 0;

    /// <summary>The text drawn on icon images of at least <see cref="FullTextMinPixelSize"/> pixels ("" when invisible).</summary>
    public string Text => TextFor(FullTextMinPixelSize);

    /// <summary>The text drawn on an icon image of <paramref name="pixelSize"/> pixels ("" when invisible).</summary>
    public string TextFor(int pixelSize)
    {
        if (!IsVisible)
        {
            return string.Empty;
        }

        var max = pixelSize < FullTextMinPixelSize ? MaxCompactCount : MaxShownCount;
        return Count > max
            ? max.ToString(CultureInfo.InvariantCulture) + "+"
            : Count.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Pure tray presentation (PopMan-like): which number the icon shows for <see cref="TrayCountMode"/>, and the tooltip text
/// with the new and unread totals plus a few accounts. The tooltip is kept within <see cref="MaxToolTipLength"/> characters
/// (the Windows notification-area tooltip holds at most 127).
/// </summary>
internal static class TrayIndicator
{
    public const int MaxToolTipLength = 127;
    public const int MaxAccountLines = 5;
    private const int MaxAccountNameLength = 24;

    public static TrayBadge Badge(TrayCountMode mode, int totalNew, int totalUnread) => mode switch
    {
        TrayCountMode.New => totalNew > 0 ? new TrayBadge(totalNew, TrayBadgeKind.New) : TrayBadge.None,
        TrayCountMode.Unread => totalUnread > 0 ? new TrayBadge(totalUnread, TrayBadgeKind.Unread) : TrayBadge.None,
        TrayCountMode.NewAndUnread => totalNew > 0 ? new TrayBadge(totalNew, TrayBadgeKind.New)
            : totalUnread > 0 ? new TrayBadge(totalUnread, TrayBadgeKind.Unread)
            : TrayBadge.None,
        _ => TrayBadge.None,
    };

    /// <summary>
    /// "Product: N new, M unread" (– Paused), then up to <see cref="MaxAccountLines"/> accounts with new or unread mail as
    /// "Account: N new / M unread" (a zero part left out), accounts with new mail first. Lines that would exceed
    /// <see cref="MaxToolTipLength"/> are left out.
    /// </summary>
    public static string ToolTip(string productName, int totalNew, int totalUnread, IReadOnlyList<AccountMailCount> accounts, bool paused)
    {
        ArgumentNullException.ThrowIfNull(productName);
        ArgumentNullException.ThrowIfNull(accounts);
        var first = UiCulture.Format(Strings.Tray_ToolTipSummary, productName, NewText(totalNew), UnreadText(totalUnread));
        if (paused)
        {
            first += " – " + Strings.Status_Paused;
        }

        var text = Truncate(first, MaxToolTipLength);
        var shown = 0;
        // Accounts with new mail come first (otherwise in the given order), so the length limit drops the less useful lines.
        foreach (var account in accounts.Where(a => a is not null).OrderByDescending(a => a.New > 0))
        {
            if (shown >= MaxAccountLines)
            {
                break;
            }

            if (account.New <= 0 && account.Unread <= 0)
            {
                continue;
            }

            var name = Truncate(DisplayTextSanitizer.CleanSingleLine(account.Name, 100), MaxAccountNameLength);
            // A zero part is left out ("Home: 2 unread"), so more accounts fit within the limit.
            var line = account.New <= 0 ? UiCulture.Format(Strings.Tray_ToolTipAccountSingle, name, UnreadText(account.Unread))
                : account.Unread <= 0 ? UiCulture.Format(Strings.Tray_ToolTipAccountSingle, name, NewText(account.New))
                : UiCulture.Format(Strings.Tray_ToolTipAccount, name, NewText(account.New), UnreadText(account.Unread));
            if (text.Length + Environment.NewLine.Length + line.Length > MaxToolTipLength)
            {
                continue; // a shorter line of a later account may still fit
            }

            text += Environment.NewLine + line;
            shown++;
        }

        return text;
    }

    private static string NewText(int count) => UiCulture.FormatCount(nameof(Strings.Tray_New_One)[..^4], Math.Max(0, count));

    private static string UnreadText(int count) => UiCulture.FormatCount(nameof(Strings.Tray_Unread_One)[..^4], Math.Max(0, count));

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength - 1), "…");
}
