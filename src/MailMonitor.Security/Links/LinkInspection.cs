namespace MailMonitor.Security.Links;

/// <summary>What the UI may do with a link.</summary>
public enum LinkVerdict
{
    /// <summary>http/https link without detected risk; may be opened after the usual confirmation.</summary>
    Allowed = 0,

    /// <summary>http/https link with risk indicators; may be opened only after a prominent warning.</summary>
    Warn = 1,

    /// <summary>Must not be opened. The link may still be shown as escaped text.</summary>
    Block = 2,
}

/// <summary>Risk indicators found by <see cref="LinkInspector"/>.</summary>
[Flags]
public enum LinkRisk
{
    None = 0,

    /// <summary>Scheme other than http/https (javascript:, data:, file:, vbscript:, ms-*:, mailto:, ...).</summary>
    DisallowedScheme = 1 << 0,

    /// <summary>The href is empty, relative, unparsable or has an invalid host.</summary>
    Malformed = 1 << 1,

    /// <summary>The URL carries user information ("user:pass@host"), a classic disguise technique.</summary>
    EmbeddedCredentials = 1 << 2,

    /// <summary>The host contains non-ASCII characters (shown as punycode).</summary>
    InternationalizedHost = 1 << 3,

    /// <summary>A host label mixes Latin letters with Cyrillic or Greek letters (homograph heuristic).</summary>
    MixedScriptHost = 1 << 4,

    /// <summary>The href or display text contains bidi override/isolate or invisible formatting characters.</summary>
    BidiOrInvisibleCharacters = 1 << 5,

    /// <summary>The display text looks like a URL or domain that differs from the real host.</summary>
    DisplayTextMismatch = 1 << 6,

    /// <summary>The host is an IP address literal.</summary>
    IpAddressHost = 1 << 7,

    /// <summary>The URL uses a non-default port.</summary>
    NonDefaultPort = 1 << 8,

    /// <summary>The href itself spells the host in punycode ("xn--").</summary>
    PunycodeHost = 1 << 9,

    /// <summary>The href is unusually long.</summary>
    ExcessiveLength = 1 << 10,
}

/// <summary>
/// Result of inspecting one link. Opening is decided by <see cref="Verdict"/> and
/// <see cref="IsOpenable"/>; <see cref="SafeDisplayUrl"/> is what the confirmation dialog shows.
/// </summary>
public sealed record LinkInspection
{
    /// <summary>The parsed absolute URI for http/https links; null when the link must not be opened or is malformed.</summary>
    public Uri? Uri { get; init; }

    public LinkVerdict Verdict { get; init; }

    public LinkRisk Risks { get; init; }

    /// <summary>Lower-case scheme without the colon, or empty when none could be determined.</summary>
    public string Scheme { get; init; } = string.Empty;

    /// <summary>Host in ASCII (punycode) form; empty when there is no host.</summary>
    public string DisplayHostAscii { get; init; } = string.Empty;

    /// <summary>Host in Unicode form with invisible characters escaped; empty when there is no host.</summary>
    public string DisplayHostUnicode { get; init; } = string.Empty;

    /// <summary>The real target with punycode host, credentials hidden and bidi/control characters escaped.</summary>
    public string SafeDisplayUrl { get; init; } = string.Empty;

    /// <summary>True only for http/https links whose verdict is not <see cref="LinkVerdict.Block"/>.</summary>
    public bool IsOpenable => Uri is not null && Verdict != LinkVerdict.Block;

    public bool HasRisk(LinkRisk risk) => (Risks & risk) == risk;
}
