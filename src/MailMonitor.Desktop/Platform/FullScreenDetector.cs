using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MailMonitor.Desktop.Platform;

/// <summary>Tells whether a popup would disturb a full-screen application or a presentation.</summary>
internal interface IFullScreenDetector
{
    bool IsFullScreenActive();
}

/// <summary>
/// Asks the Windows shell (<c>SHQueryUserNotificationState</c>). On other systems, and when the shell cannot answer,
/// nothing is reported as full screen.
/// </summary>
internal sealed partial class FullScreenDetector : IFullScreenDetector
{
    // QUERY_USER_NOTIFICATION_STATE (shellapi.h).
    private const int Busy = 2; // full-screen application or presentation settings
    private const int RunningDirect3DFullScreen = 3;
    private const int PresentationMode = 4;

    public bool IsFullScreenActive() =>
        OperatingSystem.IsWindows() && SHQueryUserNotificationState(out var state) >= 0 && IsFullScreenState(state);

    internal static bool IsFullScreenState(int state) => state is Busy or RunningDirect3DFullScreen or PresentationMode;

    [SupportedOSPlatform("windows")]
    [LibraryImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SHQueryUserNotificationState(out int state);
}
