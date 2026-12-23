using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// What the application does when the Velopack installer calls it. Only the uninstall call has an effect: it removes the
/// autostart entry of the copy being uninstalled. There is no update check and no update is ever applied.
/// </summary>
internal static class InstallerHooks
{
    /// <summary>The hook is terminated by the uninstaller after 30 seconds; stay well below that.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True for a copy installed by the setup program: Velopack keeps its <c>Update.exe</c> next to the application folder and
    /// the package manifest <c>sq.version</c> in it. Both are checked, because a portable copy may lie next to any Update.exe.
    /// Portable copies and developer builds skip Velopack completely, because it writes a log file to the user profile.
    /// </summary>
    public static bool IsInstalled(string applicationDirectory) =>
        OperatingSystem.IsWindows()
        && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(applicationDirectory)) is { Length: > 0 } parent
        && File.Exists(Path.Combine(parent, "Update.exe"))
        && File.Exists(Path.Combine(applicationDirectory, "sq.version"));

    /// <summary>Uninstall hook. Never throws: a leftover entry must not stop the uninstallation.</summary>
    public static void OnUninstall()
    {
        var service = WindowsAutoStartService.Create(ProductInfo.ProductName, NullLogger<WindowsAutoStartService>.Instance);
        // There is no logger yet and no user interface; the entry then just points to a missing file, which Windows ignores.
        _ = RemoveOwnAutoStart(service, Timeout);
    }

    /// <summary>Removes the entry when it starts this copy; an entry of another (for example portable) copy is kept.</summary>
    /// <returns>True when an entry was removed.</returns>
    internal static bool RemoveOwnAutoStart(IAutoStartService service, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (!service.IsSupported)
        {
            return false;
        }

        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            // The hook is synchronous by design (Velopack ends the process when it returns) and has no synchronization context.
            return Task.Run(() => RemoveAsync(service, cancellation.Token), cancellation.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> RemoveAsync(IAutoStartService service, CancellationToken cancellationToken)
    {
        var status = await service.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status.State is not (AutoStartState.On or AutoStartState.DisabledBySystem))
        {
            return false;
        }

        await service.SetEnabledAsync(false, startMinimized: false, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
