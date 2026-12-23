using MailMonitor.Infrastructure.Paths;

namespace MailMonitor.Infrastructure.Tests;

public sealed class AppPathsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Windows_uses_roaming_config_and_local_data()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows path rules require a Windows host.");
        var env = new Dictionary<string, string?>
        {
            ["APPDATA"] = @"C:\Users\u\AppData\Roaming",
            ["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local",
        };

        var paths = AppPaths.Resolve("Product", _temp.Path, env, PathPlatform.Windows);

        Assert.False(paths.IsPortable);
        Assert.Equal(@"C:\Users\u\AppData\Roaming\Product", paths.ConfigDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Local\Product\Data", paths.DataDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Local\Product\Logs", paths.LogDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Local\Product\Secrets", paths.SecretsDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Roaming\Product\settings.json", paths.ConfigFilePath);
        Assert.Equal(@"C:\Users\u\AppData\Local\Product\Data\cache.db", paths.DatabasePath);
        Assert.Equal(@"C:\Users\u\AppData\Roaming\Product\oauth-providers.local.json", paths.LocalOAuthOverridesPath);
    }

    [Fact]
    public void Linux_uses_xdg_directories_and_lower_case_product()
    {
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = "/home/u",
            ["XDG_CONFIG_HOME"] = "/cfg",
            ["XDG_DATA_HOME"] = "/data",
            ["XDG_STATE_HOME"] = "/state",
        };

        var paths = AppPaths.Resolve("MyProduct", _temp.Path, env, PathPlatform.Linux);

        Assert.Equal(Path.Combine("/cfg", "myproduct"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine("/data", "myproduct"), paths.DataDirectory);
        Assert.Equal(Path.Combine("/state", "myproduct", "logs"), paths.LogDirectory);
        Assert.Equal(Path.Combine("/data", "myproduct", "secrets"), paths.SecretsDirectory);
        Assert.Equal("MyProduct", paths.ProductName);
    }

    [Fact]
    public void Linux_ignores_relative_xdg_values_and_falls_back_to_home()
    {
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = "/home/u",
            ["XDG_CONFIG_HOME"] = "relative/cfg",
            ["XDG_DATA_HOME"] = "",
        };

        var paths = AppPaths.Resolve("MyProduct", _temp.Path, env, PathPlatform.Linux);

        Assert.Equal(Path.Combine("/home/u", ".config", "myproduct"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine("/home/u", ".local", "share", "myproduct"), paths.DataDirectory);
        Assert.Equal(Path.Combine("/home/u", ".local", "state", "myproduct", "logs"), paths.LogDirectory);
    }

    [Fact]
    public void MacOS_uses_library_directories()
    {
        var env = new Dictionary<string, string?> { ["HOME"] = "/Users/u" };

        var paths = AppPaths.Resolve("Product", _temp.Path, env, PathPlatform.MacOS);

        Assert.Equal(Path.Combine("/Users/u", "Library", "Application Support", "Product"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine("/Users/u", "Library", "Application Support", "Product", "Data"), paths.DataDirectory);
        Assert.Equal(Path.Combine("/Users/u", "Library", "Logs", "Product"), paths.LogDirectory);
        Assert.Equal(Path.Combine("/Users/u", "Library", "Application Support", "Product", "Secrets"), paths.SecretsDirectory);
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Linux")]
    [InlineData("MacOS")]
    public void Portable_flag_keeps_everything_next_to_the_executable(string platformName)
    {
        var platform = Enum.Parse<PathPlatform>(platformName);
        File.WriteAllText(_temp.Combine(AppPaths.PortableFlagFileName), string.Empty);
        var env = new Dictionary<string, string?> { ["HOME"] = "/home/u", ["APPDATA"] = @"C:\x", ["LOCALAPPDATA"] = @"C:\y" };

        var paths = AppPaths.Resolve("Product", _temp.Path, env, platform);

        var root = _temp.Combine("Data");
        Assert.True(paths.IsPortable);
        Assert.Equal(Path.Combine(root, "Config"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine(root, "Storage"), paths.DataDirectory);
        Assert.Equal(Path.Combine(root, "Logs"), paths.LogDirectory);
        Assert.Equal(Path.Combine(root, "Secrets"), paths.SecretsDirectory);
        Assert.Equal(Path.Combine(root, "Storage", "cache.db"), paths.DatabasePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\b")]
    [InlineData(" padded")]
    public void Invalid_product_names_are_rejected(string productName) =>
        Assert.ThrowsAny<ArgumentException>(() => AppPaths.Resolve(productName, _temp.Path, new Dictionary<string, string?> { ["HOME"] = "/h" }, PathPlatform.Linux));

    [Fact]
    public void Resolve_InstalledCopy_IgnoresPortableFlag()
    {
        File.WriteAllText(_temp.Combine(AppPaths.PortableFlagFileName), string.Empty);

        var paths = AppPaths.Resolve(AppPaths.DefaultProductName, _temp.Path, allowPortable: false);

        Assert.False(paths.IsPortable);
        foreach (var directory in new[] { paths.ConfigDirectory, paths.DataDirectory, paths.LogDirectory, paths.SecretsDirectory })
        {
            Assert.False(directory.StartsWith(_temp.Path, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Resolve_with_process_environment_produces_absolute_paths()
    {
        var paths = AppPaths.Resolve(AppPaths.DefaultProductName, _temp.Path);

        Assert.False(paths.IsPortable);
        Assert.True(Path.IsPathRooted(paths.ConfigDirectory));
        Assert.True(Path.IsPathRooted(paths.DataDirectory));
        Assert.EndsWith(AppPaths.ConfigFileName, paths.ConfigFilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureCreated_creates_all_directories()
    {
        var paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));

        paths.EnsureCreated();
        paths.EnsureCreated(); // idempotent

        foreach (var directory in new[] { paths.ConfigDirectory, paths.DataDirectory, paths.LogDirectory, paths.SecretsDirectory })
        {
            Assert.True(Directory.Exists(directory));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            }
        }
    }

    [Fact]
    public void Portable_directories_on_windows_are_restricted_to_the_current_user_and_system()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows ACLs require a Windows host.");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(_temp.Combine(AppPaths.PortableFlagFileName), string.Empty);
        var paths = AppPaths.Resolve("Product", _temp.Path);
        Assert.True(paths.IsPortable);

        paths.EnsureCreated();
        File.WriteAllText(Path.Combine(paths.ConfigDirectory, AppPaths.ConfigFileName), "{}");

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var allowed = new HashSet<System.Security.Principal.SecurityIdentifier>
        {
            identity.User!,
            new(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
        };
        foreach (var directory in new[] { paths.ConfigDirectory, paths.DataDirectory, paths.LogDirectory, paths.SecretsDirectory })
        {
            var security = new DirectoryInfo(directory).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                .ToList();
            Assert.NotEmpty(rules);
            AssertOnlyAllowed(rules, allowed);
        }

        // Files created inside inherit the restricted DACL.
        var fileRules = new FileInfo(Path.Combine(paths.ConfigDirectory, AppPaths.ConfigFileName)).GetAccessControl()
            .GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>();
        AssertOnlyAllowed(fileRules, allowed);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertOnlyAllowed(
        IEnumerable<System.Security.AccessControl.FileSystemAccessRule> rules,
        HashSet<System.Security.Principal.SecurityIdentifier> allowed)
    {
        foreach (var rule in rules)
        {
            Assert.Contains((System.Security.Principal.SecurityIdentifier)rule.IdentityReference, allowed);
        }
    }

    [Theory]
    [InlineData("InvalidOperation")]
    [InlineData("UnauthorizedAccess")]
    [InlineData("PrivilegeNotHeld")]
    [InlineData("IO")]
    [InlineData("NotSupported")]
    public void Portable_mode_fails_closed_when_the_owner_only_acl_cannot_be_applied(string kind)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The portable DACL step runs on Windows only.");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Exception failure = kind switch
        {
            "InvalidOperation" => new InvalidOperationException("no SID"),
            "UnauthorizedAccess" => new UnauthorizedAccessException("denied"),
            "PrivilegeNotHeld" => new System.Security.AccessControl.PrivilegeNotHeldException("SeSecurityPrivilege"),
            "IO" => new IOException("device"),
            _ => new NotSupportedException("FAT volume"),
        };
        var paths = new AppPaths("Product", _temp.Path, true,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));

        var ex = Assert.Throws<PortableDataProtectionException>(() => paths.EnsureCreated(_ => throw failure));

        Assert.Same(failure, ex.InnerException);
        Assert.Equal(paths.ConfigDirectory, ex.DirectoryPath);
        // Nothing after the failing directory was created, so nothing can be written there by mistake.
        Assert.False(Directory.Exists(paths.DataDirectory));
    }

    [Fact]
    public void Installed_mode_does_not_apply_the_portable_acl_step()
    {
        var paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));

        paths.EnsureCreated(_ => throw new InvalidOperationException("must not be called"));

        Assert.True(Directory.Exists(paths.SecretsDirectory));
    }

    [Fact]
    public void Constructor_rejects_relative_directories() =>
        Assert.Throws<ArgumentException>(() => new AppPaths("Product", _temp.Path, false, "relative", _temp.Path, _temp.Path, _temp.Path));
}
