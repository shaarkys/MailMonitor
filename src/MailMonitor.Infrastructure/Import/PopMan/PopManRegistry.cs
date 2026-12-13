using System.Runtime.Versioning;
using MailMonitor.Core.Import;
using Microsoft.Win32;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>Read-only access to PopMan's registry data for the current user (abstracted for tests).</summary>
internal interface IPopManRegistry
{
    /// <summary>True on Windows; false elsewhere (registry mode unavailable).</summary>
    bool IsSupported { get; }

    /// <summary>True when <c>HKCU\Software\PopMan</c> exists.</summary>
    bool SettingsKeyExists();

    /// <summary>Reads <c>HKCU\Software\PopMan</c> into a tree; null when the key does not exist.</summary>
    PopManSettings? ReadSettings(List<ImportNotice> notices);

    /// <summary>The <c>PopMan</c> value under <c>HKCU\...\CurrentVersion\Run</c> (portable discovery), or null.</summary>
    string? ReadAutoStartCommand();
}

/// <summary>Registry access on non-Windows hosts: nothing exists.</summary>
internal sealed class UnavailablePopManRegistry : IPopManRegistry
{
    public bool IsSupported => false;

    public bool SettingsKeyExists() => false;

    public PopManSettings? ReadSettings(List<ImportNotice> notices) => null;

    public string? ReadAutoStartCommand() => null;
}

/// <summary>
/// Reads <c>HKCU\Software\PopMan</c> with <c>KEY_READ</c> only (never writable, never other users' hives). REG_SZ and
/// REG_DWORD are read (strings of any length up to the import cap); other types are reported and ignored, as PopMan's
/// own registry-to-INI import does (popman.md §3.3).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPopManRegistry : IPopManRegistry
{
    internal const string SettingsKeyPath = @"Software\PopMan";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>PopMan reads strings into a 300-TCHAR buffer; longer values were treated as absent (popman.md §3.3).</summary>
    private const int PopManStringLimit = 299;

    public bool IsSupported => true;

    public bool SettingsKeyExists()
    {
        using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
        return key is not null;
    }

    public PopManSettings? ReadSettings(List<ImportNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(notices);
        using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
        if (key is null)
        {
            return null;
        }

        var root = new PopManKey(string.Empty);
        var budget = ImportLimits.MaxSettingsKeys;
        Copy(key, root, depth: 1, notices, ref budget);
        return new PopManSettings(root, valueNamesCaseSensitive: false);
    }

    public string? ReadAutoStartCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValueKind("PopMan") == RegistryValueKind.String
            ? key.GetValue("PopMan", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
            : null;
    }

    private static void Copy(RegistryKey source, PopManKey target, int depth, List<ImportNotice> notices, ref int budget)
    {
        var names = source.GetValueNames();
        foreach (var name in names.Take(ImportLimits.MaxRegistryValuesPerKey))
        {
            if (--budget < 0)
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "values"));
                return;
            }

            var kind = source.GetValueKind(name);
            switch (kind)
            {
                case RegistryValueKind.String:
                    var text = source.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
                    if (text.Length > ImportLimits.MaxRegistryStringChars)
                    {
                        notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, name));
                        continue;
                    }

                    if (text.Length > PopManStringLimit)
                    {
                        notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceValueIgnoredByPopMan, name));
                    }

                    target.SetValue(new PopManValue(name, text, null));
                    break;
                case RegistryValueKind.DWord:
                    var raw = source.GetValue(name);
                    var dword = raw is int number ? unchecked((uint)number) : 0u;
                    target.SetValue(new PopManValue(name, null, dword));
                    break;
                default:
                    notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceUnsupportedValueType, name));
                    target.SetValue(new PopManValue(name, null, null, IsUnsupportedType: true));
                    break;
            }
        }

        if (depth >= ImportLimits.MaxRegistryDepth)
        {
            if (source.SubKeyCount > 0)
            {
                notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "depth"));
            }

            return;
        }

        foreach (var childName in source.GetSubKeyNames())
        {
            using var child = source.OpenSubKey(childName, writable: false);
            if (child is null)
            {
                continue;
            }

            Copy(child, target.AddChild(childName), depth + 1, notices, ref budget);
            if (budget < 0)
            {
                return;
            }
        }
    }
}
