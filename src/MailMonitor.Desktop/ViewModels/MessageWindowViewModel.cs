using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>
/// What a message window needs from the main window: the same capability rules, confirmations and command
/// implementations as the main command bar, so the two can never disagree.
/// </summary>
internal interface IMessageWindowHost
{
    AccountSettings? FindAccount(AccountId accountId);

    OperationAvailability GetAvailability(MessageOperationKind kind, IReadOnlyList<MessageKey> keys);

    /// <summary>Reason why a single-message command (headers, .eml) is unavailable, or null.</summary>
    string? SingleMessageReason(MessageKey key, bool requireRawMime);

    Task ExecuteOperationAsync(MessageOperationKind kind, IReadOnlyList<MessageRowViewModel> rows);

    /// <summary>Move to Trash with the usual confirmation.</summary>
    Task ConfirmAndMoveToTrashAsync(IReadOnlyList<MessageRowViewModel> rows);

    /// <summary>The Delete command marks messages for deletion instead of moving them to the Trash (Settings > Deleting).</summary>
    bool IsMarkMode { get; }

    /// <summary>
    /// The main window's Delete logic: <paramref name="permanent"/> (Shift) deletes permanently where allowed (or shows the
    /// reason), mark mode toggles the marks, otherwise Move to Trash with the configured confirmation.
    /// </summary>
    Task DeleteRowsAsync(IReadOnlyList<MessageRowViewModel> rows, bool permanent);

    Task ShowHeadersAsync(MessageRowViewModel row);

    Task SaveMessageAsEmlAsync(MessageRowViewModel row);

    /// <summary>The message <paramref name="offset"/> positions away in the current list, or null.</summary>
    MessageRowViewModel? FindAdjacent(MessageKey key, int offset);

    /// <summary>Shows <paramref name="target"/> in <paramref name="window"/> (or focuses the window that already shows it).</summary>
    void Navigate(MessageWindowViewModel window, MessageRowViewModel target);

    void OnMessageWindowClosed(MessageWindowViewModel window, WindowPlacement? placement);
}

/// <summary>
/// A separate, non-modal window showing one message through the same safe preview as the preview pane (plain text,
/// remote content blocked, links inspected, attachments listed but never opened). The content is downloaded with the same
/// non-marking path as the preview pane; opening the window marks the message read in this application only (the host
/// applies Settings > Reading, and changes the server only when the user enabled that).
/// </summary>
internal sealed partial class MessageWindowViewModel : ObservableObject, IDisposable
{
    private readonly IMessageWindowHost _host;
    private bool _closed;

