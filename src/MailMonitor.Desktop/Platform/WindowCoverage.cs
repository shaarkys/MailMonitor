using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Tells whether another program's window lies over one of ours. The active state cannot answer that for a tray click: the
/// click itself (or opening the tray overflow area before it) has already deactivated the window.
/// </summary>
internal static partial class WindowCoverage
{
    private const uint GetWindowPrevious = 3; // GW_HWNDPREV: the next window above
    private const int ExtendedStyleIndex = -20; // GWL_EXSTYLE
    private const int DwmExtendedFrameBounds = 9; // DWMWA_EXTENDED_FRAME_BOUNDS
    private const int DwmCloaked = 14; // DWMWA_CLOAKED

    // WS_EX_TOPMOST: taskbar, tray overflow and always-on-top tools, which activating our window would not uncover either.
    // WS_EX_TRANSPARENT and WS_EX_NOACTIVATE: overlays the user does not work in.
    private const int IgnoredExtendedStyles = 0x00000008 | 0x00000020 | 0x08000000;

    // The order can change during the walk; never loop without an end.
    private const int MaxWindows = 2000;

    [SupportedOSPlatform("windows")]
    public static bool IsCoveredByAnotherProgram(nint window)
    {
        if (window == 0 || !TryGetBounds(window, out var bounds))
        {
            return false;
        }

        var above = window;
        for (var i = 0; i < MaxWindows && (above = GetWindow(above, GetWindowPrevious)) != 0; i++)
        {
            if (IsWindowVisible(above)
                && !IsIconic(above)
                && (GetWindowLong(above, ExtendedStyleIndex) & IgnoredExtendedStyles) == 0
                && GetWindowThreadProcessId(above, out var processId) != 0
                && processId != (uint)Environment.ProcessId
                && !IsCloaked(above)
                && TryGetBounds(above, out var other)
                && Overlaps(bounds, other))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool Overlaps(NativeRect a, NativeRect b) =>
        Math.Min(a.Right, b.Right) > Math.Max(a.Left, b.Left) && Math.Min(a.Bottom, b.Bottom) > Math.Max(a.Top, b.Top);

    /// <summary>The visible frame, without the invisible resize borders that make snapped neighbours overlap.</summary>
    [SupportedOSPlatform("windows")]
    private static bool TryGetBounds(nint window, out NativeRect bounds) =>
        DwmGetWindowAttribute(window, DwmExtendedFrameBounds, out bounds, Marshal.SizeOf<NativeRect>()) >= 0;

    /// <summary>Suspended Store apps and windows on other virtual desktops count as visible but are cloaked.</summary>
    [SupportedOSPlatform("windows")]
    private static bool IsCloaked(nint window) =>
        DwmGetWindowAttribute(window, DwmCloaked, out int cloaked, sizeof(int)) >= 0 && cloaked != 0;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetWindow(nint window, uint command);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowLong(nint window, int index);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [SupportedOSPlatform("windows")]
    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmGetWindowAttribute(nint window, int attribute, out NativeRect value, int size);

    [SupportedOSPlatform("windows")]
    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
