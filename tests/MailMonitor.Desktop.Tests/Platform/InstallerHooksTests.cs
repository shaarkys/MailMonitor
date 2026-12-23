using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Platform;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.Platform;

/// <summary>The uninstall hook over a substituted autostart service, and the detection of an installed copy.</summary>
public sealed class InstallerHooksTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAutoStartService _service = Substitute.For<IAutoStartService>();

    [Theory]
    [InlineData(AutoStartState.On, true)]
    [InlineData(AutoStartState.DisabledBySystem, true)]
    [InlineData(AutoStartState.Off, false)]
    [InlineData(AutoStartState.OtherExecutable, false)]
    public async Task Uninstall_removes_only_the_entry_of_this_copy(AutoStartState state, bool removed)
    {
        _service.IsSupported.Returns(true);
        _service.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AutoStartStatus(state));
        _service.SetEnabledAsync(Arg.Is(false), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new AutoStartStatus(AutoStartState.Off));

        Assert.Equal(removed, InstallerHooks.RemoveOwnAutoStart(_service, Timeout));

        await _service.Received(removed ? 1 : 0).SetEnabledAsync(Arg.Is(false), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _service.DidNotReceive().SetEnabledAsync(Arg.Is(true), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Uninstall_does_nothing_where_autostart_is_not_supported()
    {
        _service.IsSupported.Returns(false);

        Assert.False(InstallerHooks.RemoveOwnAutoStart(_service, Timeout));

        await _service.DidNotReceiveWithAnyArgs().GetStatusAsync(Ct);
    }

    [Fact]
    public void A_registry_failure_does_not_stop_the_uninstallation()
    {
        _service.IsSupported.Returns(true);
        _service.GetStatusAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new UnauthorizedAccessException());

        Assert.False(InstallerHooks.RemoveOwnAutoStart(_service, Timeout));
    }

    [Fact]
    public void Only_a_copy_with_the_updater_and_the_package_manifest_counts_as_installed()
    {
        var root = Directory.CreateTempSubdirectory("mm-hooks-");
        try
        {
            var application = root.CreateSubdirectory("current").FullName;
            Assert.False(InstallerHooks.IsInstalled(application));

            // A portable copy unpacked next to somebody else's Update.exe has no package manifest.
            File.WriteAllText(Path.Combine(root.FullName, "Update.exe"), string.Empty);
            Assert.False(InstallerHooks.IsInstalled(application));

            File.WriteAllText(Path.Combine(application, "sq.version"), string.Empty);

            Assert.Equal(OperatingSystem.IsWindows(), InstallerHooks.IsInstalled(application));
            Assert.Equal(OperatingSystem.IsWindows(), InstallerHooks.IsInstalled(application + Path.DirectorySeparatorChar));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