    public MessageWindowViewModel(IMessageWindowHost host, MessageRowViewModel row, PreviewViewModel preview)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(preview);
        _host = host;
        Row = row;
        Preview = preview;
    }

    /// <summary>Asks the view to bring the window to the front.</summary>
    public event EventHandler? ActivationRequested;

    /// <summary>Asks the view to close the window.</summary>
    public event EventHandler? CloseRequested;

    public PreviewViewModel Preview { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Key))]
    public partial MessageRowViewModel Row { get; private set; }

    public MessageKey Key => Row.Key;

    /// <summary>Window title: the (sanitized) subject.</summary>
    public string Title => Row.Subject;

    public bool IsOpen => !_closed;

    public string MarkReadToolTip => Describe(MessageOperationKind.MarkRead, Strings.Tip_MarkRead);

    public string MarkUnreadToolTip => Describe(MessageOperationKind.MarkUnread, Strings.Tip_MarkUnread);

    public string FlagToolTip => Describe(MessageOperationKind.Flag, Strings.Tip_Flag);

    public string MoveToTrashToolTip => Describe(MessageOperationKind.MoveToTrash, Strings.Tip_MoveToTrash);

    /// <summary>Label of the Delete button: "Mark" in mark-for-deletion mode, otherwise "Trash" (same as the main window).</summary>
    public string DeleteButtonLabel => _host.IsMarkMode ? Strings.Toolbar_MarkForDeletion : Strings.Toolbar_Trash;

    /// <summary>Tooltip of the Delete button: what a click does now, and that Shift deletes permanently.</summary>
    public string DeleteToolTip =>
        (_host.IsMarkMode ? Strings.Tip_MarkForDeletion : MoveToTrashToolTip) + Environment.NewLine + Strings.Tip_ShiftDeletesPermanently;

    /// <summary>
    /// Set by the view only while the click that runs <see cref="DeleteCommand"/> is processed: Shift was held on the
    /// Delete button. Reset by the view right after that input event.
    /// </summary>
    internal bool PermanentDeleteModifier { get; set; }

    public string ViewHeadersToolTip => _host.SingleMessageReason(Key, requireRawMime: false) ?? Strings.Tip_ViewHeaders;

    public string SaveAsEmlToolTip => _host.SingleMessageReason(Key, requireRawMime: true) ?? Strings.Tip_SaveAsEml;

    /// <summary>The most recent content load (for tests).</summary>
    public Task CurrentLoad => Preview.CurrentLoad;

    /// <summary>Loads the safe preview of the current message.</summary>
    public Task LoadAsync()
    {
        if (_host.FindAccount(Key.AccountId) is not { } account)
        {
            Preview.Clear(Strings.Reason_AccountMissing);
            return Task.CompletedTask;
        }

        return Preview.ShowAsync(Row, account);
    }

    /// <summary>Switches to another message (Previous/Next, single-click mode) and loads it.</summary>
    internal Task ShowMessageAsync(MessageRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Row = row;
        Refresh();
        return LoadAsync();
    }

    /// <summary>Replaces the row with a newer instance of the same message (after the list was reloaded), without reloading.</summary>
    internal void UpdateRow(MessageRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Key == Key && !ReferenceEquals(row, Row))
        {
            Row = row;

            // Rule annotations may have changed with the reload; the body stays as loaded.
            Preview.ApplyRuleInfo(row);
        }

        Refresh();
    }

    /// <summary>Re-evaluates command availability and tooltips (selection, account or list changes).</summary>
    internal void Refresh()
    {
        MarkReadCommand.NotifyCanExecuteChanged();
        MarkUnreadCommand.NotifyCanExecuteChanged();
        ToggleFlagCommand.NotifyCanExecuteChanged();
        MoveToTrashCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ViewHeadersCommand.NotifyCanExecuteChanged();
        SaveAsEmlCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(MarkReadToolTip));
        OnPropertyChanged(nameof(MarkUnreadToolTip));
        OnPropertyChanged(nameof(FlagToolTip));
        OnPropertyChanged(nameof(MoveToTrashToolTip));
        OnPropertyChanged(nameof(DeleteButtonLabel));
        OnPropertyChanged(nameof(DeleteToolTip));
        OnPropertyChanged(nameof(ViewHeadersToolTip));
        OnPropertyChanged(nameof(SaveAsEmlToolTip));
    }

    public void RequestActivation() => ActivationRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Closes the window from the application side (its account was removed): the view is asked to close, and the
    /// content is released even when no view reacts, so the removed account's message is not kept on screen or in memory.
    /// </summary>
    internal void CloseForRemovedAccount()
    {
        if (_closed)
        {
            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
        OnClosed(placement: null);
    }

    /// <summary>Called by the view after the window closed.</summary>
    public void OnClosed(WindowPlacement? placement)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        Preview.Dispose();
        _host.OnMessageWindowClosed(this, placement);
    }

    public void Dispose() => Preview.Dispose();

    private string Describe(MessageOperationKind kind, string defaultTip) => _host.GetAvailability(kind, [Key]).Describe(defaultTip);

    private bool Can(MessageOperationKind kind) => _host.GetAvailability(kind, [Key]).IsAllowed;

    private bool CanMarkRead() => Can(MessageOperationKind.MarkRead);

    [RelayCommand(CanExecute = nameof(CanMarkRead))]
    private Task MarkReadAsync() => _host.ExecuteOperationAsync(MessageOperationKind.MarkRead, [Row]);

    private bool CanMarkUnread() => Can(MessageOperationKind.MarkUnread);

    [RelayCommand(CanExecute = nameof(CanMarkUnread))]
    private Task MarkUnreadAsync() => _host.ExecuteOperationAsync(MessageOperationKind.MarkUnread, [Row]);

    private bool CanToggleFlag() => Can(MessageOperationKind.Flag);

    /// <summary>Same rule as the main window: unflag when the message is flagged, otherwise flag.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleFlag))]
    private Task ToggleFlagAsync() =>
        _host.ExecuteOperationAsync(Row.IsFlagged == true ? MessageOperationKind.Unflag : MessageOperationKind.Flag, [Row]);

    private bool CanMoveToTrash() => Can(MessageOperationKind.MoveToTrash);

    [RelayCommand(CanExecute = nameof(CanMoveToTrash))]
    private Task MoveToTrashAsync() => _host.ConfirmAndMoveToTrashAsync([Row]);

    /// <summary>Same availability as the main window's Delete: mark mode, Move to Trash or (with Shift) permanent deletion.</summary>
    private bool CanDelete() =>
        _host.IsMarkMode || Can(MessageOperationKind.MoveToTrash) || Can(MessageOperationKind.DeletePermanently);

    /// <summary>
    /// Delete key and Delete button: the main window's Delete logic for this message, so mark mode marks (or unmarks) it
    /// instead of deleting, and Shift+click deletes permanently.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private Task DeleteAsync() => _host.DeleteRowsAsync([Row], permanent: PermanentDeleteModifier);

    /// <summary>Shift+Delete: permanently right away where allowed (bypassing the Trash and mark mode), otherwise the reason.</summary>
    [RelayCommand]
    private Task DeletePermanentlyNowAsync() => _host.DeleteRowsAsync([Row], permanent: true);

    private bool CanViewHeaders() => _host.SingleMessageReason(Key, requireRawMime: false) is null;

    [RelayCommand(CanExecute = nameof(CanViewHeaders))]
    private Task ViewHeadersAsync() => _host.ShowHeadersAsync(Row);

    private bool CanSaveAsEml() => _host.SingleMessageReason(Key, requireRawMime: true) is null;

    [RelayCommand(CanExecute = nameof(CanSaveAsEml))]
    private Task SaveAsEmlAsync() => _host.SaveMessageAsEmlAsync(Row);

    private bool CanGoPrevious() => _host.FindAdjacent(Key, -1) is not null;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous()
    {
        if (_host.FindAdjacent(Key, -1) is { } target)
        {
            _host.Navigate(this, target);
        }
    }

    private bool CanGoNext() => _host.FindAdjacent(Key, 1) is not null;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        if (_host.FindAdjacent(Key, 1) is { } target)
        {
            _host.Navigate(this, target);
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
