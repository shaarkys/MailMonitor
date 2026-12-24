namespace MailMonitor.Core.Messages;

/// <param name="MediaType">Detected from the content, never taken from the server's answer.</param>
/// <param name="Data">The picture file, not decoded.</param>
public sealed record RemotePictureData(string MediaType, byte[] Data);

/// <summary>
/// Downloads one picture a message refers to. The sender can see such a download, so it may only be called after the user
/// asked for the pictures of a message or turned them on in the settings (ADR 0018).
/// </summary>
public interface IRemotePictureLoader
{
    /// <summary>Returns null when the picture cannot or must not be loaded. Throws only when cancelled.</summary>
    Task<RemotePictureData?> LoadAsync(Uri address, int maxBytes, CancellationToken cancellationToken);
}
