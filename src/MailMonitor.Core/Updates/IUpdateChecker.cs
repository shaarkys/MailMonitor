namespace MailMonitor.Core.Updates;

public enum UpdateCheckStatus
{
    /// <summary>No newer version was published.</summary>
    UpToDate = 0,

    /// <summary><see cref="UpdateCheckResult.Update"/> is newer than this version.</summary>
    UpdateAvailable = 1,

    /// <summary>No connection, a timeout or a TLS failure.</summary>
    NetworkError = 2,

    /// <summary>The server refused, asked to wait, or answered with something unusable.</summary>
    ServerError = 3,

    /// <summary>This build has no usable project address or version.</summary>
    NotSupported = 4,
}

/// <param name="Version">The newer version (strictly parsed).</param>
/// <param name="PageUri">Its download page, built from the project's own address, never taken from the answer.</param>
/// <param name="Notes">What changed: untrusted, sanitized plain text; may be empty.</param>
public sealed record AvailableUpdate(SemanticVersion Version, Uri PageUri, string Notes);

public sealed record UpdateCheckResult(UpdateCheckStatus Status, AvailableUpdate? Update = null);

/// <summary>Asks whether a newer version was published. Nothing is downloaded or installed.</summary>
public interface IUpdateChecker
{
    /// <param name="includePrereleases">Offer pre-releases too. A pre-release build always gets newer pre-releases.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<UpdateCheckResult> CheckAsync(bool includePrereleases, CancellationToken cancellationToken);
}
