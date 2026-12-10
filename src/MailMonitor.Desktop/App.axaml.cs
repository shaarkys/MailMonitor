using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MailMonitor.Desktop.Composition;

namespace MailMonitor.Desktop;

internal sealed partial class App : Avalonia.Application
{
    private readonly AppStartupContext? _context;
    private readonly StartupFailure? _failure;

    /// <summary>Used by the designer and headless tests: no host, no windows are started.</summary>
    public App()
    {
    }

    public App(AppStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <summary>Shows only <paramref name="failure"/> and exits with its exit code (no host, no data access).</summary>
    public App(StartupFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        _failure = failure;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (_failure is not null && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime failed)
        {
            failed.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            DesktopShell.ShowFatalErrorDialog(failed, _failure.Title, _failure.Message, _failure.ExitCode);
        }
        else if (_context is not null && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The shell decides when to exit (tray mode keeps running without visible windows).
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // The lifetime's Exit handler keeps the shell alive for the whole session.
            var shell = new DesktopShell(this, desktop, _context);
            desktop.Exit += (_, _) => shell.Dispose();
            _ = shell.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
