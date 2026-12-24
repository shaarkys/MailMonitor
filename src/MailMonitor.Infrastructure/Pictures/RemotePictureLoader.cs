using System.Net;
using System.Net.Sockets;
using MailMonitor.Core.Messages;
using MailMonitor.Security.Content;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Pictures;

/// <summary>
/// Downloads pictures of messages (ADR 0018): https only, every redirect checked again, public addresses only, no cookies,
/// credentials or referrer, limited in size and time. The content decides what counts as a picture. Addresses are never logged.
/// </summary>
internal sealed partial class RemotePictureLoader(IHttpClientFactory clients, TimeProvider time, ILogger<RemotePictureLoader> logger) : IRemotePictureLoader
{
    public const string HttpClientName = "MailMonitor.RemotePictures";

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private const int MaxRedirects = 5;
    private const int ChunkSize = 32 * 1024;

    public async Task<RemotePictureData?> LoadAsync(Uri address, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        using var timeout = new CancellationTokenSource(Timeout, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            return await DownloadAsync(address, maxBytes, both.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or InvalidOperationException
            or FormatException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var errorType = ex.GetType().Name;
            LogFailed(logger, errorType);

            return null;
        }
    }

    private async Task<RemotePictureData?> DownloadAsync(Uri address, int maxBytes, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(HttpClientName);
        var next = RemotePicture.TryGetAddress(address.AbsoluteUri);
        for (var hop = 0; next is not null && hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                next = response.Headers.Location is { } location && Uri.TryCreate(next, location, out var target)
                    ? RemotePicture.TryGetAddress(target.AbsoluteUri)
                    : null;
                continue;
            }

            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maxBytes)
            {
                return null;
            }

            var data = await ReadAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false);
            return data is not null && DetectType(data) is { } type ? new RemotePictureData(type, data) : null;
        }

        return null;
    }

    private static async Task<byte[]?> ReadAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[ChunkSize];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    internal static string? DetectType(ReadOnlySpan<byte> data) => data switch
    {
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, 0x38, 0x37 or 0x39, 0x61, ..] => "image/gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        _ => null,
    };

    /// <summary>Connects only to public addresses. The name is resolved here, so it cannot change between check and use.</summary>
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var target = context.DnsEndPoint;
        var addresses = (await Dns.GetHostAddressesAsync(target.Host, cancellationToken).ConfigureAwait(false))
            .Where(PublicAddress.IsPublic)
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();
        if (addresses.Length == 0)
        {
            throw new HttpRequestException("The server has no public address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, target.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A picture of a message could not be loaded ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
