using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Core.Tests.Application.Fakes;

/// <summary>
/// Delegates to a <see cref="FakeTimeProvider"/> and records the deadline of every timer created through it, so a test
/// can wait until background code is actually waiting on the fake clock before it advances the clock.
/// </summary>
internal sealed class TimerRecordingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<DateTimeOffset> _deadlines = [];

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            // The deadline is taken under the same lock as the creation so it matches the clock the timer starts on.
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _deadlines.Add(inner.GetUtcNow() + dueTime);
            }

            return timer;
        }
    }

    /// <summary>Whether a timer due at exactly <paramref name="deadline"/> was created.</summary>
    public bool HasTimerDueAt(DateTimeOffset deadline)
    {
        lock (_gate)
        {
            return _deadlines.Contains(deadline);
        }
    }
}
