using System.Runtime.Versioning;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace MailMonitor.Desktop.Tests.Platform;

/// <summary>Autostart logic over an in-memory registry, and the Windows registry class on a throw-away key.</summary>
public sealed class AutoStartTests
{
    private const string Entry = "MailMonitorTest";
    private const string Executable = @"C:\Apps\Mail Monitor\MailMonitor.exe";
    private const string OtherExecutable = @"D:\Old copy\MailMonitor.exe";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeAutoStartRegistry _registry = new();
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase) { Executable };

    [Theory]
    [InlineData(true, "\"" + Executable + "\" --minimized")]
    [InlineData(false, "\"" + Executable + "\"")]
    public async Task Enabling_registers_the_quoted_executable(bool minimized, string expected)
    {
        var service = Create();
        Assert.Equal(AutoStartState.Off, (await service.GetStatusAsync(Ct)).State);

        var status = await service.SetEnabledAsync(true, minimized, Ct);

        Assert.Equal(expected, _registry.Commands[Entry]);
        Assert.Equal(new AutoStartStatus(AutoStartState.On, minimized, Executable), status);
        Assert.Equal(status, await service.GetStatusAsync(Ct));
    }

    [Fact]
    public async Task Disabling_removes_only_the_own_entry()
    {
        _registry.Commands["Other"] = "other.exe";
        var service = Create();
        await service.SetEnabledAsync(true, true, Ct);

        Assert.Equal(AutoStartState.Off, (await service.SetEnabledAsync(false, true, Ct)).State);

        Assert.Equal(["Other"], _registry.Commands.Keys);
    }

    [Fact]
    public async Task An_entry_disabled_in_the_task_manager_is_reported_and_not_overridden()
    {
        byte[] approval = [3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];
        _registry.Approvals[Entry] = approval;

        var status = await Create().SetEnabledAsync(true, false, Ct);

        Assert.Equal(AutoStartState.DisabledBySystem, status.State);
        Assert.Same(approval, _registry.Approvals[Entry]);
        Assert.Equal(3, approval[0]);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(new byte[0], false)]
    [InlineData(new byte[] { 2, 0 }, false)]
    [InlineData(new byte[] { 6, 0 }, false)]
    [InlineData(new byte[] { 3, 0 }, true)]
    [InlineData(new byte[] { 7, 0 }, true)]
    public void The_approval_value_is_interpreted(byte[]? value, bool disabled) =>
        Assert.Equal(disabled, WindowsAutoStartService.IsDisabledBySystem(value));

    [Fact]
    public async Task Another_registered_copy_is_reported()
    {
        _registry.Commands[Entry] = $"\"{OtherExecutable}\" --minimized";

        Assert.Equal(new AutoStartStatus(AutoStartState.OtherExecutable, true, OtherExecutable), await Create().GetStatusAsync(Ct));
    }

    [Theory]
    [InlineData(false, true, true)] // missing executable: repaired
    [InlineData(true, true, false)] // the other copy still exists: left alone
    [InlineData(false, false, false)] // nothing registered: never created
    public async Task Repair_only_replaces_an_entry_whose_executable_is_gone(bool exists, bool registered, bool repaired)
    {
        var before = $"\"{OtherExecutable}\" --minimized";
        if (registered)
        {
            _registry.Commands[Entry] = before;
        }

        if (exists)
        {
            _files.Add(OtherExecutable);
        }

        Assert.Equal(repaired, await Create().RepairAsync(Ct));

        Assert.Equal(
            !registered ? null : repaired ? $"\"{Executable}\" --minimized" : before,
            _registry.Commands.GetValueOrDefault(Entry));
    }

    [Fact]
    public async Task A_developer_build_never_repairs()
    {
        _registry.Commands[Entry] = $"\"{OtherExecutable}\"";

        Assert.False(await Create(developerBuild: true).RepairAsync(Ct));

        Assert.Equal(0, _registry.Writes);
    }

    [Theory]
    [InlineData(@"C:\src\app\bin\Debug\net10.0\MailMonitor.exe", true)]
    [InlineData(@"C:\artifacts\BIN\app\release\MailMonitor.exe", true)]
    [InlineData(@"C:\Apps\Binary\MailMonitor.exe", false)]
    public void Build_output_folders_are_recognized(string path, bool expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        Assert.Equal(expected, WindowsAutoStartService.IsBuildOutputPath(path));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("  ", null, false)]
    [InlineData("\"\"", null, false)]
    [InlineData("\"C:\\never closed", null, false)]
    [InlineData("\"C:\\a b\\x.exe\" --MINIMIZED", @"C:\a b\x.exe", true)]
    [InlineData("C:\\a b\\x.exe --minimized", @"C:\a b\x.exe", true)]
    [InlineData("\"C:\\--minimized\\x.exe\"", @"C:\--minimized\x.exe", false)]
    public void Commands_are_parsed(string? command, string? executable, bool minimized)
    {
        var parsed = WindowsAutoStartService.ParseCommand(command);

        Assert.Equal(executable, parsed?.Executable);
        Assert.Equal(minimized, parsed?.StartsMinimized ?? false);
    }

    [Fact]
    public async Task A_command_windows_would_ignore_is_refused()
    {
        var service = Create(@"C:\" + new string('x', 300) + ".exe");

        await Assert.ThrowsAsync<PathTooLongException>(() => service.SetEnabledAsync(true, false, Ct));

        Assert.Equal(0, _registry.Writes);
    }

    [Fact]
    public async Task Registry_failures_are_not_hidden()
    {
        _registry.Failure = new UnauthorizedAccessException();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Create().SetEnabledAsync(true, false, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Create().GetStatusAsync(Ct));
    }

    [Fact]
    public async Task The_test_host_is_not_the_application_so_autostart_is_unsupported()
    {
        var service = WindowsAutoStartService.Create(Entry, NullLogger<WindowsAutoStartService>.Instance);

        Assert.False(service.IsSupported);
        Assert.False(await service.RepairAsync(Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.SetEnabledAsync(true, false, Ct));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void The_windows_registry_class_reads_writes_and_deletes_on_a_throwaway_key()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows registry.");
        var root = @"Software\MailMonitorTests-" + Guid.NewGuid().ToString("N");
        try
        {
            var registry = new WindowsAutoStartRegistry(root + @"\Run", root + @"\Approved");
            Assert.Null(registry.ReadCommand(Entry));
            Assert.Null(registry.ReadApproval(Entry));
            registry.DeleteCommand(Entry); // nothing there: no error

            registry.WriteCommand(Entry, "\"C:\\x.exe\"");
            Assert.Equal("\"C:\\x.exe\"", registry.ReadCommand(Entry));
            using (var key = Registry.CurrentUser.CreateSubKey(root + @"\Approved"))
            {
                key.SetValue(Entry, new byte[] { 3, 0 }, RegistryValueKind.Binary);
            }

            Assert.Equal([3, 0], registry.ReadApproval(Entry)!);
            registry.DeleteCommand(Entry);
            Assert.Null(registry.ReadCommand(Entry));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }
    }

    private WindowsAutoStartService Create(string executable = Executable, bool developerBuild = false) =>
        new(_registry, Entry, executable, developerBuild, NullLogger<WindowsAutoStartService>.Instance, _files.Contains);

    private sealed class FakeAutoStartRegistry : IAutoStartRegistry
    {
        public Dictionary<string, string> Commands { get; } = [];

        public Dictionary<string, byte[]> Approvals { get; } = [];

        public int Writes { get; private set; }

        public Exception? Failure { get; set; }

        public string? ReadCommand(string name) => Failure is null ? Commands.GetValueOrDefault(name) : throw Failure;

        public void WriteCommand(string name, string command)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Writes++;
            Commands[name] = command;
        }

        public void DeleteCommand(string name) => Commands.Remove(name);

        public byte[]? ReadApproval(string name) => Approvals.GetValueOrDefault(name);
    }
}
