using Xunit;
using System.Diagnostics;

namespace MailMonitor.Core.Tests.Application.Fakes;

/// <summary>Polling helpers for tests that observe background work (real time, bounded).</summary>
internal static class TestWait
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task UntilAsync(Func<bool> condition, string description)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > Timeout)
            {
                Assert.Fail("Timed out waiting for: " + description);
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Gives background work a short real-time window to do something it must not do.</summary>
    public static Task SettleAsync() => Task.Delay(150, TestContext.Current.CancellationToken);
}
