using System.Text.Json.Nodes;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>
/// <c>general.deleteMode</c>, <c>general.confirmMoveToTrash</c>, <c>general.confirmPermanentDelete</c>, <c>ui.unreadOnly</c> and
/// <c>ui.selectedNavigation</c> are additive: older files load with the defaults and the values round-trip.
/// </summary>
public sealed class DeleteAndViewStateConfigurationTests : IDisposable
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
        var general = json["general"]!.AsObject();
        Assert.True(general.Remove("deleteMode"));
        Assert.True(general.Remove("confirmMoveToTrash"));
        Assert.True(general.Remove("confirmPermanentDelete"));
        var ui = json["ui"]!.AsObject();
        Assert.True(ui.Remove("unreadOnly"));
        ui.Remove("selectedNavigation");
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), Ct);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(Ct);

        Assert.Equal(DeleteMode.Immediate, loaded.General.DeleteMode);
        Assert.True(loaded.General.ConfirmMoveToTrash);
        Assert.True(loaded.General.ConfirmPermanentDelete);
        Assert.False(loaded.Ui.UnreadOnly);
        Assert.Null(loaded.Ui.SelectedNavigation);
        Assert.Equal(original.Accounts.Count, loaded.Accounts.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task The_values_round_trip()
    {
        var account = AccountId.New();
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);
        await store.SaveAsync(
            new AppConfiguration
            {
                General = new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion, ConfirmMoveToTrash = false, ConfirmPermanentDelete = false },
                Ui = new UiPreferences
                {
                    UnreadOnly = true,
                    SelectedNavigation = new NavigationSelection { AccountId = account, FolderId = "INBOX" },
                    SortColumn = "Subject",
                    SortDescending = false,
                },
            },
            Ct);

        var text = await File.ReadAllTextAsync(ConfigPath, Ct);
        Assert.Contains("\"deleteMode\": \"MarkForDeletion\"", text, StringComparison.Ordinal);
        Assert.Contains("\"confirmMoveToTrash\": false", text, StringComparison.Ordinal);
        Assert.Contains("\"unreadOnly\": true", text, StringComparison.Ordinal);
        using var reloaded = new JsonConfigurationStore(ConfigPath, _time, _logger);
        var loaded = await reloaded.LoadAsync(Ct);
        Assert.Equal(DeleteMode.MarkForDeletion, loaded.General.DeleteMode);
        Assert.False(loaded.General.ConfirmMoveToTrash);
        Assert.False(loaded.General.ConfirmPermanentDelete);
        Assert.True(loaded.Ui.UnreadOnly);
        Assert.Equal(account, loaded.Ui.SelectedNavigation?.AccountId);
        Assert.Equal("INBOX", loaded.Ui.SelectedNavigation?.FolderId);
        Assert.Equal("Subject", loaded.Ui.SortColumn);
        Assert.False(loaded.Ui.SortDescending);
    }

    [Fact]
    public async Task An_unknown_delete_mode_is_rejected_by_name()
    {
        using (var writer = new JsonConfigurationStore(ConfigPath, _time, _logger))
        {
            await writer.SaveAsync(new AppConfiguration(), Ct);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, Ct))!.AsObject();
        json["general"]!.AsObject()["deleteMode"] = "Shred";
        await File.WriteAllTextAsync(ConfigPath, json.ToJsonString(), Ct);
        using var store = new JsonConfigurationStore(ConfigPath, _time, _logger);

        var loaded = await store.LoadAsync(Ct);

        // An invalid file is never half applied: it is moved aside and the defaults are used.
        Assert.Equal(DeleteMode.Immediate, loaded.General.DeleteMode);
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }
}
