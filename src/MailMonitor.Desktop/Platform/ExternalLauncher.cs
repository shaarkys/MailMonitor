using System.ComponentModel;
using System.Diagnostics;
using MailMonitor.Core.Platform;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Opens URLs and files with the operating system's default handler. Only http and https URLs whose
/// <see cref="LinkInspector"/> verdict is not <see cref="LinkVerdict.Block"/> are ever passed on, and
/// arguments are handed over as a single argument (never through a shell command line).
/// </summary>
internal sealed partial class ExternalLauncher : IExternalLauncher
{
    private readonly LinkInspector _linkInspector;
    private readonly ILogger<ExternalLauncher> _logger;
    private readonly Func<ProcessStartInfo, bool> _startProcess;

    public ExternalLauncher(LinkInspector linkInspector, ILogger<ExternalLauncher> logger)
        : this(linkInspector, logger, StartProcess)
    {
    }

    /// <param name="startProcess">Starts the process; replaced in tests so nothing is launched.</param>
    internal ExternalLauncher(LinkInspector linkInspector, ILogger<ExternalLauncher> logger, Func<ProcessStartInfo, bool> startProcess)
    {
        ArgumentNullException.ThrowIfNull(linkInspector);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(startProcess);
        _linkInspector = linkInspector;
        _logger = logger;
        _startProcess = startProcess;
    }

    public Task<bool> OpenUrlAsync(Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();

        if (!uri.IsAbsoluteUri)
        {
            LogUrlRejected(_logger, "relative", "not absolute");
            return Task.FromResult(false);
        }

        var inspection = _linkInspector.Inspect(uri.OriginalString, displayText: null);
        if (inspection.Verdict == LinkVerdict.Block || inspection.Uri is not { } safeUri)
        {
            LogUrlRejected(_logger, inspection.Scheme, inspection.Risks.ToString());
            return Task.FromResult(false);
        }

        if (safeUri.Scheme != Uri.UriSchemeHttp && safeUri.Scheme != Uri.UriSchemeHttps)
        {
            LogUrlRejected(_logger, safeUri.Scheme, "scheme not allowed");
            return Task.FromResult(false);
        }

        return Task.FromResult(Launch(safeUri.AbsoluteUri, "url"));
    }

    public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        // Only explicitly saved messages are opened; anything else could be an executable.
        if (!Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetExtension(path), ".eml", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path))
        {
            LogFileRejected(_logger);
            return Task.FromResult(false);
        }

        return Task.FromResult(Launch(path, "file"));
    }

    internal static ProcessStartInfo CreateStartInfo(string target)
    {
        if (OperatingSystem.IsWindows())
        {
            // The shell resolves the default browser / mail handler. FileName is the whole target,
            // so no argument parsing is involved.
            return new ProcessStartInfo(target) { UseShellExecute = true };
        }

        var opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        var startInfo = new ProcessStartInfo(opener) { UseShellExecute = false };
        startInfo.ArgumentList.Add(target);
        return startInfo;
    }

    private static bool StartProcess(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo);
        return true;
    }

    private bool Launch(string target, string kind)
    {
        try
        {
            var started = _startProcess(CreateStartInfo(target));
            LogLaunched(_logger, kind, started);
            return started;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or PlatformNotSupportedException)
        {
            LogLaunchFailed(_logger, kind, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused to open a URL (scheme {Scheme}, reason {Reason})")]
    private static partial void LogUrlRejected(ILogger logger, string scheme, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused to open a file that is not an existing, fully qualified .eml file")]
    private static partial void LogFileRejected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handed a {Kind} to the operating system (started: {Started})")]
    private static partial void LogLaunched(ILogger logger, string kind, bool started);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening a {Kind} failed ({ErrorType})")]
    private static partial void LogLaunchFailed(ILogger logger, string kind, string errorType);
}
