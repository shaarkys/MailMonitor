using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MailMonitor.Infrastructure.Paths;

/// <summary>Operating-system family used for path resolution.</summary>
internal enum PathPlatform
{
    Windows = 0,
    Linux = 1,
    MacOS = 2,
}

/// <summary>
/// Per-user locations of configuration, cache, logs and secret-store files. Installed mode follows
/// the platform conventions (Windows AppData, XDG base directories, macOS Library). Portable mode is
/// selected by a <see cref="PortableFlagFileName"/> file next to the executable and keeps every file
/// under "&lt;exe&gt;/Data"; a copy installed by the setup program ignores that file.
/// </summary>
public sealed class AppPaths
{
    /// <summary>Default product name; the real name is supplied by the composition root.</summary>
    public const string DefaultProductName = "MailMonitor";

    public const string PortableFlagFileName = "portable.flag";

    public const string ConfigFileName = "settings.json";

    public const string DatabaseFileName = "cache.db";

    public const string LocalOAuthOverridesFileName = "oauth-providers.local.json";

    /// <summary>Release-provided registry overrides (application-owned client IDs) next to the executable.</summary>
    public const string ReleaseOAuthOverridesFileName = "oauth-providers.json";

    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates paths from explicit directories (used by tests and custom hosts).</summary>
    public AppPaths(
        string productName,
        string executableDirectory,
        bool isPortable,
        string configDirectory,
        string dataDirectory,
        string logDirectory,
        string secretsDirectory)
    {
        ValidateProductName(productName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(secretsDirectory);

        foreach (var directory in new[] { executableDirectory, configDirectory, dataDirectory, logDirectory, secretsDirectory })
        {
            if (!Path.IsPathRooted(directory))
            {
                throw new ArgumentException("Application directories must be absolute paths.");
            }
        }

        ProductName = productName;
        ExecutableDirectory = executableDirectory;
        IsPortable = isPortable;
        ConfigDirectory = configDirectory;
        DataDirectory = dataDirectory;
        LogDirectory = logDirectory;
        SecretsDirectory = secretsDirectory;
    }

    public string ProductName { get; }

    public string ExecutableDirectory { get; }

    public bool IsPortable { get; }

    public string ConfigDirectory { get; }

    public string DataDirectory { get; }

    public string LogDirectory { get; }

    public string SecretsDirectory { get; }

    public string ConfigFilePath => Path.Combine(ConfigDirectory, ConfigFileName);

    public string DatabasePath => Path.Combine(DataDirectory, DatabaseFileName);

    /// <summary>Optional developer-local OAuth registry overrides (JSON without comments).</summary>
    public string LocalOAuthOverridesPath => Path.Combine(ConfigDirectory, LocalOAuthOverridesFileName);

    /// <summary>Optional release-provided OAuth registry overrides next to the executable.</summary>
    public string ReleaseOAuthOverridesPath => Path.Combine(ExecutableDirectory, ReleaseOAuthOverridesFileName);

    /// <summary>Resolves the paths for the current operating system.</summary>
    /// <param name="productName">Product name used as directory name (configurable, e.g. from assembly metadata).</param>
    /// <param name="executableDirectory">Directory of the running executable (portable flag location).</param>
    /// <param name="environment">Environment variables to use instead of the process environment (tests).</param>
    /// <param name="allowPortable">
    /// False ignores the portable flag. For an installed copy: the installer deletes the program folder on uninstall and
    /// upgrade, and portable data would be deleted with it.
    /// </param>
    public static AppPaths Resolve(
        string productName,
        string executableDirectory,
        IReadOnlyDictionary<string, string?>? environment = null,
        bool allowPortable = true) =>
        Resolve(productName, executableDirectory, environment, CurrentPlatform(), allowPortable);

    internal static AppPaths Resolve(
        string productName,
        string executableDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        PathPlatform platform,
        bool allowPortable = true)
    {
        ValidateProductName(productName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableDirectory);

        var exeDirectory = Path.GetFullPath(executableDirectory);
        if (allowPortable && File.Exists(Path.Combine(exeDirectory, PortableFlagFileName)))
        {
            var root = Path.Combine(exeDirectory, "Data");
            return new AppPaths(
                productName,
                exeDirectory,
                isPortable: true,
                configDirectory: Path.Combine(root, "Config"),
                dataDirectory: Path.Combine(root, "Storage"),
                logDirectory: Path.Combine(root, "Logs"),
                secretsDirectory: Path.Combine(root, "Secrets"));
        }

        return platform switch
        {
            PathPlatform.Windows => ResolveWindows(productName, exeDirectory, environment),
            PathPlatform.MacOS => ResolveMacOS(productName, exeDirectory, environment),
            _ => ResolveLinux(productName, exeDirectory, environment),
        };
    }

    /// <summary>
    /// Creates every directory. On Unix the directories are restricted to the owner (0700) because
    /// they hold the configuration, the message cache and secret-store files. On Windows in portable
    /// mode they get a protected DACL (current user and SYSTEM only), because the folder next to the
    /// executable may grant read access to other local users.
    /// </summary>
    /// <exception cref="PortableDataProtectionException">
    /// Portable mode on Windows, and the owner-only DACL cannot be applied or verified (for example on a
    /// FAT or exFAT volume, which keeps no ACLs). The application must not start: the data would be
    /// readable by other users.
    /// </exception>
    public void EnsureCreated() => EnsureCreated(applyWindowsOwnerOnlyAcl: null);

    /// <summary>Creates every directory; <paramref name="applyWindowsOwnerOnlyAcl"/> replaces the DACL step (tests).</summary>
    internal void EnsureCreated(Action<DirectoryInfo>? applyWindowsOwnerOnlyAcl)
    {
        foreach (var directory in new[] { ConfigDirectory, DataDirectory, LogDirectory, SecretsDirectory })
        {
            if (!OperatingSystem.IsWindows())
            {
                CreatePrivateDirectory(directory);
                continue;
            }

            // Installed mode: per-user profile directories already carry owner-only ACLs.
            var info = Directory.CreateDirectory(directory);
            if (IsPortable)
            {
                ProtectPortableDirectory(info, applyWindowsOwnerOnlyAcl ?? RestrictToCurrentUser);
            }
        }
    }

    internal static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Per-user profile directories already carry owner-only ACLs; portable directories are
            // protected by EnsureCreated before anything is written into them.
            Directory.CreateDirectory(directory);
            return;
        }

