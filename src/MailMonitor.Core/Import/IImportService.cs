using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;

namespace MailMonitor.Core.Import;

/// <summary>
/// One-way, read-only import of accounts, rules and settings from PopMan and Thunderbird
/// (docs/migration/popman.md, docs/migration/thunderbird.md, ADR 0012). Passwords and tokens are never read, decoded
/// or imported; plaintext connections are always upgraded to TLS. Source files are opened read-only with permissive
/// sharing and are never modified, copied or locked.
/// </summary>
public interface IImportService
{
    /// <summary>
    /// Looks only in the documented per-user locations (PopMan registry key and data folder, Thunderbird profile
    /// lists). Never scans drives. Does not throw for missing or unreadable locations; they are reported as notices.
    /// </summary>
    Task<ImportDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads and maps a source into a preview plan, including duplicate detection against the current configuration
    /// and earlier imports. Writes nothing.
    /// </summary>
    /// <exception cref="ImportSourceException">The source is missing, too large, of an unsupported kind or unreadable.</exception>
    Task<ImportPlan> ReadAsync(ImportSourceLocation location, ImportReadOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Re-reads the source, verifies that it did not change since <see cref="ReadAsync"/>, and commits the selected
    /// items in one configuration write. Re-applying the same plan (or a re-read of the same source) does not create
    /// duplicates.
    /// </summary>
    /// <exception cref="ImportSourceChangedException">The source changed after the plan was created.</exception>
    /// <exception cref="ImportSourceException">The source can no longer be read.</exception>
    Task<ImportResult> ApplyAsync(ImportPlan plan, ImportSelection selection, CancellationToken cancellationToken);
}

/// <summary>Mapped content of one source, before duplicate detection (produced by an <see cref="IImportSource"/>).</summary>
public sealed record ImportSourceReadResult
{
    public string? EncodingName { get; init; }

    public IReadOnlyList<ImportSourceFingerprint> Fingerprints { get; init; } = [];

    public IReadOnlyList<ImportedAccountDraft> Accounts { get; init; } = [];

    public IReadOnlyList<ImportedRuleDraft> Rules { get; init; } = [];

    public ImportedGeneralSettings? GeneralSettings { get; init; }

    public IReadOnlyList<ImportUnsupportedItem> Unsupported { get; init; } = [];

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];
}

/// <summary>Reader for one source application.</summary>
public interface IImportSource
{
    ImportSourceKind Kind { get; }

    /// <summary>Discovers candidate locations of this source for the current user.</summary>
    Task<ImportDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken);

    /// <summary>Reads and maps <paramref name="location"/>; never modifies it.</summary>
    /// <exception cref="ImportSourceException">The location cannot be read.</exception>
    Task<ImportSourceReadResult> ReadAsync(ImportSourceLocation location, ImportReadOptions options, CancellationToken cancellationToken);
}

/// <summary>Current configuration state relevant to an import.</summary>
public sealed record ImportTargetState(IReadOnlyList<AccountSettings> Accounts, IReadOnlyList<MailRule> Rules, GeneralSettings General);

/// <summary>Everything an apply writes, committed in one configuration save.</summary>
public sealed record ImportCommit
{
    /// <summary>New accounts; the target assigns <see cref="AccountSettings.SortOrder"/> after the existing accounts.</summary>
    public IReadOnlyList<AccountSettings> AccountsToAdd { get; init; } = [];

    /// <summary>New rules in the intended order; the target assigns <see cref="MailRule.Order"/> after the existing rules.</summary>
    public IReadOnlyList<MailRule> RulesToAdd { get; init; } = [];

    /// <summary>Replacement general settings, or null to keep them.</summary>
    public ImportedGeneralSettings? GeneralSettings { get; init; }
}

/// <summary>
/// Where an import is written. The implementation must hold the process-wide configuration write gate for the whole
/// load-modify-save sequence and must save accounts, rules and general settings atomically.
/// </summary>
public interface IImportTarget
{
    Task<ImportTargetState> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Structural validation of one account (invariant English problems, empty when valid; no secrets).</summary>
    IReadOnlyList<string> ValidateAccount(AccountSettings account);

    /// <summary>Validates and saves the commit; returns the accounts and rules as saved.</summary>
    /// <exception cref="ImportValidationException">An account or rule is invalid; nothing was saved.</exception>
    Task<ImportTargetState> CommitAsync(ImportCommit commit, CancellationToken cancellationToken);
}

/// <summary>The import source cannot be read. The message never contains file contents or secrets.</summary>
public class ImportSourceException : Exception
{
    public ImportSourceException() : this(ImportNoticeCodes.SourceFileUnreadable, "The import source cannot be read.") { }

    public ImportSourceException(string message) : this(ImportNoticeCodes.SourceFileUnreadable, message) { }

    public ImportSourceException(string message, Exception innerException) : base(message, innerException)
    {
        Code = ImportNoticeCodes.SourceFileUnreadable;
    }

    public ImportSourceException(string code, string message, Exception? innerException = null) : base(message, innerException)
    {
        ArgumentNullException.ThrowIfNull(code);
        Code = code;
    }

    /// <summary>A constant from <see cref="ImportNoticeCodes"/> for localized presentation.</summary>
    public string Code { get; }
}

/// <summary>The source changed between preview and apply; read it again.</summary>
public sealed class ImportSourceChangedException : ImportSourceException
{
    public ImportSourceChangedException() : base("The import source changed after the preview was created; read it again.") { }

    public ImportSourceChangedException(string message) : base(message) { }

    public ImportSourceChangedException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>An account or rule of an import commit failed validation; nothing was saved.</summary>
public sealed class ImportValidationException : Exception
{
    public ImportValidationException() : this([]) { }

    public ImportValidationException(string message) : base(message)
    {
        Errors = [message];
    }

    public ImportValidationException(string message, Exception innerException) : base(message, innerException)
    {
        Errors = [message];
    }

    public ImportValidationException(IReadOnlyList<string> errors)
        : base("Imported items are invalid: " + string.Join("; ", errors ?? []))
    {
        Errors = errors ?? [];
    }

    /// <summary>Invariant English descriptions without secrets.</summary>
    public IReadOnlyList<string> Errors { get; }
}
