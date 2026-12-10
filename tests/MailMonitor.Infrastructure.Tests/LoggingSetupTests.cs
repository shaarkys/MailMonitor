using MailMonitor.Infrastructure.Logging;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Tests;

public sealed class LoggingSetupTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppPaths _paths;

    public LoggingSetupTests()
    {
        _paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("logs"), _temp.Combine("s"));
    }

    public void Dispose() => _temp.Dispose();

    private string ReadAllLogs()
    {
        var files = Directory.GetFiles(_paths.LogDirectory, "mailmonitor-*.log");
        Assert.NotEmpty(files);
        return string.Concat(files.Select(File.ReadAllText));
    }

    [Fact]
    public void Serilog_file_logger_redacts_secrets_before_writing()
    {
        using (var logger = LoggingSetup.CreateFileLogger(_paths, LogLevel.Information))
        {
            logger.Information("Request header Authorization: Bearer abc.def.ghi");
            logger.Information("Form body grant_type=refresh&password=hunter2");
            logger.Information("Message from {Sender}", "john.doe@example.com");
            logger.Error(new InvalidOperationException("refresh_token=rt-SECRET-123 failed"), "Token refresh failed");
            logger.Debug("Debug line below the minimum level");
        }

        var text = ReadAllLogs();
        Assert.DoesNotContain("abc.def.ghi", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("john.doe@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rt-SECRET-123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Debug line", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
        Assert.Contains("Token refresh failed", text, StringComparison.Ordinal);
        Assert.Contains("[INF]", text, StringComparison.Ordinal);
        Assert.Contains("[ERR]", text, StringComparison.Ordinal);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[INF\]", text);
    }

    [Fact]
    public void Microsoft_logging_builder_routes_through_the_redacting_file_logger()
    {
        using (var factory = LoggerFactory.Create(builder => builder.AddMailMonitorFileLogging(_paths, LogLevel.Information)))
        {
            var logger = factory.CreateLogger("MailMonitor.Tests.Category");
#pragma warning disable CA1848, CA2254 // Direct calls keep the test readable.
            logger.LogWarning("Login for {User} with password={Password}", "jane@example.org", "s3cr3t!");
            logger.LogDebug("hidden debug");
#pragma warning restore CA1848, CA2254
        }

        var text = ReadAllLogs();
        Assert.Contains("MailMonitor.Tests.Category", text, StringComparison.Ordinal);
        Assert.Contains("[WRN]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t!", text, StringComparison.Ordinal);
        Assert.DoesNotContain("jane@example.org", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden debug", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_redactor_is_applied_and_a_failing_redactor_never_leaks_text()
    {
        using (var logger = LoggingSetup.CreateFileLogger(_paths, LogLevel.Information, text => text!.Replace("alpha", "<gone>", StringComparison.Ordinal)))
        {
            logger.Information("alpha beta");
        }

        using (var failing = LoggingSetup.CreateFileLogger(_paths, LogLevel.Information, _ => throw new InvalidOperationException("boom")))
        {
            failing.Information("very-private-value");
        }

        var text = ReadAllLogs();
        Assert.Contains("<gone> beta", text, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", text, StringComparison.Ordinal);
        Assert.DoesNotContain("very-private-value", text, StringComparison.Ordinal);
        Assert.Contains("could not be redacted", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LogLevel.Trace, Serilog.Events.LogEventLevel.Verbose)]
    [InlineData(LogLevel.Information, Serilog.Events.LogEventLevel.Information)]
    [InlineData(LogLevel.Critical, Serilog.Events.LogEventLevel.Fatal)]
    [InlineData(LogLevel.None, Serilog.Events.LogEventLevel.Fatal)]
    public void Levels_map_to_serilog(LogLevel level, Serilog.Events.LogEventLevel expected) =>
        Assert.Equal(expected, LoggingSetup.ToSerilogLevel(level));
}
