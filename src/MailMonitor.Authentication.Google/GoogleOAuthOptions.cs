namespace MailMonitor.Authentication.Google;

/// <summary>Tunable limits of the Google installed-app flow. Defaults follow oauth-security-checklist R3/R8.</summary>
public sealed class GoogleOAuthOptions
{
    /// <summary>How long the loopback listener waits for the browser redirect (checklist R3: 10 minutes).</summary>
    public TimeSpan InteractiveTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Per-request timeout for token, refresh and revocation calls.</summary>
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Time allowed for a browser to send the request headers of one callback connection (checklist R8: 5 s).</summary>
    public TimeSpan CallbackReadTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Maximum size of a token-endpoint response body.</summary>
    public int MaxResponseBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// Invalid loopback requests tolerated (stray browser requests, port scanners) before the
    /// pending sign-in is aborted. Invalid requests never consume the pending authorization.
    /// </summary>
    public int MaxInvalidCallbackRequests { get; set; } = 20;

    /// <summary>
    /// Reject the callback when Google omits the RFC 9207 <c>iss</c> parameter. A present
    /// <c>iss</c> is always compared and a mismatch is always rejected. Off by default because it
    /// is UNVERIFIED whether Google appends <c>iss</c> to Desktop-client loopback redirects
    /// (google.md §2.2); enable after developer testing confirms it.
    /// </summary>
    public bool RequireIssuerParameter { get; set; }

    /// <summary>Allowed clock skew when validating ID-token <c>exp</c>/<c>iat</c>.</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Title of the static page the browser shows after the redirect (plain text, HTML-encoded on output, no external
    /// resources). The desktop layer sets a localized value from its resources.
    /// </summary>
    public string CallbackPageTitle { get; set; } = "Sign-in finished";

    /// <summary>Message of the static page shown after the redirect (plain text).</summary>
    public string CallbackPageMessage { get; set; } = "You can close this browser tab and return to the application.";

    internal void Validate()
    {
        if (InteractiveTimeout <= TimeSpan.Zero || HttpTimeout <= TimeSpan.Zero || CallbackReadTimeout <= TimeSpan.Zero
            || ClockSkew < TimeSpan.Zero || MaxResponseBytes < 1024 || MaxInvalidCallbackRequests < 1
            || string.IsNullOrWhiteSpace(CallbackPageTitle) || CallbackPageMessage is null)
        {
            throw new InvalidOperationException("Google OAuth options contain an invalid limit.");
        }
    }
}
