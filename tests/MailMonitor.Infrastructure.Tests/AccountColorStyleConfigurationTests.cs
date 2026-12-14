using System.Text.Json.Nodes;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary><c>general.accountColorStyle</c> is additive: older files load with the default, values round-trip by name.</summary>
public sealed class AccountColorStyleConfigurationTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger<JsonConfigurationStore> _logger = new();

    public void Dispose() => _temp.Dispose();

    private string ConfigPath => _temp.Combine("config", "settings.json");

    [Fact]
    public async Task A_file_without_the_key_loads_with_the_stripe()
    {
        // A complete file as written before the key existed: save one and remove the key.
        var original = JsonConfigurationStoreTests.CreateFullConfiguration();
        original = original with
        {
            General = original.General with { AccountColorStyle = MessageListAccountColorStyle.None },
            Accounts = [.. original.Accounts.Select(a => a with { Color = null })],
        };
        using (var writer = new JsonConfigurationStore(ConfigPath, _time, _logger))
        {
            await writer.SaveAsync(original, TestContext.Current.CancellationToken);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        Assert.True(json["general"]!.AsObject().Remove("accountColorStyle"));
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), TestContext.Current.CancellationToken);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(MessageListAccountColorStyle.Stripe, loaded.General.AccountColorStyle);
        Assert.Equal(original.General.CompactMode, loaded.General.CompactMode);
        Assert.Equal(original.Accounts.Count, loaded.Accounts.Count);
        Assert.All(loaded.Accounts, a => Assert.Null(a.Color));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Theory]
    [InlineData(MessageListAccountColorStyle.RowTint, "RowTint")]
    [InlineData(MessageListAccountColorStyle.LeftBorder, "LeftBorder")]
    [InlineData(MessageListAccountColorStyle.None, "None")]
    public async Task The_style_round_trips_by_name(MessageListAccountColorStyle style, string json)
    {
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);
        await store.SaveAsync(new AppConfiguration { General = new GeneralSettings { AccountColorStyle = style } }, TestContext.Current.CancellationToken);

        var text = await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken);
        Assert.Contains($"\"accountColorStyle\": \"{json}\"", text, StringComparison.Ordinal);
        using var reloaded = new JsonConfigurationStore(ConfigPath, _time, _logger);
        Assert.Equal(style, (await reloaded.LoadAsync(TestContext.Current.CancellationToken)).General.AccountColorStyle);
    }
}
