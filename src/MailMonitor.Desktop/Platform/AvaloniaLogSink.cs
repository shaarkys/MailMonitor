using Avalonia.Logging;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Sends Avalonia's internal diagnostics to the application's logger (Serilog file sink with the redacting
/// formatter, ADR 0011) instead of <c>LogToTrace</c>, whose <c>Trace</c>/<c>OutputDebugString</c> channel is
/// unredacted and readable by any debugger or DebugView on the machine. Only the area, the constant message
/// template and the source type are logged; Avalonia's property values (binding values, which can be message
/// subjects or addresses) are dropped.
/// </summary>
internal sealed partial class AvaloniaLogSink : ILogSink
{
    private readonly Microsoft.Extensions.Logging.ILogger _logger;
    private readonly LogEventLevel _minimumLevel;

    public AvaloniaLogSink(Microsoft.Extensions.Logging.ILogger logger, LogEventLevel minimumLevel = LogEventLevel.Warning)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _minimumLevel = minimumLevel;
    }

    public bool IsEnabled(LogEventLevel level, string area) => level >= _minimumLevel && _logger.IsEnabled(Map(level));

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Write(level, area, source, messageTemplate);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues) =>
        Write(level, area, source, messageTemplate);

    internal static LogLevel Map(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => LogLevel.Trace,
        LogEventLevel.Debug => LogLevel.Debug,
        LogEventLevel.Information => LogLevel.Information,
        LogEventLevel.Warning => LogLevel.Warning,
        LogEventLevel.Error => LogLevel.Error,
        _ => LogLevel.Critical,
    };

    private void Write(LogEventLevel level, string area, object? source, string messageTemplate)
    {
        var logLevel = Map(level);
        if (level < _minimumLevel || !_logger.IsEnabled(logLevel))
        {
            return;
        }

        var sourceType = source?.GetType().Name ?? "-";
        LogAvaloniaEvent(_logger, logLevel, area, messageTemplate, sourceType);
    }

    [LoggerMessage(Message = "Avalonia {Area}: {Template} (source {SourceType})")]
    private static partial void LogAvaloniaEvent(
        Microsoft.Extensions.Logging.ILogger logger,
        LogLevel level,
        string area,
        string template,
        string sourceType);
}
