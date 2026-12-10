using Avalonia;
using MailMonitor.Desktop.Composition;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Infrastructure.Logging;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.Logging;
using Serilog.Extensions.Logging;

namespace MailMonitor.Desktop;

internal static partial class Program
{
    /// <summary>
    /// Entry point. Resolves paths and file logging first, enforces one instance per user, then runs
    /// Avalonia. Exit codes: 0 normal (also when another instance was activated), 1 startup failure,
    /// 2 data directories unavailable or (portable mode) not protectable, 3 configuration not loadable.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        var options = StartupOptions.Parse(args);
        var productName = ProductInfo.ProductName;

        AppPaths paths;
        try
        {
            paths = AppPaths.Resolve(productName, AppContext.BaseDirectory);
            paths.EnsureCreated();
        }
        catch (PortableDataProtectionException ex)
        {
            // Fail closed. No log file is written: the log folder is the unprotected portable folder itself.
            Console.Error.WriteLine($"{productName}: the portable data directory cannot be restricted to the current user ({ex.InnerException?.GetType().Name}).");
            return ShowStartupFailure(args, new StartupFailure(
                Strings.Startup_PortableUnprotectedTitle,
                UiCulture.Format(Strings.Startup_PortableUnprotectedMessage, ex.DirectoryPath, AppPaths.PortableFlagFileName),
                ExitCode: 2));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // No log file can be written yet; stderr and an error window are all that is available.
            Console.Error.WriteLine($"{productName}: the data directories cannot be created ({ex.GetType().Name}).");
            return ShowStartupFailure(args, new StartupFailure(
                Strings.Startup_DataDirectoriesTitle,
                Strings.Startup_DataDirectoriesMessage,
                ExitCode: 2));
        }

        using var fileLogger = LoggingSetup.CreateFileLogger(paths, options.LogLevel);
        using var loggerFactory = new SerilogLoggerFactory(fileLogger, dispose: false);
        var logger = loggerFactory.CreateLogger(typeof(Program).FullName!);

        using var instanceGuard = SingleInstanceGuard.Acquire(productName, loggerFactory.CreateLogger<SingleInstanceGuard>());
        if (!instanceGuard.IsFirstInstance)
        {
            var activated = instanceGuard.SignalFirstInstance();
            LogSecondInstance(logger, activated);
            return 0;
        }

        instanceGuard.StartListening();
        // Avalonia's own diagnostics go to the redacting file logger; LogToTrace (Trace/OutputDebugString) is unredacted.
        Avalonia.Logging.Logger.Sink = new AvaloniaLogSink(loggerFactory.CreateLogger("Avalonia"));
        var context = new AppStartupContext(options, paths, fileLogger, loggerFactory, instanceGuard);
        try
        {
            return BuildAvaloniaApp(() => new App(context)).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFatal(logger, ex);
            return 1;
        }
        finally
        {
            LogExited(logger);
        }
    }

    /// <summary>Used by the Avalonia previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(() => new App());

    // No LogToTrace: see AvaloniaLogSink.
    private static AppBuilder BuildAvaloniaApp(Func<App> createApp) =>
        AppBuilder.Configure(createApp)
            .UsePlatformDetect()
            .WithInterFont();

    /// <summary>Shows <paramref name="failure"/> in an error window and returns its exit code.</summary>
    private static int ShowStartupFailure(string[] args, StartupFailure failure)
    {
        try
        {
            BuildAvaloniaApp(() => new App(failure)).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No window system (for example a headless session): stderr already has the reason.
            Console.Error.WriteLine($"{ProductInfo.ProductName}: the error window cannot be shown ({ex.GetType().Name}).");
        }

        return failure.ExitCode;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Another instance is already running (activated: {Activated}); exiting")]
    private static partial void LogSecondInstance(Microsoft.Extensions.Logging.ILogger logger, bool activated);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Unhandled exception in the UI loop")]
    private static partial void LogFatal(Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Process exiting")]
    private static partial void LogExited(Microsoft.Extensions.Logging.ILogger logger);
}
