namespace MailMonitor.Authentication;

/// <summary>
/// Supplies the native handle of the window that owns interactive sign-in UI (HWND on Windows). The Windows WAM broker
/// requires a parent window; the desktop layer replaces the default implementation with one that returns the active
/// main or dialog window. Must be cheap and must not block; it may be called on any thread.
/// </summary>
public interface IParentWindowProvider
{
    /// <summary>The parent window handle, or <see cref="IntPtr.Zero"/> when none is available.</summary>
    nint GetParentWindowHandle();
}

/// <summary>Default provider without a window (headless hosts, tests). Returns <see cref="IntPtr.Zero"/>.</summary>
public sealed class NullParentWindowProvider : IParentWindowProvider
{
    public static readonly NullParentWindowProvider Instance = new();

    public nint GetParentWindowHandle() => IntPtr.Zero;
}
