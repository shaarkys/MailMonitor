using System.Runtime.Versioning;
using Microsoft.Win32;

namespace MailMonitor.Desktop.Platform;

/// <summary>The per-user autostart entries of Windows (abstracted for tests).</summary>
internal interface IAutoStartRegistry
{
    /// <summary>The command registered under <paramref name="name"/>, or null.</summary>
    string? ReadCommand(string name);

    void WriteCommand(string name, string command);

    void DeleteCommand(string name);

    /// <summary>
    /// The binary value Windows keeps when the entry was switched in Task Manager or Settings > Startup apps, or null.
    /// It is only read: the user's choice there is never overridden.
    /// </summary>
    byte[]? ReadApproval(string name);
}

/// <summary>
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> and <c>…\Explorer\StartupApproved\Run</c>. Only the current
/// user's hive is used, so no administrator rights are needed. The key paths are parameters so that tests can work on a
/// throw-away key.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAutoStartRegistry(
    string runKeyPath = WindowsAutoStartRegistry.RunKeyPath,
    string approvalKeyPath = WindowsAutoStartRegistry.ApprovalKeyPath) : IAutoStartRegistry
{
    internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovalKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public string? ReadCommand(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false);
        return key?.GetValue(name) as string;
    }

    public void WriteCommand(string name, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
        key.SetValue(name, command, RegistryValueKind.String);
    }

    public void DeleteCommand(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    public byte[]? ReadApproval(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(approvalKeyPath, writable: false);
        return key?.GetValue(name) as byte[];
    }
}
