using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace MailMonitor.Desktop.Services;

/// <summary>Shows a window modally over the active window of the application, or centred when none is visible.</summary>
internal static class ModalWindowHost
{
    public static async Task ShowAsync(Window window, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        cancellationToken.ThrowIfCancellationRequested();
        using var registration = cancellationToken.Register(window.Close);
        if (ActiveWindow() is { } owner && !ReferenceEquals(owner, window))
        {
            await window.ShowDialog(owner).ConfigureAwait(true);
            return;
        }

        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
        await closed.Task.ConfigureAwait(true);
    }

    /// <summary>The focused visible window of the application, otherwise the visible main window.</summary>
    public static Window? ActiveWindow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
        {
            return null;
        }

        return lifetime.Windows.FirstOrDefault(w => w is { IsActive: true, IsVisible: true })
            ?? (lifetime.MainWindow is { IsVisible: true } main ? main : null);
    }
}
