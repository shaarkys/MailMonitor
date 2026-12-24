namespace MailMonitor.Desktop.Platform;

/// <summary>What a click on the tray icon does with the main window.</summary>
internal enum TrayClickAction
{
    /// <summary>Second click of a double-click: it must not undo the first one.</summary>
    None,
    Show,
    Hide,
}

/// <summary>
/// Decides whether a click on the tray icon shows the main window or puts it back into the tray. The window is hidden only
/// when the user can see it: a hidden, minimized or covered window is brought to the front instead.
/// </summary>
internal sealed class TrayClickToggle(TimeProvider timeProvider)
{
    /// <summary>The default Windows double-click time.</summary>
    internal static readonly TimeSpan DoubleClickTime = TimeSpan.FromMilliseconds(500);

    private long? _lastHandled;

    /// <param name="isOpen">The window is shown and not minimized.</param>
    /// <param name="hasOwnedWindows">
    /// Settings, a dialog or another window belonging to the main window is open. Hiding the main window would take it along,
    /// possibly with unsaved changes.
    /// </param>
    /// <param name="isCovered">Asked only when the answer matters.</param>
    public TrayClickAction OnClick(bool isOpen, bool hasOwnedWindows, Func<bool> isCovered)
    {
        ArgumentNullException.ThrowIfNull(isCovered);
        if (_lastHandled is { } last && timeProvider.GetElapsedTime(last) < DoubleClickTime)
        {
            return TrayClickAction.None;
        }

        _lastHandled = timeProvider.GetTimestamp();
        return isOpen && !hasOwnedWindows && !isCovered() ? TrayClickAction.Hide : TrayClickAction.Show;
    }
}
