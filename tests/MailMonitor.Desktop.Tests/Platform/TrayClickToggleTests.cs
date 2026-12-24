using MailMonitor.Desktop.Platform;

namespace MailMonitor.Desktop.Tests.Platform;

public sealed class TrayClickToggleTests
{
    private readonly ManualTime _time = new();

    [Theory]
    [InlineData(true, false, false, nameof(TrayClickAction.Hide))]
    [InlineData(true, false, true, nameof(TrayClickAction.Show))] // behind another program: bring it to the front
    [InlineData(true, true, false, nameof(TrayClickAction.Show))] // Settings or a dialog is open
    [InlineData(false, false, false, nameof(TrayClickAction.Show))] // in the tray or minimized
    public void A_click_hides_only_a_window_the_user_can_see(bool isOpen, bool hasOwnedWindows, bool isCovered, string expected) =>
        Assert.Equal(expected, new TrayClickToggle(_time).OnClick(isOpen, hasOwnedWindows, () => isCovered).ToString());

    [Fact]
    public void A_double_click_acts_once_and_a_later_click_toggles_back()
    {
        var toggle = new TrayClickToggle(_time);

        Assert.Equal(TrayClickAction.Show, toggle.OnClick(false, false, () => false));
        _time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(TrayClickAction.None, toggle.OnClick(true, false, () => false));
        _time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(TrayClickAction.Hide, toggle.OnClick(true, false, () => false));
    }

    [Fact]
    public void Windows_side_by_side_do_not_cover_each_other()
    {
        var left = new WindowCoverage.NativeRect(0, 0, 100, 100);

        Assert.False(WindowCoverage.Overlaps(left, new(100, 0, 200, 100)));
        Assert.False(WindowCoverage.Overlaps(left, new(0, 100, 100, 200)));
        Assert.True(WindowCoverage.Overlaps(left, new(99, 99, 200, 200)));
        Assert.True(WindowCoverage.Overlaps(left, new(10, 10, 20, 20)));
    }

    [Fact]
    public void The_real_window_query_does_not_throw()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only.");
            return;
        }

        Assert.False(WindowCoverage.IsCoveredByAnotherProgram(0));
        _ = WindowCoverage.IsCoveredByAnotherProgram(System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle);
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
