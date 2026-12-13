using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MailMonitor.Core.AccountSetup;

namespace MailMonitor.Infrastructure.AccountDiscovery;

internal enum FetchStatus
{
    Success,
    NotFound,
    HttpError,
    RedirectNotHttps,
    RedirectForeignHost,
    TooManyRedirects,
    NotXml,
    TooLarge,
    InvalidEncoding,
    NetworkError,
    TimedOut,
}

internal sealed record FetchResult(FetchStatus Status, string? Content = null, int? StatusCode = null)
{
    public string DetailCode => Status switch
    {
        FetchStatus.NotFound or FetchStatus.HttpError => DiscoveryStepDetails.HttpStatus + "-" + (StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"),
        FetchStatus.RedirectNotHttps => DiscoveryStepDetails.RedirectNotHttps,
        FetchStatus.RedirectForeignHost => DiscoveryStepDetails.RedirectForeignHost,
        FetchStatus.TooManyRedirects => DiscoveryStepDetails.TooManyRedirects,
        FetchStatus.NotXml => DiscoveryStepDetails.NotXml,
        FetchStatus.TooLarge => DiscoveryStepDetails.TooLarge,
        FetchStatus.InvalidEncoding => DiscoveryStepDetails.InvalidEncoding,
        FetchStatus.NetworkError => DiscoveryStepDetails.NetworkError,
        _ => string.Empty,
    };
}

/// <summary>
/// HTTPS-only GET of small XML documents from untrusted servers. The named client has
/// <c>AllowAutoRedirect=false</c>; redirects are followed here, at most <see cref="MaxRedirects"/>
/// times, only to https URLs without user info and only to hosts the caller allows. Bodies are
/// capped at <see cref="MaxResponseBytes"/>, must have an XML content type and must be UTF-8.
/// Certificate validation is the platform default and is never relaxed.
/// </summary>
internal sealed class DiscoveryHttpFetcher
{
    public const int MaxRedirects = 3;
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>Per-request timeout (autoconfig.md section 2: HTTP 10 s).</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HttpClient _client;
    private readonly TimeProvider _timeProvider;

    public DiscoveryHttpFetcher(HttpClient client, TimeProvider timeProvider)
    {
        _client = client;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Fetches <paramref name="uri"/>. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> is cancelled; a per-request timeout yields <see cref="FetchStatus.TimedOut"/>.
    /// </summary>
    public async Task<FetchResult> GetXmlAsync(Uri uri, Func<Uri, bool> isRedirectHostAllowed, CancellationToken cancellationToken)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return new FetchResult(FetchStatus.RedirectNotHttps);
        }

        using var timeout = new CancellationTokenSource(RequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var current = uri;
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml"));
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (redirects >= MaxRedirects)
                    {
                        return new FetchResult(FetchStatus.TooManyRedirects, StatusCode: status);
                    }

                    var target = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (target.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(target.UserInfo))
                    {
                        return new FetchResult(FetchStatus.RedirectNotHttps, StatusCode: status);
                    }

                    if (!isRedirectHostAllowed(target))
                    {
                        return new FetchResult(FetchStatus.RedirectForeignHost, StatusCode: status);
                    }

                    current = target;
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    return new FetchResult(FetchStatus.NotFound, StatusCode: status);
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return new FetchResult(FetchStatus.HttpError, StatusCode: status);
                }

                return await ReadXmlBodyAsync(response, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FetchResult(FetchStatus.TimedOut);
        }
        catch (HttpRequestException)
        {
            // DNS failure, refused connection, TLS/certificate failure. The exception text may contain
            // the request URI, so it is not propagated.
            return new FetchResult(FetchStatus.NetworkError);
        }
    }

    private static async Task<FetchResult> ReadXmlBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var contentType = response.Content.Headers.ContentType;
        var mediaType = contentType?.MediaType?.ToLowerInvariant();
        if (mediaType is null || !(mediaType is "application/xml" or "text/xml" || mediaType.EndsWith("+xml", StringComparison.Ordinal)))
        {
            return new FetchResult(FetchStatus.NotXml, StatusCode: 200);
        }

        var charset = contentType!.CharSet?.Trim('"', ' ').ToLowerInvariant();
        if (charset is not (null or "" or "utf-8" or "utf8" or "us-ascii"))
        {
            return new FetchResult(FetchStatus.InvalidEncoding, StatusCode: 200);
        }

        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            return new FetchResult(FetchStatus.TooLarge, StatusCode: 200);
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[MaxResponseBytes + 1];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxResponseBytes)
                {
                    return new FetchResult(FetchStatus.TooLarge, StatusCode: 200);
                }
            }

            var span = buffer.AsSpan(0, total);
            if (span.StartsWith(Encoding.UTF8.Preamble))
            {
                span = span[Encoding.UTF8.Preamble.Length..];
            }

            try
            {
                return new FetchResult(FetchStatus.Success, StrictUtf8.GetString(span), 200);
            }
            catch (DecoderFallbackException)
            {
                return new FetchResult(FetchStatus.InvalidEncoding, StatusCode: 200);
            }
        }
    }
}
