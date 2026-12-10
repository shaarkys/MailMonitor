namespace MailMonitor.Desktop.Services;

/// <summary>Modal dialogs owned by the main window. Abstracted so view models can be tested.</summary>
internal interface IDialogService
{
    /// <summary>Shows a confirmation; returns true only when the user explicitly confirmed.</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmText, bool isDestructive);

    Task ShowMessageAsync(string title, string message);

    /// <summary>Shows read-only, selectable text (message headers).</summary>
    Task ShowTextAsync(string title, string text);

    /// <summary>
    /// Asks for a destination file and writes <paramref name="content"/> there. Returns false when the
    /// user cancelled. The file is never opened afterwards.
    /// </summary>
    Task<bool> SaveFileAsync(string suggestedFileName, string fileTypeName, string extension, ReadOnlyMemory<byte> content);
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

    /// <summary>Brings the main window to the front (tray, second instance).</summary>
    void ShowMainWindow();

    /// <summary>Exits the application (shutdown sequence with saved layout).</summary>
    void RequestExit();
}
