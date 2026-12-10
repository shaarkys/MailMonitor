using System.Text;
using MailMonitor.Core.Security;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Security.Tests;

public sealed class InMemorySecretStoreTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Status_ReportsVolatileBackend()
    {
        var store = new InMemorySecretStore();
        var status = await store.GetStatusAsync(Ct);
        Assert.Equal(SecretStoreAvailability.Available, status.Availability);
        Assert.Equal("memory (volatile)", status.BackendName);
    }

    [Fact]
    public async Task CreateReadUpdateDelete_RoundTrips()
    {
        var store = new InMemorySecretStore();
        var reference = await store.CreateAsync("first"u8.ToArray(), Ct);
        Assert.True(SecretReference.TryParse(reference.Id, out _));
        Assert.Equal("first"u8.ToArray(), await store.ReadAsync(reference, Ct));

        await store.UpdateAsync(reference, "second"u8.ToArray(), Ct);
        Assert.Equal("second"u8.ToArray(), await store.ReadAsync(reference, Ct));

        await store.DeleteAsync(reference, Ct);
        Assert.Null(await store.ReadAsync(reference, Ct));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task Read_ReturnsCopy_SoClearingCallerBufferDoesNotAffectStore()
    {
        var store = new InMemorySecretStore();
        var input = "secret"u8.ToArray();
        var reference = await store.CreateAsync(input, Ct);
        Array.Clear(input);

        var first = await store.ReadAsync(reference, Ct);
        Array.Clear(first!);
        Assert.Equal("secret"u8.ToArray(), await store.ReadAsync(reference, Ct));
    }

    [Fact]
    public async Task MissingReference_ReturnsNull_AndDeleteIsIdempotent()
    {
        var store = new InMemorySecretStore();
        var reference = SecretReference.New();
        Assert.Null(await store.ReadAsync(reference, Ct));
        await store.DeleteAsync(reference, Ct);
        await store.DeleteAsync(reference, Ct);
    }

    [Fact]
    public async Task DefaultReference_IsRejected()
    {
        var store = new InMemorySecretStore();
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(default, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(default, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync(default, "x"u8.ToArray(), Ct));
    }

    [Fact]
    public async Task EmptySecret_IsRejected()
    {
        var store = new InMemorySecretStore();
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(ReadOnlyMemory<byte>.Empty, Ct));
    }

    [Fact]
    public async Task CancelledToken_Throws()
    {
        var store = new InMemorySecretStore();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.CreateAsync("x"u8.ToArray(), cts.Token));
    }

    [Fact]
    public async Task ConcurrentCreates_AllSucceed()
    {
        var store = new InMemorySecretStore();
        var references = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => store.CreateAsync(Encoding.UTF8.GetBytes("s" + i), Ct)));
        Assert.Equal(50, references.Distinct().Count());
        Assert.Equal(50, store.Count);
    }
}

public sealed class SecretStoreOptionsTests
{
    [Theory]
    [InlineData("relative/path")]
    [InlineData("")]
    public void RelativeOrEmptyDirectory_IsRejected(string directory)
    {
        var options = new SecretStoreOptions { SecretsDirectory = directory };
        Assert.Throws<ArgumentException>(() => new OsSecretStore(options, TimeProvider.System));
    }

    [Theory]
    [InlineData("bad id!")]
    [InlineData("../evil")]
    public void InvalidApplicationId_IsRejected(string applicationId)
    {
        var options = new SecretStoreOptions { SecretsDirectory = Path.GetTempPath(), ApplicationId = applicationId };
        Assert.Throws<ArgumentException>(() => new OsSecretStore(options, TimeProvider.System));
    }

    [Fact]
    public void ControlCharacterInApplicationName_IsRejected()
    {
        var options = new SecretStoreOptions { SecretsDirectory = Path.GetTempPath(), ApplicationName = "Mail\nMonitor" };
        Assert.Throws<ArgumentException>(() => new OsSecretStore(options, TimeProvider.System));
    }
}

public sealed class OsSecretStoreWindowsTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mm-sec-tests-" + Guid.NewGuid().ToString("N"));

    public OsSecretStoreWindowsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string SecretsDirectory => Path.Combine(_root, "secrets");

    private OsSecretStore CreateStore(TimeProvider? timeProvider = null, string? directory = null) =>
        new(new SecretStoreOptions { SecretsDirectory = directory ?? SecretsDirectory }, timeProvider ?? TimeProvider.System);

    [Fact]
    public async Task Status_IsAvailable_AndProbeLeavesNoFiles()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        using var store = CreateStore();
        var status = await store.GetStatusAsync(Ct);
        Assert.Equal(SecretStoreAvailability.Available, status.Availability);
        Assert.Contains("DPAPI", status.BackendName, StringComparison.Ordinal);
        Assert.Empty(Directory.Exists(SecretsDirectory) ? Directory.GetFiles(SecretsDirectory) : []);
    }

    [Fact]
    public async Task RoundTrip_StoresEncryptedFileNamedByReference()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        using var store = CreateStore();
        var secret = "correct horse battery staple"u8.ToArray();

        var reference = await store.CreateAsync(secret, Ct);
        var expectedFile = Path.Combine(SecretsDirectory, reference.Id["secret:".Length..] + ".bin");
        Assert.True(File.Exists(expectedFile));
        var raw = await File.ReadAllBytesAsync(expectedFile, Ct);
        Assert.True(raw.AsSpan().IndexOf(secret) < 0, "The secret must not be stored in plaintext.");

        Assert.Equal(secret, await store.ReadAsync(reference, Ct));

        await store.UpdateAsync(reference, "new value"u8.ToArray(), Ct);
        Assert.Equal("new value"u8.ToArray(), await store.ReadAsync(reference, Ct));

        // A second store instance (e.g. after restart) reads the same secret.
        using var reopened = CreateStore();
        Assert.Equal("new value"u8.ToArray(), await reopened.ReadAsync(reference, Ct));

        await store.DeleteAsync(reference, Ct);
        Assert.False(File.Exists(expectedFile));
        Assert.Null(await store.ReadAsync(reference, Ct));
    }

    [Fact]
    public async Task MissingReference_ReturnsNull_AndDeleteIsIdempotent()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        using var store = CreateStore();
        var reference = SecretReference.New();
        Assert.Null(await store.ReadAsync(reference, Ct));
        await store.DeleteAsync(reference, Ct);
        await store.DeleteAsync(reference, Ct);
    }

    [Fact]
    public async Task InvalidReference_IsRejectedBeforeTouchingStorage()
    {
        using var store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(default, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(default, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync(default, "x"u8.ToArray(), Ct));
        Assert.False(SecretReference.TryParse("secret:../../evil", out _));
    }

    [Fact]
    public async Task EmptySecret_IsRejected()
    {
        using var store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(ReadOnlyMemory<byte>.Empty, Ct));
    }

    [Fact]
    public async Task CorruptItem_ThrowsSecretStoreException_WithoutDeletingIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        using var store = CreateStore();
        var reference = await store.CreateAsync("value"u8.ToArray(), Ct);
        var file = Path.Combine(SecretsDirectory, reference.Id["secret:".Length..] + ".bin");
        await File.WriteAllBytesAsync(file, [1, 2, 3, 4, 5], Ct);

        var ex = await Assert.ThrowsAsync<SecretStoreException>(() => store.ReadAsync(reference, Ct));
        Assert.DoesNotContain("value", ex.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task UnusableDirectory_ReportsUnavailable_AndOperationsFailClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");

        // A path below a regular file can never be created.
        var blocker = Path.Combine(_root, "blocker");
        await File.WriteAllTextAsync(blocker, "not a directory", Ct);
        using var store = CreateStore(directory: Path.Combine(blocker, "secrets"));

        var status = await store.GetStatusAsync(Ct);
        Assert.Equal(SecretStoreAvailability.Unavailable, status.Availability);
        Assert.NotNull(status.Detail);
        Assert.DoesNotContain(blocker, status.Detail, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<SecretStoreException>(() => store.CreateAsync("pw"u8.ToArray(), Ct));
        await Assert.ThrowsAsync<SecretStoreException>(() => store.ReadAsync(SecretReference.New(), Ct));
        await Assert.ThrowsAsync<SecretStoreException>(() => store.UpdateAsync(SecretReference.New(), "pw"u8.ToArray(), Ct));
        await Assert.ThrowsAsync<SecretStoreException>(() => store.DeleteAsync(SecretReference.New(), Ct));
        Assert.DoesNotContain(Directory.GetFiles(_root, "*", SearchOption.AllDirectories), f => f != blocker);
    }

    [Fact]
    public async Task Status_IsCached_UntilCacheDurationElapses()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        var time = new FakeTimeProvider();
        var blocker = Path.Combine(_root, "blocker");
        await File.WriteAllTextAsync(blocker, "x", Ct);
        using var store = CreateStore(time, Path.Combine(blocker, "secrets"));

        Assert.Equal(SecretStoreAvailability.Unavailable, (await store.GetStatusAsync(Ct)).Availability);

        // Fix the cause: the cached result is still reported until it expires.
        File.Delete(blocker);
        Assert.Equal(SecretStoreAvailability.Unavailable, (await store.GetStatusAsync(Ct)).Availability);

        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(SecretStoreAvailability.Available, (await store.GetStatusAsync(Ct)).Availability);
    }

    [Fact]
    public async Task ConcurrentOperations_AreSerializedSafely()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is only available on Windows.");
        using var store = CreateStore();
        var references = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => store.CreateAsync(Encoding.UTF8.GetBytes("secret-" + i), Ct)));
        var values = await Task.WhenAll(references.Select(r => store.ReadAsync(r, Ct)));
        for (var i = 0; i < references.Length; i++)
        {
            Assert.Equal("secret-" + i, Encoding.UTF8.GetString(values[i]!));
        }
    }
}
