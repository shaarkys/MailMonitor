using System.Globalization;

namespace MailMonitor.Security.Content;

/// <summary>
/// The HTML body of a message, rebuilt from an allowlist (<see cref="HtmlMessageSanitizer"/>). The page contains no scripts,
/// forms, frames or remote references and carries a content security policy of its own. That alone is not a security boundary:
/// it must only be shown in an isolated view with scripts and network access turned off (ADR 0017).
/// </summary>
/// <param name="LinkBase">
/// Start of the anchor addresses. It is random for every message, so a late click on the previous message cannot open a link
/// of the next one.
/// </param>
/// <param name="Html">A complete HTML document.</param>
/// <param name="Links">The links of the document. Its anchors only hold an index into this list (<see cref="TryGetLink"/>).</param>
/// <param name="OmittedImages">Pictures contained in the message that were left out because of their size or type.</param>
public sealed record FormattedMessage(string LinkBase, string Html, IReadOnlyList<ExtractedLink> Links, int OmittedImages)
{
    /// <summary>A reserved host name (RFC 2606) that never resolves.</summary>
    private const string LinkHost = "https://link.invalid/";

    /// <summary>Pictures on the internet that are placeholders in <see cref="Html"/>; tracking pixels are not listed.</summary>
    public IReadOnlyList<RemotePicture> RemotePictures { get; init; } = [];

    internal static string NewLinkBase() => $"{LinkHost}{Guid.NewGuid():N}/";

    /// <summary>The link behind the address of an anchor of <see cref="Html"/>, or null for any other address.</summary>
    public ExtractedLink? TryGetLink(Uri? address) =>
        address is { IsAbsoluteUri: true }
        && address.AbsoluteUri.StartsWith(LinkBase, StringComparison.Ordinal)
        && int.TryParse(address.AbsoluteUri.AsSpan(LinkBase.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
        && index < Links.Count
            ? Links[index]
            : null;
}
