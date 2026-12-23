using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Command-line switches: <c>--demo</c> seeds demo accounts when none exist, <c>--minimized</c> starts
/// hidden (in the tray when available) and <c>--log-level=&lt;Trace|Debug|Information|Warning|Error&gt;</c>
/// changes the file log level. Unknown arguments are ignored.
/// </summary>
internal sealed record StartupOptions
{
    /// <summary>Starts hidden in the tray; also part of the autostart command.</summary>
    public const string MinimizedArgument = "--minimized";

    public bool Demo { get; init; }

    public bool StartMinimized { get; init; }

    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    public int IgnoredArgumentCount { get; init; }

    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = new StartupOptions();
        var ignored = 0;
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (string.Equals(arg, "--demo", StringComparison.OrdinalIgnoreCase))
            {
                options = options with { Demo = true };
            }
            else if (string.Equals(arg, MinimizedArgument, StringComparison.OrdinalIgnoreCase))
            {
                options = options with { StartMinimized = true };
            }
            else if (arg.StartsWith("--log-level=", StringComparison.OrdinalIgnoreCase)
                && Enum.TryParse<LogLevel>(arg["--log-level=".Length..], ignoreCase: true, out var level)
                && level is >= LogLevel.Trace and <= LogLevel.Critical)
            {
                options = options with { LogLevel = level };
            }
            else
            {
                ignored++;
            }
        }

        return options with { IgnoredArgumentCount = ignored };
    }
}
