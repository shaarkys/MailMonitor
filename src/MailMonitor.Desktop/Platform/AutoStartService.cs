using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Services;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>Autostart where it is not available (other operating systems, a host that is not the application itself).</summary>
internal sealed class UnsupportedAutoStartService : IAutoStartService
{
    public bool IsSupported => false;

    public Task<AutoStartStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AutoStartStatus(AutoStartState.Off));

    public Task<AutoStartStatus> SetEnabledAsync(bool enabled, bool startMinimized, CancellationToken cancellationToken) =>
        throw new PlatformNotSupportedException("Autostart is not supported on this platform.");

    public Task<bool> RepairAsync(CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>
/// Autostart through the current user's Run entry: the quoted path of the running executable, plus
/// <see cref="StartupOptions.MinimizedArgument"/> when it should start in the tray. The entry is written only when the user
/// changes the option, or by <see cref="RepairAsync"/>, which never runs for a developer build.
/// </summary>
internal sealed partial class WindowsAutoStartService : IAutoStartService
{
    /// <summary>Windows ignores longer commands of a Run entry (documented limit).</summary>
    internal const int MaxCommandLength = 260;

    private readonly IAutoStartRegistry _registry;
    private readonly string _entryName;
    private readonly string _executablePath;
    private readonly bool _isDeveloperBuild;
    private readonly Func<string, bool> _fileExists;
    private readonly ILogger _logger;

    public WindowsAutoStartService(
        IAutoStartRegistry registry,
        string entryName,
        string executablePath,
        bool isDeveloperBuild,
        ILogger<WindowsAutoStartService> logger,
        Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _entryName = entryName;
        _executablePath = executablePath;
        _isDeveloperBuild = isDeveloperBuild;
        _logger = logger;
        _fileExists = fileExists ?? File.Exists;
    }

    public bool IsSupported => true;

    /// <summary>
    /// The service for the running process. Supported only on Windows and only when the process is the application's own
    /// executable: under <c>dotnet MailMonitor.dll</c> or a test host the path to register would be wrong.
    /// </summary>
    public static IAutoStartService Create(string entryName, ILogger<WindowsAutoStartService> logger)
    {
        var assemblyName = typeof(WindowsAutoStartService).Assembly.GetName().Name;
        if (!OperatingSystem.IsWindows()
            || Environment.ProcessPath is not { Length: > 0 } path
            || !string.Equals(Path.GetFileNameWithoutExtension(path), assemblyName, StringComparison.OrdinalIgnoreCase))
        {
            return new UnsupportedAutoStartService();
        }

        return new WindowsAutoStartService(new WindowsAutoStartRegistry(), entryName, path, IsDeveloperBuild(path), logger);
    }

    // Registry access is quick but still I/O, so it never runs on the UI thread.
    public Task<AutoStartStatus> GetStatusAsync(CancellationToken cancellationToken) => Task.Run(ReadStatus, cancellationToken);

    public Task<AutoStartStatus> SetEnabledAsync(bool enabled, bool startMinimized, CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            if (enabled)
            {
                var command = BuildCommand(_executablePath, startMinimized);
                if (command.Length > MaxCommandLength)
                {
                    throw new PathTooLongException("The path of the executable is too long for an autostart entry.");
                }

                _registry.WriteCommand(_entryName, command);
            }
            else
            {
                _registry.DeleteCommand(_entryName);
            }

            var status = ReadStatus();
            LogChanged(_logger, enabled, status.State);
            return status;
        },
        cancellationToken);

    public Task<bool> RepairAsync(CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            if (_isDeveloperBuild
                || ParseCommand(_registry.ReadCommand(_entryName)) is not { } registered
                || _fileExists(registered.Executable))
            {
                return false;
            }

            var command = BuildCommand(_executablePath, registered.StartsMinimized);
            if (command.Length > MaxCommandLength)
            {
                return false;
            }

            _registry.WriteCommand(_entryName, command);
            LogRepaired(_logger);
            return true;
        },
        cancellationToken);

    internal static string BuildCommand(string executablePath, bool startMinimized) =>
        startMinimized ? $"\"{executablePath}\" {StartupOptions.MinimizedArgument}" : $"\"{executablePath}\"";

    /// <summary>Splits a Run command into the executable and its minimized option; null when there is no executable.</summary>
    internal static (string Executable, bool StartsMinimized)? ParseCommand(string? command)
    {
        var text = command?.Trim() ?? string.Empty;
        string executable;
        string arguments;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end < 0)
            {
                return null;
            }

            executable = text[1..end];
            arguments = text[(end + 1)..];
        }
        else
        {
            // Entries of this application are always quoted; an unquoted one was written by hand.
            var end = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            var length = end < 0 ? text.Length : end + 4;
            executable = text[..length];
            arguments = text[length..];
        }

        return string.IsNullOrWhiteSpace(executable)
            ? null
            : (executable, StartupOptions.Parse(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)).StartMinimized);
    }

    /// <summary>
    /// The first byte of a StartupApproved value is even (2, 6) for an enabled and odd (3, 7) for a disabled entry. The format
    /// is not documented; a missing or empty value means enabled.
    /// </summary>
    internal static bool IsDisabledBySystem(byte[]? approval) => approval is { Length: > 0 } && (approval[0] & 1) == 1;

    /// <summary>A debug build, or an executable in a build output folder (<c>bin</c> or <c>obj</c> in its path).</summary>
    internal static bool IsDeveloperBuild(string executablePath)
    {
#if DEBUG
        _ = executablePath;
        return true;
#else
        return IsBuildOutputPath(executablePath);
#endif
    }

    internal static bool IsBuildOutputPath(string executablePath) =>
        (Path.GetDirectoryName(executablePath) ?? string.Empty)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private AutoStartStatus ReadStatus()
    {
        if (ParseCommand(_registry.ReadCommand(_entryName)) is not { } registered)
        {
            return new AutoStartStatus(AutoStartState.Off);
        }

        var state = !string.Equals(registered.Executable, _executablePath, StringComparison.OrdinalIgnoreCase) ? AutoStartState.OtherExecutable
            : IsDisabledBySystem(_registry.ReadApproval(_entryName)) ? AutoStartState.DisabledBySystem
            : AutoStartState.On;
        return new AutoStartStatus(state, registered.StartsMinimized, registered.Executable);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Autostart changed (requested: {Enabled}); state is now {State}")]
    private static partial void LogChanged(ILogger logger, bool enabled, AutoStartState state);

    [LoggerMessage(Level = LogLevel.Information, Message = "The autostart entry pointed to a missing executable and was repaired")]
    private static partial void LogRepaired(ILogger logger);
}
