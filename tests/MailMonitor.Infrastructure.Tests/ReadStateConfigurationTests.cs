using System.Text.Json.Nodes;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>
/// <c>general.markReadOnView</c>, <c>general.markReadOnServerOnView</c> and <c>general.trayCountMode</c> are additive:
/// older files load with the defaults and the values round-trip by name.
/// </summary>
public sealed class ReadStateConfigurationTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger<JsonConfigurationStore> _logger = new();

    public void Dispose() => _temp.Dispose();

    private string ConfigPath => _temp.Combine("config", "settings.json");

    [Fact]
    public async Task A_file_without_the_keys_loads_with_the_defaults()
    {
        var original = JsonConfigurationStoreTests.CreateFullConfiguration();
        using (var writer = new JsonConfigurationStore(ConfigPath, _time, _logger))
        {
            await writer.SaveAsync(original, TestContext.Current.CancellationToken);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        var general = json["general"]!.AsObject();
        Assert.True(general.Remove("markReadOnView"));
        Assert.True(general.Remove("markReadOnServerOnView"));
        Assert.True(general.Remove("trayCountMode"));
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), TestContext.Current.CancellationToken);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(MarkReadOnViewMode.PreviewAndWindow, loaded.General.MarkReadOnView);
        Assert.False(loaded.General.MarkReadOnServerOnView);
        Assert.Equal(TrayCountMode.New, loaded.General.TrayCountMode);
        Assert.Equal(original.Accounts.Count, loaded.Accounts.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Theory]
    [InlineData(MarkReadOnViewMode.Never, "Never", TrayCountMode.None, "None")]
    [InlineData(MarkReadOnViewMode.MessageWindow, "MessageWindow", TrayCountMode.Unread, "Unread")]
    [InlineData(MarkReadOnViewMode.PreviewAndWindow, "PreviewAndWindow", TrayCountMode.NewAndUnread, "NewAndUnread")]
    public async Task The_values_round_trip_by_name(MarkReadOnViewMode view, string viewJson, TrayCountMode tray, string trayJson)
    {
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);
        await store.SaveAsync(
            new AppConfiguration { General = new GeneralSettings { MarkReadOnView = view, MarkReadOnServerOnView = true, TrayCountMode = tray } },
            TestContext.Current.CancellationToken);

        var text = await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken);
        Assert.Contains($"\"markReadOnView\": \"{viewJson}\"", text, StringComparison.Ordinal);
        Assert.Contains($"\"trayCountMode\": \"{trayJson}\"", text, StringComparison.Ordinal);
        Assert.Contains("\"markReadOnServerOnView\": true", text, StringComparison.Ordinal);
        using var reloaded = new JsonConfigurationStore(ConfigPath, _time, _logger);
        var general = (await reloaded.LoadAsync(TestContext.Current.CancellationToken)).General;
        Assert.Equal(view, general.MarkReadOnView);
        Assert.True(general.MarkReadOnServerOnView);
        Assert.Equal(tray, general.TrayCountMode);
    }
}
