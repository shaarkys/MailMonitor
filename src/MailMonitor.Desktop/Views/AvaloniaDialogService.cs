using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// Dialogs and clipboard bound to the currently active owner window. When no visible owner exists
/// (main window hidden in the tray) dialogs open as normal windows.
/// </summary>
internal sealed class AvaloniaDialogService : IDialogService, IClipboardService
{
    private readonly Func<Window?> _ownerProvider;

    public AvaloniaDialogService(Func<Window?> ownerProvider)
    {
        ArgumentNullException.ThrowIfNull(ownerProvider);
        _ownerProvider = ownerProvider;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText, bool isDestructive)
    {
        var dialog = MessageDialog.CreateConfirmation(title, message, confirmText, isDestructive);
        return await ShowAsync<bool>(dialog).ConfigureAwait(true);
    }

    public async Task<(bool Confirmed, bool SkipInFuture)> ConfirmWithSkipAsync(string title, string message, string confirmText, string skipText)
    {
        var dialog = MessageDialog.CreateConfirmation(title, message, confirmText, isDestructive: false);
        dialog.ShowSkipOption(skipText);
        var confirmed = await ShowAsync<bool>(dialog).ConfigureAwait(true);
        return (confirmed, confirmed && dialog.SkipInFuture);
    }

    public async Task<UnsavedChangesChoice> AskUnsavedChangesAsync(string title, string message)
    {
        var dialog = MessageDialog.CreateUnsavedChanges(title, message, Strings.Unsaved_Save, Strings.Unsaved_Discard);
        await ShowAsync<bool>(dialog).ConfigureAwait(true);
        return dialog.Choice;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = MessageDialog.CreateInformation(title, message, Strings.Common_Ok);
        await ShowAsync<bool>(dialog).ConfigureAwait(true);
    }

    public async Task ShowTextAsync(string title, string text)
    {
        var window = TextViewerWindow.Create(title, text);
        await ShowAsync<object?>(window).ConfigureAwait(true);
    }

    public async Task<bool> SaveFileAsync(string suggestedFileName, string fileTypeName, string extension, ReadOnlyMemory<byte> content)
    {
        var owner = Owner() ?? throw new InvalidOperationException("No window is available for the save dialog.");
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Strings.Save_DialogTitle,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = extension,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(fileTypeName) { Patterns = ["*." + extension] }],
        }).ConfigureAwait(true);
        if (file is null)
        {
            return false;
        }

        await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
        await stream.WriteAsync(content).ConfigureAwait(true);
        await stream.FlushAsync().ConfigureAwait(true);
        return true;
    }

    public async Task<string?> PickFileAsync(string title, string fileTypeName, IReadOnlyList<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var owner = Owner() ?? throw new InvalidOperationException("No window is available for the file dialog.");
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(fileTypeName) { Patterns = [.. patterns] }, FilePickerFileTypes.All],
        }).ConfigureAwait(true);

        // Only local files: the import reads paths, never provider-specific streams.
        return files.Count == 1 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var owner = Owner() ?? throw new InvalidOperationException("No window is available for the folder dialog.");
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        }).ConfigureAwait(true);
        return folders.Count == 1 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task SetTextAsync(string text)
    {
        var clipboard = Owner()?.Clipboard ?? throw new InvalidOperationException("The clipboard is not available.");
        await clipboard.SetTextAsync(text).ConfigureAwait(true);
    }

    private Window? Owner()
    {
        var owner = _ownerProvider();
        return owner is { IsVisible: true } ? owner : null;
    }

    private async Task<T?> ShowAsync<T>(Window dialog)
    {
        if (Owner() is { } owner)
        {
            return await dialog.ShowDialog<T>(owner).ConfigureAwait(true);
        }

        var closed = new TaskCompletionSource<T?>();
        dialog.Closed += (_, _) => closed.TrySetResult(dialog is MessageDialog { Result: true } && true is T confirmed ? confirmed : default);
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Show();
        return await closed.Task.ConfigureAwait(true);
    }
}
