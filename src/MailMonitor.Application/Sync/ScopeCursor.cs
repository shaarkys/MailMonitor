namespace MailMonitor.Application.Sync;

/// <summary>
/// Encodes, in the cursor value the cache stores per scope, whether the scope's initial listing has
/// been completed. The cache treats cursors as opaque, and the marker is written in the same
/// transaction as the page it belongs to, so "initial" survives failures, cancellations and restarts:
/// <list type="bullet">
/// <item>no stored cursor: the initial listing has not started;</item>
/// <item><see cref="InitialPagePrefix"/> + provider cursor: the initial listing is in progress (paged);</item>
/// <item><see cref="CompletedWithoutCursor"/>: the listing completed, but the provider keeps no cursor (POP3);</item>
/// <item>anything else: the provider cursor of a scope whose initial listing completed (also every
/// cursor written before this encoding existed).</item>
/// </list>
/// Provider cursors never see these markers.
/// </summary>
internal static class ScopeCursor
{
    internal const string InitialPagePrefix = "mailmonitor:initial-page:";
    internal const string CompletedWithoutCursor = "mailmonitor:initial-complete";

    public static (string? ProviderCursor, bool InitialListingCompleted) Decode(string? stored)
    {
        if (stored is null)
        {
            return (null, false);
        }

        if (string.Equals(stored, CompletedWithoutCursor, StringComparison.Ordinal))
        {
            return (null, true);
        }

        return stored.StartsWith(InitialPagePrefix, StringComparison.Ordinal)
            ? (stored[InitialPagePrefix.Length..], false)
            : (stored, true);
    }

    public static string? Encode(string? providerCursor, bool initialListingCompleted)
    {
        if (initialListingCompleted)
        {
            return providerCursor ?? CompletedWithoutCursor;
        }

        // An unfinished listing without a continuation cursor restarts from scratch next time.
        return providerCursor is null ? null : InitialPagePrefix + providerCursor;
    }
}