        Directory.CreateDirectory(directory, OwnerOnlyDirectoryMode);
        File.SetUnixFileMode(directory, OwnerOnlyDirectoryMode);
    }

    private static void ProtectPortableDirectory(DirectoryInfo directory, Action<DirectoryInfo> applyOwnerOnlyAcl)
    {
        try
        {
            applyOwnerOnlyAcl(directory);
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                       or UnauthorizedAccessException
                                       or PrivilegeNotHeldException
                                       or IOException
                                       or NotSupportedException)
        {
            // Fail closed: never continue with configuration, cache and secrets in a folder other users can read.
            throw new PortableDataProtectionException(
                $"The portable data directory cannot be restricted to the current user ({ex.GetType().Name}).",
                ex)
            {
                DirectoryPath = directory.FullName,
            };
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictToCurrentUser(DirectoryInfo directory)
    {
        if (IsVolumeWithoutAcls(directory.FullName))
        {
            throw new NotSupportedException("The volume's file system (FAT or exFAT) does not keep access control lists.");
        }

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("The current Windows user's security identifier cannot be determined.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null);
        const InheritanceFlags inheritToChildren = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, inheritToChildren, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inheritToChildren, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);

        // Read the DACL back: a file system or share that silently ignores it must not pass as protected.
        var applied = directory.GetAccessControl();
        var rules = applied.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        if (!applied.AreAccessRulesProtected
            || rules.Count == 0
            || rules.Exists(rule => !rule.IdentityReference.Equals(user) && !rule.IdentityReference.Equals(system)))
        {
            throw new InvalidOperationException("The owner-only access control list was not kept by the file system.");
        }
    }

    /// <summary>FAT, FAT32 and exFAT volumes cannot store ACLs; other or unknown file systems are verified by reading back.</summary>
    private static bool IsVolumeWithoutAcls(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || root[1] != ':')
        {
            // UNC paths and other roots: rely on the read-back check.
            return false;
        }

        var format = new DriveInfo(root).DriveFormat;
        return format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase)
            || format.Equals("exFAT", StringComparison.OrdinalIgnoreCase);
    }

    private static AppPaths ResolveWindows(string productName, string exeDirectory, IReadOnlyDictionary<string, string?>? environment)
    {
        var roaming = GetAbsoluteVariable(environment, "APPDATA", PathPlatform.Windows)
            ?? NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
            ?? throw new InvalidOperationException("The roaming application data directory (APPDATA) cannot be determined.");
        var local = GetAbsoluteVariable(environment, "LOCALAPPDATA", PathPlatform.Windows)
            ?? NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            ?? throw new InvalidOperationException("The local application data directory (LOCALAPPDATA) cannot be determined.");

        var localRoot = Path.Combine(local, productName);
        return new AppPaths(
            productName,
            exeDirectory,
            isPortable: false,
            configDirectory: Path.Combine(roaming, productName),
            dataDirectory: Path.Combine(localRoot, "Data"),
            logDirectory: Path.Combine(localRoot, "Logs"),
            secretsDirectory: Path.Combine(localRoot, "Secrets"));
    }

    private static AppPaths ResolveLinux(string productName, string exeDirectory, IReadOnlyDictionary<string, string?>? environment)
    {
        var home = GetHome(environment, PathPlatform.Linux);
        var name = productName.ToLowerInvariant();

        // XDG Base Directory spec: relative values are invalid and must be ignored.
        var configHome = GetAbsoluteVariable(environment, "XDG_CONFIG_HOME", PathPlatform.Linux) ?? Path.Combine(home, ".config");
        var dataHome = GetAbsoluteVariable(environment, "XDG_DATA_HOME", PathPlatform.Linux) ?? Path.Combine(home, ".local", "share");
        var stateHome = GetAbsoluteVariable(environment, "XDG_STATE_HOME", PathPlatform.Linux) ?? Path.Combine(home, ".local", "state");

        var dataRoot = Path.Combine(dataHome, name);
        return new AppPaths(
            productName,
            exeDirectory,
            isPortable: false,
            configDirectory: Path.Combine(configHome, name),
            dataDirectory: dataRoot,
            logDirectory: Path.Combine(stateHome, name, "logs"),
            secretsDirectory: Path.Combine(dataRoot, "secrets"));
    }

    private static AppPaths ResolveMacOS(string productName, string exeDirectory, IReadOnlyDictionary<string, string?>? environment)
    {
        var home = GetHome(environment, PathPlatform.MacOS);
        var supportRoot = Path.Combine(home, "Library", "Application Support", productName);
        return new AppPaths(
            productName,
            exeDirectory,
            isPortable: false,
            configDirectory: supportRoot,
            dataDirectory: Path.Combine(supportRoot, "Data"),
            logDirectory: Path.Combine(home, "Library", "Logs", productName),
            secretsDirectory: Path.Combine(supportRoot, "Secrets"));
    }

    private static string GetHome(IReadOnlyDictionary<string, string?>? environment, PathPlatform platform) =>
        GetAbsoluteVariable(environment, "HOME", platform)
        ?? NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        ?? throw new InvalidOperationException("The user's home directory (HOME) cannot be determined.");

    private static string? GetAbsoluteVariable(IReadOnlyDictionary<string, string?>? environment, string name, PathPlatform platform)
    {
        string? value;
        if (environment is null)
        {
            value = Environment.GetEnvironmentVariable(name);
        }
        else
        {
            environment.TryGetValue(name, out value);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Judge absoluteness by the target platform's rules so every branch can be unit-tested anywhere.
        var isAbsolute = platform == PathPlatform.Windows
            ? Path.IsPathFullyQualified(value)
            : value.StartsWith('/');
        return isAbsolute ? value : null;
    }

    private static string? NonEmptyOrNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static PathPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return PathPlatform.Windows;
        }

        return RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? PathPlatform.MacOS : PathPlatform.Linux;
    }

    private static void ValidateProductName(string productName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productName);
        if (productName is "." or ".."
            || productName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || productName.IndexOfAny(['/', '\\', ':']) >= 0
            || productName.Trim() != productName)
        {
            throw new ArgumentException("The product name must be a plain directory name.", nameof(productName));
        }
    }
}
