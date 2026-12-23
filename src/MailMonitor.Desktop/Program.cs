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
using Velopack;

namespace MailMonitor.Desktop;

internal static partial class Program
{
    /// <summary>
    /// Entry point. Handles the calls of the setup program, resolves paths and file logging, enforces one instance per user, then runs
    /// Avalonia. Exit codes: 0 normal (also when another instance was activated), 1 startup failure,
    /// 2 data directories unavailable or (portable mode) not protectable, 3 configuration not loadable.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // Must stay first (before logging and the single-instance guard): the setup program starts the application with
        // hook arguments, and Velopack then ends the process. Updates are never looked for or applied.
        var isInstalled = InstallerHooks.IsInstalled(AppContext.BaseDirectory);
        if (OperatingSystem.IsWindows() && isInstalled)
        {
            VelopackApp.Build()
                .SetArgs(args)
                .SetAutoApplyOnStartup(false)
                .OnBeforeUninstallFastCallback(_ => InstallerHooks.OnUninstall())
                .Run();
        }

        var options = StartupOptions.Parse(args);
        var productName = ProductInfo.ProductName;

        AppPaths paths;
        try
        {
            paths = AppPaths.Resolve(productName, AppContext.BaseDirectory, allowPortable: !isInstalled);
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

        if (isInstalled && File.Exists(Path.Combine(AppContext.BaseDirectory, AppPaths.PortableFlagFileName)))
        {
            LogPortableFlagIgnored(logger, AppPaths.PortableFlagFileName);
        }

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{FileName} is ignored in an installed copy: uninstalling or upgrading would delete the data in the program folder")]
    private static partial void LogPortableFlagIgnored(Microsoft.Extensions.Logging.ILogger logger, string fileName);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Unhandled exception in the UI loop")]
    private static partial void LogFatal(Microsoft.Extensions.Logging.ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Process exiting")]
    private static partial void LogExited(Microsoft.Extensions.Logging.ILogger logger);
}
