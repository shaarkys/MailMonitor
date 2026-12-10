using System.Runtime.InteropServices;
using MailMonitor.Core.Platform;

namespace MailMonitor.Desktop.Platform;

/// <summary>Operating-system facts for diagnostics and feature degradation.</summary>
internal sealed class DesktopPlatformInfo : IPlatformInfo
{
    public string OperatingSystem => RuntimeInformation.OSDescription;

    public string Architecture => RuntimeInformation.ProcessArchitecture.ToString();

    /// <summary>
    /// Windows and macOS always have a notification area. Linux needs a StatusNotifierItem host that
    /// cannot be detected reliably, so the tray is treated as unavailable there and closing the main
    /// window exits instead of hiding into an icon the user might never see.
    /// </summary>
    public bool SupportsTrayIcon => System.OperatingSystem.IsWindows() || System.OperatingSystem.IsMacOS();
}
