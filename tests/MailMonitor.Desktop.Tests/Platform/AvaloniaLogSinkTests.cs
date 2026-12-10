using Avalonia.Logging;
using MailMonitor.Desktop.Platform;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Tests.Platform;

public sealed class AvaloniaLogSinkTests
{
    [Fact]
    public void Warnings_are_forwarded_without_property_values()
    {
        var logger = new RecordingLogger();
        var sink = new AvaloniaLogSink(logger);

        sink.Log(LogEventLevel.Warning, LogArea.Binding, new object(), "Error in binding to {Target}: {Value}", "TextBlock", "Subject: salary review john@example.com");

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(LogArea.Binding, entry.Message, StringComparison.Ordinal);
        Assert.Contains("Error in binding to {Target}: {Value}", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("salary", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("john@example.com", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Events_below_the_minimum_level_are_dropped()
    {
        var logger = new RecordingLogger();
        var sink = new AvaloniaLogSink(logger);

        Assert.False(sink.IsEnabled(LogEventLevel.Information, LogArea.Layout));
        sink.Log(LogEventLevel.Debug, LogArea.Layout, null, "Measure {Control}");

        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose, LogLevel.Trace)]
    [InlineData(LogEventLevel.Debug, LogLevel.Debug)]
    [InlineData(LogEventLevel.Information, LogLevel.Information)]
    [InlineData(LogEventLevel.Warning, LogLevel.Warning)]
    [InlineData(LogEventLevel.Error, LogLevel.Error)]
    [InlineData(LogEventLevel.Fatal, LogLevel.Critical)]
    public void Levels_are_mapped(LogEventLevel avalonia, LogLevel expected) =>
        Assert.Equal(expected, AvaloniaLogSink.Map(avalonia));

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
