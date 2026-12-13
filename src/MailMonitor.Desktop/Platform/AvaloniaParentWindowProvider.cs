using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MailMonitor.Authentication;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Supplies the native handle (HWND on Windows) of the window that owns interactive sign-in UI: the active visible
/// window of the application, otherwise the visible main window. Window handles are read on the UI thread only; a call
/// from another thread returns the handle remembered by the last UI-thread call (or zero).
/// </summary>
internal sealed class AvaloniaParentWindowProvider : IParentWindowProvider
{
    private const string WindowsHandleDescriptor = "HWND";
    private long _lastHandle;

    public nint GetParentWindowHandle()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return (nint)Interlocked.Read(ref _lastHandle);
        }

        var handle = HandleOf(ActiveWindow());
        if (handle != IntPtr.Zero)
        {
            Interlocked.Exchange(ref _lastHandle, handle);
            return handle;
        }

        return (nint)Interlocked.Read(ref _lastHandle);
    }

    /// <summary>The native handle of <paramref name="window"/> when the platform exposes an HWND; zero otherwise.</summary>
    internal static nint HandleOf(TopLevel? window) =>
        window?.TryGetPlatformHandle() is { HandleDescriptor: WindowsHandleDescriptor } platformHandle ? platformHandle.Handle : IntPtr.Zero;

    private static Window? ActiveWindow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
        {
            return null;
        }

        return lifetime.Windows.FirstOrDefault(w => w is { IsActive: true, IsVisible: true })
            ?? (lifetime.MainWindow is { IsVisible: true } main ? main : lifetime.Windows.FirstOrDefault(w => w.IsVisible));
    }
}
