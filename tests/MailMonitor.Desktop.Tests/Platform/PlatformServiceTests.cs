using System.Diagnostics;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Desktop.Tests.Platform;

public sealed class ExternalLauncherTests
{
    private readonly List<ProcessStartInfo> _started = [];

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:someone@example.test")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ftp://example.test/file")]
    [InlineData("https://user:password@example.test/")]
    public async Task Refuses_unsafe_urls(string url)
    {
        var launcher = CreateLauncher();

        var opened = await launcher.OpenUrlAsync(new Uri(url), TestContext.Current.CancellationToken);

        Assert.False(opened);
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Refuses_relative_urls()
    {
        var launcher = CreateLauncher();

        Assert.False(await launcher.OpenUrlAsync(new Uri("/relative", UriKind.Relative), TestContext.Current.CancellationToken));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Opens_https_urls_without_argument_parsing()
    {
        var launcher = CreateLauncher();

        var opened = await launcher.OpenUrlAsync(new Uri("https://example.test/path?q=1&x=2"), TestContext.Current.CancellationToken);

        Assert.True(opened);
        var info = Assert.Single(_started);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(info.UseShellExecute);
            Assert.Equal("https://example.test/path?q=1&x=2", info.FileName);
            Assert.Empty(info.Arguments);
        }
        else
        {
            Assert.False(info.UseShellExecute);
            Assert.Single(info.ArgumentList);
        }
    }

    [Fact]
    public async Task Reports_failure_when_the_process_cannot_start()
    {
        var launcher = new ExternalLauncher(new LinkInspector(), NullLogger<ExternalLauncher>.Instance, _ => throw new System.ComponentModel.Win32Exception(2));

        Assert.False(await launcher.OpenUrlAsync(new Uri("https://example.test/"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Opens_only_existing_eml_files()
    {
        var launcher = CreateLauncher();
        var directory = Directory.CreateTempSubdirectory("mm-launcher-");
        try
        {
            var eml = Path.Combine(directory.FullName, "message.eml");
            var exe = Path.Combine(directory.FullName, "payload.exe");
            await File.WriteAllTextAsync(eml, "Subject: x\r\n\r\nbody", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(exe, "MZ", TestContext.Current.CancellationToken);

            Assert.False(await launcher.OpenFileAsync(exe, TestContext.Current.CancellationToken));
            Assert.False(await launcher.OpenFileAsync("message.eml", TestContext.Current.CancellationToken));
            Assert.False(await launcher.OpenFileAsync(Path.Combine(directory.FullName, "missing.eml"), TestContext.Current.CancellationToken));
            Assert.Empty(_started);

            Assert.True(await launcher.OpenFileAsync(eml, TestContext.Current.CancellationToken));
            Assert.Single(_started);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private ExternalLauncher CreateLauncher() =>
        new(new LinkInspector(), NullLogger<ExternalLauncher>.Instance, info =>
        {
            _started.Add(info);
            return true;
        });
}

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public async Task Second_instance_is_detected_and_can_activate_the_first()
    {
        var name = "MailMonitorTest-" + Guid.NewGuid().ToString("N");
        using var first = SingleInstanceGuard.Acquire(name);
        using var second = SingleInstanceGuard.Acquire(name);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ActivationRequested += (_, _) => activated.TrySetResult();

        Assert.True(first.IsFirstInstance);
        Assert.False(second.IsFirstInstance);
        Assert.Throws<InvalidOperationException>(second.StartListening);

        first.StartListening();
        Assert.True(await second.SignalFirstInstanceAsync(TestContext.Current.CancellationToken));
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Signal_fails_when_nobody_listens()
    {
        var name = "MailMonitorTest-" + Guid.NewGuid().ToString("N");
        using var guard = SingleInstanceGuard.Acquire(name);

        Assert.False(await guard.SignalFirstInstanceAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Name_is_released_after_dispose()
    {
        var name = "MailMonitorTest-" + Guid.NewGuid().ToString("N");
        SingleInstanceGuard.Acquire(name).Dispose();

        using var again = SingleInstanceGuard.Acquire(name);
        Assert.True(again.IsFirstInstance);
    }

    [Fact]
    public void Scoped_name_is_safe_and_user_specific()
    {
        var scoped = SingleInstanceGuard.CreateUserScopedName("Mail Monitor/..\\x");

        Assert.Matches("^[A-Za-z0-9-]+$", scoped);
        Assert.NotEqual(scoped, SingleInstanceGuard.CreateUserScopedName("Other"));
        Assert.Equal(scoped, SingleInstanceGuard.CreateUserScopedName("Mail Monitor/..\\x"));
    }
}

public sealed class ServiceTests
{
    [Fact]
    public async Task Debouncer_runs_once_after_quiet_period()
    {
        var time = new FakeTimeProvider();
        var runs = 0;
        using var debouncer = new Debouncer(time, TimeSpan.FromMilliseconds(300), _ =>
        {
            runs++;
            return Task.CompletedTask;
        }, ex => Assert.Fail(ex.ToString()));

        debouncer.Trigger();
        time.Advance(TimeSpan.FromMilliseconds(200));
        debouncer.Trigger();
        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, runs);

        time.Advance(TimeSpan.FromMilliseconds(100));
        await debouncer.LastRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Debouncer_cancel_and_dispose_prevent_runs()
    {
        var time = new FakeTimeProvider();
        var runs = 0;
        var debouncer = new Debouncer(time, TimeSpan.FromSeconds(1), _ =>
        {
            runs++;
            return Task.CompletedTask;
        }, ex => Assert.Fail(ex.ToString()));

        debouncer.Trigger();
        debouncer.Cancel();
        time.Advance(TimeSpan.FromSeconds(2));
        await debouncer.LastRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        debouncer.Dispose();
        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task Debouncer_reports_action_errors()
    {
        var time = new FakeTimeProvider();
        Exception? reported = null;
        using var debouncer = new Debouncer(time, TimeSpan.Zero, _ => throw new InvalidOperationException("boom"), ex => reported = ex);

        debouncer.Trigger();
        await debouncer.LastRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.IsType<InvalidOperationException>(reported);
    }

    [Fact]
    public void Startup_options_parse_known_switches()
    {
        var options = StartupOptions.Parse(["--demo", "--MINIMIZED", "--log-level=debug", "--unknown", "--log-level=nonsense"]);

        Assert.True(options.Demo);
        Assert.True(options.StartMinimized);
        Assert.Equal(LogLevel.Debug, options.LogLevel);
        Assert.Equal(2, options.IgnoredArgumentCount);
    }

    [Fact]
    public void Startup_options_default_to_normal_start()
    {
        var options = StartupOptions.Parse([]);

        Assert.False(options.Demo);
        Assert.False(options.StartMinimized);
        Assert.Equal(LogLevel.Information, options.LogLevel);
    }

    [Fact]
    public async Task Limited_stream_rejects_data_beyond_the_cap()
    {
        using var stream = new LimitedMemoryStream(10);
        stream.Write(new byte[8]);
        await stream.WriteAsync(new byte[2], TestContext.Current.CancellationToken);

        Assert.Equal(10, stream.Length);
        Assert.Throws<MessageTooLargeException>(() => stream.WriteByte(1));
        Assert.Throws<MessageTooLargeException>(() => stream.Write(new byte[1], 0, 1));
        await Assert.ThrowsAsync<MessageTooLargeException>(() => stream.WriteAsync(new byte[1], 0, 1, TestContext.Current.CancellationToken));
        Assert.Throws<MessageTooLargeException>(() => stream.SetLength(11));
    }

    [Fact]
    public void Icon_pixels_contain_an_opaque_envelope_and_a_paused_badge()
    {
        var normal = AppIconFactory.RenderPixels(paused: false);
        var paused = AppIconFactory.RenderPixels(paused: true);

        Assert.Equal(AppIconFactory.Size * AppIconFactory.Size, normal.Length);
        Assert.Equal(0u, normal[0] >> 24);
        Assert.Equal(0xFFu, normal[(16 * AppIconFactory.Size) + 8] >> 24);
        Assert.NotEqual(normal, paused);
    }
}
