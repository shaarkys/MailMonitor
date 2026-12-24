using System.Net;
using System.Text;
using System.Text.Json;
using MailMonitor.Core.Updates;
using MailMonitor.Infrastructure.Tests.AccountDiscovery;
using MailMonitor.Infrastructure.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests.Updates;

public sealed class GitHubUpdateCheckerTests : IDisposable
{
    private const string Api = "https://api.github.com/repos/owner/App/releases";

    private readonly FakeHttpHandler _http = new();
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _http.Dispose();

    [Theory]
    [InlineData("0.1.0-beta.2", "0.1.0-beta.10", false, "0.1.0-beta.10")] // a preview always gets newer previews
    [InlineData("0.1.0-beta.2", "0.1.0", false, "0.1.0")]
    [InlineData("0.1.0-beta.2", "0.1.0-beta.2", false, null)]
    [InlineData("0.1.0-beta.2", "0.1.0-beta.1", false, null)] // never a downgrade
    [InlineData("0.1.0", "0.2.0-beta.1", false, null)]
    [InlineData("0.1.0", "0.2.0-beta.1", true, "0.2.0-beta.1")]
    [InlineData("0.9.0", "0.10.0", false, "0.10.0")]
    public async Task Offers_only_a_newer_version(string installed, string published, bool includePrereleases, string? expected)
    {
        Answer(Release("v" + published));

        var result = await Checker(installed).CheckAsync(includePrereleases, Ct);

        Assert.Equal(expected is null ? UpdateCheckStatus.UpToDate : UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(expected, result.Update?.Version.ToString());
    }

    [Fact]
    public async Task Picks_the_newest_and_ignores_drafts_flagged_previews_and_unusable_tags()
    {
        Answer(
            Release("v9.0.0", draft: true),
            Release("v8.0.0", prerelease: true),
            Release("v7.0.0/../../evil"),
            Release("7.0.0"),
            Release("v01.0.0"),
            Release("v1.1.0"),
            Release("v1.2.0"));

        var update = (await Checker("1.0.0").CheckAsync(false, Ct)).Update!;

        Assert.Equal("1.2.0", update.Version.ToString());
        Assert.Equal(new Uri("https://github.com/owner/App/releases/tag/v1.2.0"), update.PageUri);
        var request = Assert.Single(_http.Requests);
        Assert.Equal("?per_page=30", request.Query);
    }

    [Fact]
    public async Task Notes_are_the_changes_as_sanitized_plain_text()
    {
        Answer(Release("v2.0.0", body: "Download [x](https://evil.example/a.exe)\r\n\r\n## Changes\r\n\r\n### Fixed\r\n\r\n- **Bold** `code` [link](https://example.org).\u202E\r\n"));

        var update = (await Checker("1.0.0").CheckAsync(false, Ct)).Update!;

        Assert.Equal("Fixed\n\n• Bold code link.", update.Notes);
        Assert.True(GitHubUpdateChecker.PlainNotes(new string('a', 100_000)).Length <= GitHubUpdateChecker.MaxNotesLength + 1);
    }

    [Fact]
    public async Task Failures_are_told_apart()
    {
        var checker = Checker("1.0.0");
        _http.Route(Api, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        Assert.Equal(UpdateCheckStatus.ServerError, (await checker.CheckAsync(false, Ct)).Status);

        foreach (var body in new[] { "not json", "{}", "[1]" })
        {
            Raw(body);
            Assert.Equal(UpdateCheckStatus.ServerError, (await checker.CheckAsync(false, Ct)).Status);
        }

        Raw("[" + new string(' ', GitHubUpdateChecker.MaxResponseBytes) + "]");
        Assert.Equal(UpdateCheckStatus.ServerError, (await checker.CheckAsync(false, Ct)).Status);

        _http.Route(Api, (_, _) => throw new HttpRequestException("down"));
        Assert.Equal(UpdateCheckStatus.NetworkError, (await checker.CheckAsync(false, Ct)).Status);

        _http.Hang(Api);
        var check = checker.CheckAsync(false, Ct);
        _time.Advance(GitHubUpdateChecker.RequestTimeout);
        Assert.Equal(UpdateCheckStatus.NetworkError, (await check).Status);
    }

    [Fact]
    public async Task Redirects_are_followed_only_on_the_api_host()
    {
        _http.Redirect(Api, "https://api.github.com/repositories/1/releases", HttpStatusCode.MovedPermanently);
        _http.Route("https://api.github.com/repositories/1/releases", (_, _) => Task.FromResult(Json("[" + Release("v2.0.0") + "]")));
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, (await Checker("1.0.0").CheckAsync(false, Ct)).Status);

        foreach (var target in new[] { "https://evil.example/releases", "http://api.github.com/releases", "https://u@api.github.com/releases" })
        {
            _http.Requests.Clear();
            _http.Redirect(Api, target);
            Assert.Equal(UpdateCheckStatus.ServerError, (await Checker("1.0.0").CheckAsync(false, Ct)).Status);
            Assert.Single(_http.Requests);
        }
    }

    [Theory]
    [InlineData(null, "1.0.0")]
    [InlineData("https://example.org/owner/App", "1.0.0")]
    [InlineData("https://github.com/owner/App/../x", "1.0.0")]
    [InlineData("https://github.com/owner/App", "local")]
    public async Task Builds_without_a_usable_address_or_version_make_no_request(string? url, string version)
    {
        var checker = new GitHubUpdateChecker(new FakeHttpClientFactory(_http), new UpdateCheckOptions(url, version), _time, NullLogger<GitHubUpdateChecker>.Instance);

        Assert.Equal(UpdateCheckStatus.NotSupported, (await checker.CheckAsync(true, Ct)).Status);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public void Versions_are_ordered_as_semantic_versioning_says()
    {
        string[] ordered = ["1.0.0-1", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0"];
        var versions = ordered.Select(t =>
        {
            Assert.True(SemanticVersion.TryParse(t, out var v));
            Assert.Equal(t, v.ToString());
            return v;
        }).ToList();
        for (var i = 0; i < versions.Count; i++)
        {
            for (var j = 0; j < versions.Count; j++)
            {
                Assert.Equal(Math.Sign(i.CompareTo(j)), Math.Sign(versions[i].CompareTo(versions[j])));
            }
        }

        foreach (var invalid in new[] { "", "1", "1.0", "1.0.0.0", "1.0.0-", "1.0.0-a..b", "1.0.0-01", "1.0.0+x", " 1.0.0", "1.0.0-a/b", "99999999999.0.0", "١.0.0" })
        {
            Assert.False(SemanticVersion.TryParse(invalid, out _), invalid);
        }
    }

    private static string Release(string tag, bool prerelease = false, bool draft = false, string body = "") =>
        JsonSerializer.Serialize(new { tag_name = tag, prerelease, draft, body, html_url = "https://evil.example/" });

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private void Answer(params string[] releases) => Raw("[" + string.Join(',', releases) + "]");

    private void Raw(string body) => _http.Route(Api, (_, _) => Task.FromResult(Json(body)));

    private GitHubUpdateChecker Checker(string installed) =>
        new(new FakeHttpClientFactory(_http), new UpdateCheckOptions("https://github.com/owner/App", installed), _time, NullLogger<GitHubUpdateChecker>.Instance);
}
