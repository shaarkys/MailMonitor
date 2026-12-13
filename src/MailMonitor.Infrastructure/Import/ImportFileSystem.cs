using MailMonitor.Core.Import;

namespace MailMonitor.Infrastructure.Import;

/// <summary>
/// Read-only file access used by the import readers. Every read is bounded; implementations open files with
/// <see cref="FileAccess.Read"/> and permissive sharing so the source application is never blocked or modified.
/// Abstracted so tests can verify exactly which files an import opens.
/// </summary>
public interface IImportFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    /// <summary>Reads the whole file.</summary>
    /// <exception cref="ImportSourceException">Missing (<see cref="ImportNoticeCodes.SourceFileMissing"/>), larger than
    /// <paramref name="maxBytes"/> (<see cref="ImportNoticeCodes.SourceFileTooLarge"/>) or unreadable.</exception>
    Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>The real file system, read-only.</summary>
public sealed class PhysicalImportFileSystem : IImportFileSystem
{
    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public async Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        try
        {
            // Read-only, never locking out the source application (popman.md §3.4 rule 1, §9).
            var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > maxBytes)
                {
                    throw new ImportSourceException(ImportNoticeCodes.SourceFileTooLarge, "The import file exceeds the size limit.");
                }

                // The length may grow while reading; never read more than the cap.
                var buffer = new byte[(int)Math.Min(stream.Length, maxBytes) + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                if (total > maxBytes)
                {
                    throw new ImportSourceException(ImportNoticeCodes.SourceFileTooLarge, "The import file exceeds the size limit.");
                }

                return buffer.AsSpan(0, total).ToArray();
            }
        }
        catch (FileNotFoundException exception)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "The import file does not exist.", exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "The import file does not exist.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileUnreadable, "The import file cannot be read (access denied).", exception);
        }
        catch (IOException exception)
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceFileUnreadable, "The import file cannot be read.", exception);
        }
    }
}

/// <summary>Per-user locations and platform facts used by discovery.</summary>
public interface IImportEnvironment
{
    bool IsWindows { get; }

    bool IsMacOS { get; }

    /// <summary>Roaming application data folder (Windows <c>%APPDATA%</c>); null when unknown.</summary>
    string? RoamingAppDataDirectory { get; }

    /// <summary>The user's home folder; null when unknown.</summary>
    string? HomeDirectory { get; }

    /// <summary>
    /// Advisory: true when PopMan's single-instance mutex exists (Windows only; popman.md §2 step 7). Opening the
    /// mutex needs no write access and does not acquire it.
    /// </summary>
    bool IsPopManRunning();
}

/// <summary>The real environment of the current user.</summary>
public sealed class SystemImportEnvironment : IImportEnvironment
{
    /// <summary>Named mutex created by PopMan 1.3.18 (popman.md §2 step 7).</summary>
    internal const string PopManMutexName = "PopMan-3D27B5E3-841D-4dc2-B0ED-5FAEA6DE1990";

    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsMacOS => OperatingSystem.IsMacOS();

    public string? RoamingAppDataDirectory => NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    public string? HomeDirectory => NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public bool IsPopManRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (Mutex.TryOpenExisting(PopManMutexName, out var mutex))
            {
                mutex.Dispose();
                return true;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // The mutex exists but belongs to another security context: PopMan is running.
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
