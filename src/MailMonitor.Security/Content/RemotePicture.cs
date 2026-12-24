using System.Collections.Frozen;

namespace MailMonitor.Security.Content;

/// <summary>
/// A picture on the internet that a formatted message refers to. The page contains only a placeholder with the identifier;
/// nothing is loaded unless the user allows it (ADR 0018).
/// </summary>
public sealed class RemotePicture
{
    private const int MaxAddressLength = 4096;

    private static readonly FrozenSet<string> Types =
        FrozenSet.ToFrozenSet(["image/png", "image/jpeg", "image/gif", "image/webp"], StringComparer.Ordinal);

    private readonly string _imageEnd;

    internal RemotePicture(string id, Uri address, string imageEnd)
    {
        Id = id;
        Address = address;
        _imageEnd = imageEnd;
    }

    /// <summary>Value of the placeholder's <c>data-mm-picture</c> attribute; random for every message.</summary>
    public string Id { get; }

    /// <summary>Always https on the default port and without credentials.</summary>
    public Uri Address { get; }

    /// <summary>The element that replaces the placeholder, with the picture embedded.</summary>
    public string CreateImage(string mediaType, ReadOnlySpan<byte> data) => Types.Contains(mediaType)
        ? string.Concat($"<img src=\"data:{mediaType};base64,", Convert.ToBase64String(data), _imageEnd)
        : throw new ArgumentException("Unsupported picture type.", nameof(mediaType));

    /// <summary>Some host names pass <see cref="Uri"/> but fail when they are converted for the request.</summary>
    private static bool HasValidHost(Uri address)
    {
        try
        {
            return address.IdnHost.Length > 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    /// <summary>The address to load for a picture source, or null when it is not a plain web address. http becomes https.</summary>
    public static Uri? TryGetAddress(string? source)
    {
        var text = source?.Trim() ?? string.Empty;
        if (text.StartsWith("//", StringComparison.Ordinal))
        {
            text = "https:" + text;
        }

        if (text.Length is 0 or > MaxAddressLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || !address.IsDefaultPort
            || address.UserInfo.Length > 0
            || !HasValidHost(address))
        {
            return null;
        }

        return address.Scheme == Uri.UriSchemeHttps
            ? address
            : new UriBuilder(address) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
    }
}
