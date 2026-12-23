using System.Text.Json.Nodes;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>
/// <c>general.navigationLayout</c> and the <c>updates</c> section are additive: older files load with the defaults, the values
/// round-trip, and an unknown layout name is refused like every other strict enum.
/// </summary>
public sealed class NavigationAndUpdatesConfigurationTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger<JsonConfigurationStore> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private string ConfigPath => _temp.Combine("config", "settings.json");

    [Fact]
    public async Task A_file_without_the_keys_loads_with_the_defaults()
    {
        var original = JsonConfigurationStoreTests.CreateFullConfiguration();
        using (var writer = new JsonConfigurationStore(ConfigPath, _time, _logger))
        {
            await writer.SaveAsync(original, Ct);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, Ct))!.AsObject();
        Assert.True(json["general"]!.AsObject().Remove("navigationLayout"));
        Assert.True(json.Remove("updates"));
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), Ct);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(Ct);

        Assert.Equal(NavigationLayout.SidePanel, loaded.General.NavigationLayout);
        Assert.NotNull(loaded.Updates);
        Assert.False(loaded.Updates.CheckAutomatically);
        Assert.False(loaded.Updates.IncludePrereleases);
        Assert.Equal(UpdateSettings.GitHubReleasesSource, loaded.Updates.Source);
        Assert.Equal(original.Accounts.Count, loaded.Accounts.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task The_values_round_trip_as_names_without_comments()
    {
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);
        await store.SaveAsync(
            new AppConfiguration
            {
                General = new GeneralSettings { NavigationLayout = NavigationLayout.Tabs },
                Updates = new UpdateSettings { CheckAutomatically = true, IncludePrereleases = true },
            },
            Ct);

        var text = await File.ReadAllTextAsync(ConfigPath, Ct);
        Assert.Contains("\"navigationLayout\": \"Tabs\"", text, StringComparison.Ordinal);
        Assert.Contains("\"checkAutomatically\": true", text, StringComparison.Ordinal);
        Assert.Contains("\"includePrereleases\": true", text, StringComparison.Ordinal);
        Assert.Contains("\"source\": \"GitHubReleases\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("//", text.Replace("https://", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        using var reloaded = new JsonConfigurationStore(ConfigPath, _time, _logger);
        var loaded = await reloaded.LoadAsync(Ct);
        Assert.Equal(NavigationLayout.Tabs, loaded.General.NavigationLayout);
        Assert.True(loaded.Updates.CheckAutomatically);
        Assert.True(loaded.Updates.IncludePrereleases);
    }

    [Theory]
    [InlineData("\"Ribbon\"")]
    [InlineData("1")]
    public async Task An_unknown_or_numeric_layout_is_not_loaded_silently(string value)
    {
        using (var writer = new JsonConfigurationStore(ConfigPath, _time, _logger))
        {
            await writer.SaveAsync(new AppConfiguration(), Ct);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, Ct))!.AsObject();
        json["general"]!.AsObject()["navigationLayout"] = JsonNode.Parse(value);
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), Ct);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(Ct);

        // The store's corrupt-file handling applies (the file is kept aside), never a hand-edited numeric value.
        Assert.Equal(NavigationLayout.SidePanel, loaded.General.NavigationLayout);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }
}
