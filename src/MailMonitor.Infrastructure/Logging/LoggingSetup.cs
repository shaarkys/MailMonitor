using System.Globalization;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Security.Redaction;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Formatting;

namespace MailMonitor.Infrastructure.Logging;

/// <summary>
/// Rolling file logging. Every rendered event (message and exception text) passes through a
/// redactor before it reaches the file, so credentials and, by default, e-mail addresses never
/// hit the disk even when a caller logs something it should not have.
/// </summary>
public static class LoggingSetup
{
    public const string FileNamePattern = "mailmonitor-.log";

    public const long FileSizeLimitBytes = 10 * 1024 * 1024;

    public const int RetainedFileCountLimit = 14;

    /// <summary>Creates a Serilog file logger writing to <see cref="AppPaths.LogDirectory"/>.</summary>
    /// <param name="redactor">Redaction function; defaults to <see cref="SensitiveDataRedactor.Redact(string?)"/>.</param>
    public static Serilog.Core.Logger CreateFileLogger(AppPaths paths, LogLevel minimumLevel, Func<string?, string>? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        AppPaths.CreatePrivateDirectory(paths.LogDirectory);

        var formatter = new RedactingTextFormatter(redactor ?? SensitiveDataRedactor.Redact);
        var configuration = new LoggerConfiguration()
            .MinimumLevel.Is(ToSerilogLevel(minimumLevel))
            .WriteTo.File(
                formatter,
                Path.Combine(paths.LogDirectory, FileNamePattern),
                fileSizeLimitBytes: FileSizeLimitBytes,
                shared: false,
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: RetainedFileCountLimit);

        return configuration.CreateLogger();
    }

    /// <summary>Routes Microsoft.Extensions.Logging output to the redacting rolling file logger.</summary>
    public static ILoggingBuilder AddMailMonitorFileLogging(this ILoggingBuilder builder, AppPaths paths, LogLevel minimumLevel)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(paths);

        var logger = CreateFileLogger(paths, minimumLevel);
        builder.SetMinimumLevel(minimumLevel);
        return builder.AddSerilog(logger, dispose: true);
    }

    internal static LogEventLevel ToSerilogLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => LogEventLevel.Verbose,
        LogLevel.Debug => LogEventLevel.Debug,
        LogLevel.Information => LogEventLevel.Information,
        LogLevel.Warning => LogEventLevel.Warning,
        LogLevel.Error => LogEventLevel.Error,
        LogLevel.Critical => LogEventLevel.Fatal,

        // LogLevel.None: emit nothing below Fatal (Serilog has no "off" level).
        _ => LogEventLevel.Fatal,
    };
}

/// <summary>
/// Renders "UTC timestamp [level] source: message" plus the exception, then redacts the whole
/// rendered text before writing it. Redaction runs on the final text so that values arriving via
/// structured properties, exception messages or stack data are covered as well.
/// </summary>
internal sealed class RedactingTextFormatter : ITextFormatter
{
    private readonly Func<string?, string> _redactor;

    public RedactingTextFormatter(Func<string?, string> redactor)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        _redactor = redactor;
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        using var buffer = new StringWriter(CultureInfo.InvariantCulture);
        buffer.Write(logEvent.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        buffer.Write(" [");
        buffer.Write(LevelAbbreviation(logEvent.Level));
        buffer.Write("] ");
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string sourceContext })
        {
            buffer.Write(sourceContext);
            buffer.Write(": ");
        }

        logEvent.RenderMessage(buffer, CultureInfo.InvariantCulture);
        if (logEvent.Exception is { } exception)
        {
            buffer.WriteLine();
            buffer.Write(exception.ToString());
        }

        string redacted;
        try
        {
            redacted = _redactor(buffer.ToString());
        }
#pragma warning disable CA1031 // A failing redactor must never let unredacted text through nor crash logging.
        catch (Exception)
#pragma warning restore CA1031
        {
            redacted = "[REDACTED: log event could not be redacted]";
        }

        output.Write(redacted);
        output.WriteLine();
    }

    private static string LevelAbbreviation(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        _ => "FTL",
    };
}
