using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MailMonitor.Desktop.Platform;

/// <summary>The "do not disturb" switch of the operating system. Call on the UI thread.</summary>
internal interface ISystemDoNotDisturb
{
    /// <summary>The system can tell whether do not disturb is on.</summary>
    bool IsSupported { get; }

    /// <summary>False also when the system cannot tell.</summary>
    bool IsActive();
}

/// <summary>
/// Reads <c>ToastNotificationManagerForUser.NotificationMode</c> (Windows Runtime, newer Windows 11 builds). The popup is an
/// ordinary window, so Windows does not hold it back by itself. The application targets plain <c>net10.0</c> without the
/// Windows Runtime projection, hence the direct interface calls.
/// </summary>
internal sealed unsafe partial class SystemDoNotDisturb : ISystemDoNotDisturb
{
    // ToastNotificationMode: 0 = Unrestricted, 1 = PriorityOnly, 2 = AlarmsOnly.
    private const int Unrestricted = 0;

    private const string FactoryClass = "Windows.UI.Notifications.ToastNotificationManager";

    // IUnknown has 3 methods and IInspectable 3 more; both methods used here are the first of their interface.
    private const int QueryInterfaceSlot = 0;
    private const int ReleaseSlot = 2;
    private const int FirstMethodSlot = 6;

    private static readonly Guid ToastNotificationManagerStatics5 = new("d6f5f569-d40d-407c-8989-88cab42cfd14"); // GetDefault
    private static readonly Guid ToastNotificationManagerForUser3 = new("3efcb176-6cc1-56dc-973b-251f7aacb1c5"); // get_NotificationMode

    public bool IsSupported => OperatingSystem.IsWindows() && TryReadMode(out _);

    public bool IsActive() => OperatingSystem.IsWindows() && TryReadMode(out var mode) && IsRestricted(mode);

    internal static bool IsRestricted(int mode) => mode > Unrestricted;

    /// <summary>False when this Windows version does not have the interface.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool TryReadMode(out int mode)
    {
        mode = Unrestricted;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || WindowsCreateString(FactoryClass, FactoryClass.Length, out var name) < 0)
        {
            return false;
        }

        nint factory = 0, manager = 0, managerForUser = 0;
        try
        {
            if (RoGetActivationFactory(name, ToastNotificationManagerStatics5, out factory) < 0
                || ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(factory, FirstMethodSlot))(factory, &manager) < 0
                || manager == 0)
            {
                return false;
            }

            var id = ToastNotificationManagerForUser3;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(manager, QueryInterfaceSlot))(manager, &id, &managerForUser) < 0)
            {
                return false;
            }

            int value;
            if (((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(managerForUser, FirstMethodSlot))(managerForUser, &value) < 0)
            {
                return false;
            }

            mode = value;
            return true;
        }
        finally
        {
            Release(managerForUser);
            Release(manager);
            Release(factory);
            _ = WindowsDeleteString(name);
        }
    }

    private static void* Method(nint instance, int slot) => (*(void***)instance)[slot];

    private static void Release(nint instance)
    {
        if (instance != 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Method(instance, ReleaseSlot))(instance);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WindowsCreateString(string source, int length, out nint value);

    [SupportedOSPlatform("windows")]
    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WindowsDeleteString(nint value);

    [SupportedOSPlatform("windows")]
    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RoGetActivationFactory(nint className, in Guid interfaceId, out nint factory);
}
