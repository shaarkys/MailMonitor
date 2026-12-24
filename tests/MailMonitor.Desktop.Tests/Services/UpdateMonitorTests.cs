using MailMonitor.Core.Configuration;
using MailMonitor.Core.Updates;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Services;

public sealed class UpdateMonitorTests : IDisposable
{
    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly IUpdateChecker _checker = Substitute.For<IUpdateChecker>();
    private readonly ConfigurationUpdater _updater;
    private readonly UpdateMonitor _monitor;

    public UpdateMonitorTests()
    {
        _updater = new ConfigurationUpdater(_store);
        _monitor = new UpdateMonitor(_checker, _updater, _time, NullLogger<UpdateMonitor>.Instance);
        Answer(UpdateCheckStatus.UpToDate);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _monitor.Dispose();
        _updater.Dispose();
    }

    [Fact]
    public async Task Nothing_is_asked_automatically_by_default()
    {
        Assert.False(await _monitor.CheckIfDueAsync(Ct));
        await _checker.DidNotReceiveWithAnyArgs().CheckAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Turned_on_it_asks_once_a_day_and_keeps_the_other_preferences()
    {
        Set(new UpdateSettings { CheckAutomatically = true, IncludePrereleases = true });
        Assert.True(await _monitor.CheckIfDueAsync(Ct));
        await _checker.Received(1).CheckAsync(true, Arg.Any<CancellationToken>());
        Assert.Equal(new UpdateSettings { CheckAutomatically = true, IncludePrereleases = true, LastAutomaticCheckUtc = _time.GetUtcNow() }, _store.Current.Updates);

        _time.Advance(TimeSpan.FromHours(23));
        Assert.False(await _monitor.CheckIfDueAsync(Ct));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.True(await _monitor.CheckIfDueAsync(Ct));
    }

    [Fact]
    public async Task Offline_it_tries_again_and_a_clock_set_back_does_not_stop_it()
    {
        Set(new UpdateSettings { CheckAutomatically = true });
        Answer(UpdateCheckStatus.NetworkError);
        Assert.True(await _monitor.CheckIfDueAsync(Ct));
        Assert.Null(_store.Current.Updates.LastAutomaticCheckUtc);

        Set(new UpdateSettings { CheckAutomatically = true, LastAutomaticCheckUtc = _time.GetUtcNow().AddYears(1) });
        Assert.True(await _monitor.CheckIfDueAsync(Ct));
    }

    [Fact]
    public async Task A_found_version_is_announced_and_kept_when_a_later_check_fails()
    {
        var raised = 0;
        _monitor.Checked += (_, _) => raised++;
        Assert.True(SemanticVersion.TryParse("9.0.0", out var version));
        var update = new AvailableUpdate(version, new Uri("https://github.com/o/r/releases/tag/v9.0.0"), "");
        Answer(UpdateCheckStatus.UpdateAvailable, update);
        await _monitor.CheckAsync(Ct);
        Answer(UpdateCheckStatus.ServerError);
        await _monitor.CheckAsync(Ct);

        Assert.Same(update, _monitor.Available);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task The_schedule_starts_after_the_start_delay_and_stops_cleanly()
    {
        Set(new UpdateSettings { CheckAutomatically = true });
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _checker.When(c => c.CheckAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())).Do(_ => asked.TrySetResult());
        await _monitor.StartAsync(Ct);
        await _checker.DidNotReceiveWithAnyArgs().CheckAsync(false, Arg.Any<CancellationToken>());
        _time.Advance(UpdateMonitor.StartDelay);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await _monitor.StopAsync(Ct);
    }

    private void Set(UpdateSettings updates) => _store.Current = _store.Current with { Updates = updates };

    private void Answer(UpdateCheckStatus status, AvailableUpdate? update = null) =>
        _checker.CheckAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new UpdateCheckResult(status, update));
}
