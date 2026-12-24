using MailMonitor.Core.Configuration;
using MailMonitor.Core.Updates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Looks for a newer version when the user asks, and once a day when Settings > Updates says so (off by default). It only
/// reports what it found; nothing is downloaded or installed.
/// </summary>
internal sealed partial class UpdateMonitor : IHostedService, IDisposable
{
    /// <summary>The first look at the schedule, away from the busy start.</summary>
    internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(1);

    /// <summary>How often the schedule is looked at; also the delay after a failed automatic check.</summary>
    internal static readonly TimeSpan ScheduleInterval = TimeSpan.FromHours(1);

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly IUpdateChecker _checker;
    private readonly ConfigurationUpdater _configuration;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateMonitor> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;

    public UpdateMonitor(IUpdateChecker checker, ConfigurationUpdater configuration, TimeProvider timeProvider, ILogger<UpdateMonitor> logger)
    {
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _checker = checker;
        _configuration = configuration;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>The newer version found last, or null.</summary>
    public AvailableUpdate? Available { get; private set; }

    /// <summary><see cref="Available"/> was determined again. Raised on any thread.</summary>
    public event EventHandler? Checked;

    /// <summary>Checks now with the saved preferences.</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var settings = (await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false)).Updates ?? new UpdateSettings();
        var result = await _checker.CheckAsync(settings.IncludePrereleases, cancellationToken).ConfigureAwait(false);
        if (result.Status is UpdateCheckStatus.UpToDate or UpdateCheckStatus.UpdateAvailable)
        {
            Available = result.Update;
            Checked?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = RunAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _stopping.Dispose();

    /// <summary>One look at the schedule; true when a check was made.</summary>
    internal async Task<bool> CheckIfDueAsync(CancellationToken cancellationToken)
    {
        var settings = (await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false)).Updates ?? new UpdateSettings();
        var now = _time.GetUtcNow();

        // A last check in the future (clock changed) counts as due.
        if (!settings.CheckAutomatically || (settings.LastAutomaticCheckUtc is { } last && last <= now && now - last < CheckInterval))
        {
            return false;
        }

        var result = await CheckAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status != UpdateCheckStatus.NetworkError)
        {
            await _configuration.UpdateUpdatesAsync(u => u with { LastAutomaticCheckUtc = now }, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var delay = StartDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
                delay = ScheduleInterval;
                await CheckIfDueAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailed(_logger, ex.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The automatic update check failed ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
