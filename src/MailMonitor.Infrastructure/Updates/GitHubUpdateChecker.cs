using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailMonitor.Core.Updates;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Updates;

/// <param name="ProjectUrl">The project's GitHub address, <c>https://github.com/owner/repository</c>.</param>
/// <param name="CurrentVersion">The installed version.</param>
public sealed record UpdateCheckOptions(string? ProjectUrl, string CurrentVersion);

/// <summary>
/// Reads the project's public GitHub releases (one anonymous HTTPS GET without identifiers). The answer is untrusted: its
/// size and time are bounded, only strictly parsed version numbers are used, the page address is built from the project's
/// own address, and the release notes become plain text.
/// </summary>
public sealed partial class GitHubUpdateChecker : IUpdateChecker
{
    public const string HttpClientName = "MailMonitor.Updates";

    internal const int MaxResponseBytes = 2 * 1024 * 1024;
    internal const int MaxNotesLength = 6000;
    private const int MaxRedirects = 2;
    private const string ApiHost = "api.github.com";

    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly IHttpClientFactory _clients;
    private readonly UpdateCheckOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<GitHubUpdateChecker> _logger;

    public GitHubUpdateChecker(IHttpClientFactory clients, UpdateCheckOptions options, TimeProvider timeProvider, ILogger<GitHubUpdateChecker> logger)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _clients = clients;
        _options = options;
        _time = timeProvider;
        _logger = logger;
    }

    public async Task<UpdateCheckResult> CheckAsync(bool includePrereleases, CancellationToken cancellationToken)
    {
        if (_options.ProjectUrl is not { } url || ProjectPattern().Match(url) is not { Success: true } project
            || !SemanticVersion.TryParse(_options.CurrentVersion, out var current))
        {
            return new UpdateCheckResult(UpdateCheckStatus.NotSupported);
        }

        var repository = project.Groups[1].Value;
        using var timeout = new CancellationTokenSource(RequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var body = await GetReleasesAsync(new Uri($"https://{ApiHost}/repos/{repository}/releases?per_page=30"), linked.Token).ConfigureAwait(false);
            if (body is null)
            {
                return new UpdateCheckResult(UpdateCheckStatus.ServerError);
            }

            using var document = JsonDocument.Parse(body.Value);
            var newest = Newest(document.RootElement, includePrereleases || current.IsPrerelease);
            if (newest is not { } found || found.Version.CompareTo(current) <= 0)
            {
                LogUpToDate(_logger);
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
            }

            LogAvailable(_logger, found.Version);
            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                new AvailableUpdate(found.Version, new Uri($"https://github.com/{repository}/releases/tag/v{found.Version}"), PlainNotes(found.Notes)));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, "timeout");
            return new UpdateCheckResult(UpdateCheckStatus.NetworkError);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            LogFailed(_logger, ex.GetType().Name);
            return new UpdateCheckResult(UpdateCheckStatus.NetworkError);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            LogFailed(_logger, ex.GetType().Name);
            return new UpdateCheckResult(UpdateCheckStatus.ServerError);
        }
    }

    /// <summary>The answer, or null when the server did not give a usable one. Redirects (a renamed project) stay on the API host.</summary>
    private async Task<ReadOnlyMemory<byte>?> GetReleasesAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var client = _clients.CreateClient(HttpClientName);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location && redirects < MaxRedirects)
            {
                var target = new Uri(uri, location);
                if (target.Scheme == Uri.UriSchemeHttps && target.Host == ApiHost && target.IsDefaultPort && target.UserInfo.Length == 0)
                {
                    uri = target;
                    continue;
                }
            }

            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                LogRefused(_logger, (int)response.StatusCode);
                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxResponseBytes)
                    {
                        LogFailed(_logger, "response too large");
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }

                return buffer.ToArray();
            }
        }
    }

    private static (SemanticVersion Version, string Notes)? Newest(JsonElement releases, bool includePrereleases)
    {
        (SemanticVersion Version, string Notes)? newest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (IsTrue(release, "draft")
                || Text(release, "tag_name") is not { } tag
                || !tag.StartsWith('v')
                || !SemanticVersion.TryParse(tag[1..], out var version)
                || (!includePrereleases && (version.IsPrerelease || IsTrue(release, "prerelease"))))
            {
                continue;
            }

            if (newest is not { } best || version.CompareTo(best.Version) > 0)
            {
                newest = (version, Text(release, "body") ?? string.Empty);
            }
        }

        return newest;
    }

    private static bool IsTrue(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The "Changes" part of the release text (the rest is download help), without Markdown markup and links.</summary>
    internal static string PlainNotes(string markdown)
    {
        var text = DisplayTextSanitizer.CleanMultiline(markdown, MaxNotesLength * 4);
        const string heading = "\n## Changes\n";
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        if (start >= 0)
        {
            text = text[(start + heading.Length)..];
        }

        var lines = text.Split('\n').Select(line =>
        {
            var plain = LinkPattern().Replace(line.TrimEnd(), "$1").Replace("`", string.Empty, StringComparison.Ordinal).Replace("**", string.Empty, StringComparison.Ordinal);
            return plain.StartsWith('#') ? plain.TrimStart('#').Trim() : plain.StartsWith("- ", StringComparison.Ordinal) ? "• " + plain[2..] : plain;
        });
        var result = BlankLinesPattern().Replace(string.Join('\n', lines), "\n\n").Trim();
        return result.Length > MaxNotesLength ? result[..MaxNotesLength].TrimEnd() + "…" : result;
    }

    [GeneratedRegex(@"\Ahttps://github\.com/([A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100})/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex(@"\[([^\[\]]*)\]\([^()\s]*\)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex BlankLinesPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: this version is the newest one")]
    private static partial void LogUpToDate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update check: version {Version} is available")]
    private static partial void LogAvailable(ILogger logger, SemanticVersion version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check refused by the server (HTTP {StatusCode})")]
    private static partial void LogRefused(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check failed ({Reason})")]
    private static partial void LogFailed(ILogger logger, string reason);
}
