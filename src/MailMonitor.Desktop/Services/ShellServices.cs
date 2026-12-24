namespace MailMonitor.Desktop.Services;

/// <summary>The answer to "Save changes?". The default value is Cancel, so an unanswered prompt never discards anything.</summary>
internal enum UnsavedChangesChoice
{
    /// <summary>Stay where you are; nothing is saved or discarded.</summary>
    Cancel = 0,

    Save = 1,

    /// <summary>Discard the edits and continue.</summary>
    Discard = 2,
}

/// <summary>Modal dialogs owned by the main window. Abstracted so view models can be tested.</summary>
internal interface IDialogService
{
    /// <summary>Shows a confirmation; returns true only when the user explicitly confirmed.</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmText, bool isDestructive);

    /// <summary>
    /// Like <see cref="ConfirmAsync"/>, with a check box to skip the question in the future. The check box counts only when
    /// the user confirmed.
    /// </summary>
    Task<(bool Confirmed, bool SkipInFuture)> ConfirmWithSkipAsync(string title, string message, string confirmText, string skipText);

    /// <summary>Asks whether unsaved edits are saved, discarded, or whether the user stays (Cancel, also Esc and closing the dialog).</summary>
    Task<UnsavedChangesChoice> AskUnsavedChangesAsync(string title, string message);

    Task ShowMessageAsync(string title, string message);

    /// <summary>Shows read-only, selectable text (message headers).</summary>
    Task ShowTextAsync(string title, string text);

    /// <summary>
    /// Asks for a destination file and writes <paramref name="content"/> there. Returns false when the
    /// user cancelled. The file is never opened afterwards.
    /// </summary>
    Task<bool> SaveFileAsync(string suggestedFileName, string fileTypeName, string extension, ReadOnlyMemory<byte> content);

    /// <summary>Asks for an existing local file to read. Returns its local path, or null when cancelled. The file is not opened.</summary>
    Task<string?> PickFileAsync(string title, string fileTypeName, IReadOnlyList<string> patterns);

    /// <summary>Asks for an existing local folder. Returns its local path, or null when cancelled.</summary>
    Task<string?> PickFolderAsync(string title);
}

internal interface IClipboardService
{
    Task SetTextAsync(string text);
}

/// <summary>Opens the secondary windows.</summary>
internal interface IWindowNavigator
{
    Task ShowSettingsAsync();

    Task ShowAccountsAsync();

    Task ShowDiagnosticsAsync();

    /// <summary>Opens Help > About (product, version, environment, notices).</summary>
    Task ShowAboutAsync();

    /// <summary>
    /// Opens the rules window (Tools > Rules, Settings). With <paramref name="seed"/> a new rule prefilled from a message is
    /// started ("Create rule from message…"), after the usual question about unsaved edits.
    /// </summary>
    Task ShowRulesAsync(ViewModels.RuleSeed? seed = null);

    /// <summary>Opens the Accounts window with <paramref name="accountId"/> selected (navigation context menu).</summary>
    Task ShowAccountSettingsAsync(Core.Accounts.AccountId accountId);

    /// <summary>
    /// Shows a new, non-modal message window. With <paramref name="activate"/> false the window opens without taking the
    /// focus (single-click mode keeps the keyboard in the message list).
    /// </summary>
    void ShowMessageWindow(ViewModels.MessageWindowViewModel viewModel, bool activate);

    /// <summary>Brings the main window to the front (tray, second instance).</summary>
    void ShowMainWindow();

    /// <summary>Exits the application (shutdown sequence with saved layout).</summary>
    void RequestExit();
}
