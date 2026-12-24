using System.Text;
using System.Text.Json.Nodes;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Security;
using MailMonitor.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

public sealed class JsonConfigurationStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger<JsonConfigurationStore> _logger = new();

    public void Dispose() => _temp.Dispose();

    private string ConfigPath => _temp.Combine("config", "settings.json");

    private JsonConfigurationStore CreateStore(IReadOnlyList<IConfigurationMigration>? migrations = null) =>
        new(ConfigPath, _time, _logger, migrations);

    internal static AppConfiguration CreateFullConfiguration()
    {
        var accountId = AccountId.New();
        var ruleId = Guid.NewGuid();
        return new AppConfiguration
        {
            General = new GeneralSettings
            {
                Language = "cs",
                Theme = ThemePreference.Dark,
                CompactMode = false,
                StartMinimized = true,
                MinimizeToTray = false,
                CloseToTray = false,
                StartWithOperatingSystem = true,
                NotificationsEnabled = false,
                NotificationPopup = NotificationPopupMode.InWindow,
                NotificationPopupSeconds = 30,
                NotificationPopupRespectsFullScreen = false,
                NotificationPopupRespectsSystemDoNotDisturb = false,
                NotificationPopupSummaryAfterwards = false,
                HideNotificationDetails = true,
                ConfirmOpenLinks = false,
                NotifyOnInitialSync = true,
                DefaultSoundName = "chime",
                DoNotDisturbFrom = new TimeOnly(22, 30),
                DoNotDisturbUntil = new TimeOnly(6, 15, 5),
                MaxConcurrentSyncs = 2,
                CacheRetentionDays = 45,
                MaxDestructiveRuleActionsPerRun = 7,
            },
            Ui = new UiPreferences
            {
                WindowWidth = 1024.5,
                WindowHeight = 768,
                WindowX = -10,
                WindowY = 20,
                WindowMaximized = true,
                NavigationPaneWidth = 200,
                PreviewPaneHeight = 150,
                PreviewPaneVisible = false,
                Columns = [new ColumnLayout("subject", 1, 300, true), new ColumnLayout("size", 2, 80, false)],
                SortColumn = "received",
                SortDescending = false,
            },
            Accounts =
            [
                new AccountSettings
                {
                    Id = accountId,
                    DisplayName = "Work IMAP",
                    Protocol = MailProtocol.Imap,
                    PresetId = "custom",
                    EmailAddress = "user@example.org",
                    UserName = "user",
                    Server = new ServerEndpoint("imap.example.org", 993, TransportSecurity.ImplicitTls),
                    Authentication = new AuthenticationSettings
                    {
                        Kind = AuthenticationKind.Password,
                        PasswordReference = SecretReference.New(),
                    },
                    AccessMode = AccessMode.Manage,
                    IsEnabled = false,
                    MonitoredFolders = ["INBOX", "Lists/Dev"],
                    ExcludedFolders = ["Lists/Old"],
                    View = new AccountViewSettings { GroupByFolder = true },
                    PollInterval = TimeSpan.FromMinutes(7.5),
                    Notifications = new AccountNotificationSettings { Enabled = false, SoundName = "" },
                    Color = "#FF8800",
                    SortOrder = 3,
                    RuleIds = [ruleId],
                },
                new AccountSettings
                {
                    Id = AccountId.New(),
                    DisplayName = "Gmail",
                    Protocol = MailProtocol.GmailApi,
                    EmailAddress = "someone@gmail.com",
                    Authentication = new AuthenticationSettings
                    {
                        Kind = AuthenticationKind.OAuth2,
                        OAuth = new OAuthAccountSettings
                        {
                            RegistrationId = "google",
                            Mode = OAuthConfigurationMode.Advanced,
                            ProviderAccountId = "1234567890",
                        },
                    },
                },
                new AccountSettings
                {
                    Id = AccountId.New(),
                    DisplayName = "POP",
                    Protocol = MailProtocol.Pop3,
                    Server = new ServerEndpoint("pop.example.org", 110, TransportSecurity.StartTlsRequired),
                    Authentication = new AuthenticationSettings { Kind = AuthenticationKind.AppPassword, PasswordReference = SecretReference.New() },
                },
            ],
            Rules =
            [
                new MailRule
                {
                    Id = ruleId,
                    Name = "Spam filter",
                    IsEnabled = true,
                    Mode = RuleExecutionMode.Active,
                    DestructiveActionsAuthorized = true,
                    Order = 5,
                    StopProcessing = true,
                    AccountScope = [accountId],
                    Conditions = new RuleConditionGroup
                    {
                        Mode = RuleGroupMode.Any,
                        Negate = true,
                        Conditions =
                        [
                            new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Regex, Value = "^\\[SPAM\\]", CaseSensitive = true },
                            new RuleCondition { Field = RuleField.Header, Operator = RuleOperator.Contains, Value = "yes", HeaderName = "X-Spam", Negate = true },
                        ],
                        Groups =
                        [
                            new RuleConditionGroup
                            {
                                Conditions = [new RuleCondition { Field = RuleField.SizeBytes, Operator = RuleOperator.GreaterThan, Value = "1000000" }],
                            },
                        ],
                    },
                    Actions =
                    [
                        new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#FF0000" },
                        new RuleAction { Kind = RuleActionKind.MoveToTrash },
                    ],
                },
            ],
            CustomOAuthRegistrations =
            [
                new OAuthProviderRegistration
                {
                    Id = "my-idp",
                    DisplayName = "My IdP",
                    ClientKind = OAuthClientKind.NativeAppPkce,
                    ClientId = "client-123",
                    AccountTypes = OAuthAccountTypes.Personal,
                    AuthorizationEndpoint = new Uri("https://idp.example.org/authorize"),
                    TokenEndpoint = new Uri("https://idp.example.org/token"),
                    RevocationEndpoint = new Uri("https://idp.example.org/revoke"),
                    RedirectUris = [new Uri("http://127.0.0.1")],
                    Resources =
                    [
                        new OAuthResource
                        {
                            Id = "imap",
                            Protocols = [MailProtocol.Imap],
                            AllowedHosts = ["imap.example.org"],
                            Scopes = new OAuthScopeSets(["mail.read"], ["mail.read", "mail.write"]),
                            RequiresBroadScope = true,
                        },
                    ],
                    EmailDomains = ["example.org"],
                },
            ],
        };
    }

    private static string Canonical(AppConfiguration configuration) =>
        Encoding.UTF8.GetString(JsonConfigurationStore.Serialize(configuration));

    [Fact]
    public async Task Load_without_file_returns_defaults_and_creates_nothing()
    {
        using var store = CreateStore();

        var configuration = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AppConfiguration.CurrentSchemaVersion, configuration.SchemaVersion);
        Assert.Empty(configuration.Accounts);
        Assert.False(File.Exists(ConfigPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(ConfigPath)));
    }

    [Fact]
    public async Task Full_configuration_round_trips()
    {
        var original = CreateFullConfiguration();
        using (var store = CreateStore())
        {
            await store.SaveAsync(original, TestContext.Current.CancellationToken);
        }

        using var reloadedStore = CreateStore();
        var loaded = await reloadedStore.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Canonical(original), Canonical(loaded));
        Assert.Equal(original.Accounts[0].Id, loaded.Accounts[0].Id);
        Assert.Equal(original.Accounts[0].Authentication.PasswordReference, loaded.Accounts[0].Authentication.PasswordReference);
        Assert.Equal(TimeSpan.FromMinutes(7.5), loaded.Accounts[0].PollInterval);
        Assert.Equal(new TimeOnly(6, 15, 5), loaded.General.DoNotDisturbUntil);
        Assert.Equal(TransportSecurity.StartTlsRequired, loaded.Accounts[2].Server!.Security);
        Assert.Equal(new Uri("https://idp.example.org/token"), loaded.CustomOAuthRegistrations[0].TokenEndpoint);
        Assert.Equal(["mail.read", "mail.write"], loaded.CustomOAuthRegistrations[0].Resources[0].Scopes.Manage);
        Assert.Equal(original.Rules[0].AccountScope, loaded.Rules[0].AccountScope);

        var text = await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken);
        Assert.Contains("\"schemaVersion\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"ImplicitTls\"", text, StringComparison.Ordinal);
        Assert.Contains("\"Dark\"", text, StringComparison.Ordinal);
        Assert.Contains(original.Accounts[0].Id.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain("isConfigured", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_keeps_previous_file_as_backup_and_leaves_no_temp_file()
    {
        using var store = CreateStore();
        var first = new AppConfiguration { General = new GeneralSettings { Language = "en" } };
        var second = new AppConfiguration { General = new GeneralSettings { Language = "cs" } };

        await store.SaveAsync(first, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(store.BackupPath));
        await store.SaveAsync(second, TestContext.Current.CancellationToken);

        Assert.Equal(Canonical(first), await File.ReadAllTextAsync(store.BackupPath, TestContext.Current.CancellationToken));
        Assert.Equal(Canonical(second), await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(ConfigPath + ".tmp"));
    }

    [Fact]
    public async Task Concurrent_saves_are_serialized_and_leave_a_valid_file()
    {
        using var store = CreateStore();
        var saves = Enumerable.Range(0, 20)
            .Select(i => store.SaveAsync(new AppConfiguration { General = new GeneralSettings { MaxConcurrentSyncs = i + 1 } }, TestContext.Current.CancellationToken));

        await Task.WhenAll(saves);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.InRange(loaded.General.MaxConcurrentSyncs, 1, 20);
        Assert.False(File.Exists(ConfigPath + ".tmp"));
    }

    [Fact]
    public async Task Newer_schema_is_refused_on_load_and_never_overwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        const string newer = """{ "schemaVersion": 99, "futureSection": { "x": 1 } }""";
        await File.WriteAllTextAsync(ConfigPath, newer, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loadError = await Assert.ThrowsAsync<UnsupportedConfigurationVersionException>(() => store.LoadAsync(TestContext.Current.CancellationToken));
        var saveError = await Assert.ThrowsAsync<UnsupportedConfigurationVersionException>(
            () => store.SaveAsync(new AppConfiguration(), TestContext.Current.CancellationToken));

        Assert.Equal(99, loadError.FoundVersion);
        Assert.Equal(99, saveError.FoundVersion);
        Assert.Equal(newer, await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(store.BackupPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!));
    }

    [Fact]
    public async Task Save_without_prior_load_still_refuses_to_overwrite_a_newer_file()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        const string newer = """{ "schemaVersion": 2 }""";
        await File.WriteAllTextAsync(ConfigPath, newer, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        await Assert.ThrowsAsync<UnsupportedConfigurationVersionException>(
            () => store.SaveAsync(new AppConfiguration(), TestContext.Current.CancellationToken));

        Assert.Equal(newer, await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task File_without_schema_version_is_migrated_and_backed_up_on_save()
    {
        var id = AccountId.New();
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        var legacy = $$"""
            {
              "general": "not-an-object",
              "accounts": [ { "id": "{{id}}", "displayName": "Legacy", "protocol": "Pop3",
                "server": { "host": "pop.example.org", "port": 995, "security": "ImplicitTls" } } ]
            }
            """;
        await File.WriteAllTextAsync(ConfigPath, legacy, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        await store.SaveAsync(loaded, TestContext.Current.CancellationToken);

        Assert.Equal(1, loaded.SchemaVersion);
        Assert.Equal(id, Assert.Single(loaded.Accounts).Id);
        Assert.Equal(new GeneralSettings().Theme, loaded.General.Theme);
        Assert.Equal(legacy, await File.ReadAllTextAsync(store.BackupPath, TestContext.Current.CancellationToken));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken))!;
        Assert.Equal(1, saved["schemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void Migration_chain_with_gaps_is_rejected()
    {
        var gap = new IConfigurationMigration[] { new RecordingMigration(0), new RecordingMigration(2) };

        Assert.Throws<ArgumentException>(() => CreateStore(gap));
    }

    [Fact]
    public async Task Custom_migrations_run_in_order()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, """{ "schemaVersion": 0 }""", TestContext.Current.CancellationToken);
        var step = new RecordingMigration(0);
        using var store = CreateStore([step]);

        await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, step.Calls);
    }

    [Fact]
    public async Task Corrupt_file_is_quarantined_and_backup_is_used()
    {
        using var store = CreateStore();
        await store.SaveAsync(new AppConfiguration { General = new GeneralSettings { Language = "en" } }, TestContext.Current.CancellationToken);
        await store.SaveAsync(new AppConfiguration { General = new GeneralSettings { Language = "cs" } }, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(ConfigPath, "{ \"general\": { \"language\": \"hunter2-secret\" ", TestContext.Current.CancellationToken);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal("en", loaded.General.Language);
        Assert.True(File.Exists(ConfigPath), "The backup must be reinstated as the configuration file.");
        var quarantined = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
        Assert.EndsWith("corrupt-20261209T100000000Z", quarantined, StringComparison.Ordinal);
        Assert.True(_logger.HasLevel(LogLevel.Warning));
        Assert.DoesNotContain("hunter2", _logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restored_backup_survives_later_loads_and_saves()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Kept",
            Protocol = MailProtocol.Mock,
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.None },
        };
        using (var writer = CreateStore())
        {
            await writer.SaveAsync(new AppConfiguration { Accounts = [account] }, ct);
            await writer.SaveAsync(new AppConfiguration { Accounts = [account], General = new GeneralSettings { Language = "cs" } }, ct);
        }

        await File.WriteAllTextAsync(ConfigPath, "{ broken", ct);
        using var store = CreateStore();

        var first = await store.LoadAsync(ct);
        var second = await store.LoadAsync(ct);

        // A load-modify-save sequence after the restore (e.g. saving UI preferences on exit).
        await store.SaveAsync(second with { Ui = second.Ui with { WindowWidth = 900 } }, ct);
        var third = await store.LoadAsync(ct);

        Assert.Equal(account.Id, Assert.Single(first.Accounts).Id);
        Assert.Equal(account.Id, Assert.Single(second.Accounts).Id);
        Assert.Equal(account.Id, Assert.Single(third.Accounts).Id);
        Assert.Equal(900, third.Ui.WindowWidth);

        // The backup is never replaced by an account-less configuration.
        var backup = await File.ReadAllTextAsync(store.BackupPath, ct);
        Assert.Contains(account.Id.ToString(), backup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Corrupt_file_without_backup_yields_defaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllBytesAsync(ConfigPath, [0xFF, 0x00, 0x13, 0x37], TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Empty(loaded.Accounts);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "general": { "theme": 2 } }""")]
    [InlineData("""{ "schemaVersion": 1, "accounts": [ { "id": "not-a-guid", "displayName": "x", "protocol": "Imap" } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "accounts": [ { "id": "00000000000000000000000000000000", "displayName": "x", "protocol": "Imap" } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "accounts": [ { "displayName": "x", "protocol": "Imap" } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "accounts": [ { "id": "0123456789abcdef0123456789abcdef", "displayName": "x", "protocol": "Imap", "server": { "host": "h", "port": 143, "security": "None" } } ] }""")]
    [InlineData("""{ "schemaVersion": "one" }""")]
    [InlineData("""[ 1, 2 ]""")]
    [InlineData("""{ "schemaVersion": 1, /* comment */ "general": {} }""")]
    public async Task Invalid_content_is_treated_as_corrupt(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, content, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Empty(loaded.Accounts);
        Assert.Equal(ThemePreference.System, loaded.General.Theme);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task Plaintext_password_in_reference_field_is_discarded_and_never_written_back()
    {
        var id = AccountId.New();
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, $$"""
            { "schemaVersion": 1, "accounts": [ { "id": "{{id}}", "displayName": "x", "protocol": "Imap",
              "authentication": { "kind": "Password", "passwordReference": "hunter2" } } ] }
            """, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        File.Delete(ConfigPath); // so the backup does not retain the plaintext either
        await store.SaveAsync(loaded, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(loaded.Accounts).Authentication.PasswordReference);
        Assert.DoesNotContain("hunter2", await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", _logger.AllText, StringComparison.Ordinal);
        Assert.True(_logger.HasLevel(LogLevel.Warning));
    }

    [Fact]
    public async Task Missing_and_null_properties_get_model_defaults()
    {
        var id = AccountId.New();
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, $$"""
            {
              "schemaVersion": 1,
              "general": { "language": "cs" },
              "ui": null,
              "accounts": [ { "id": "{{id}}", "displayName": "x", "protocol": "Imap", "authentication": null, "monitoredFolders": null } ],
              "rules": [ { "id": "{{Guid.NewGuid()}}", "name": "r", "conditions": { "conditions": [ { "field": "Subject", "operator": "Contains" } ],
                "groups": [ { "conditions": [ { "field": "Subject", "operator": "Equals", "value": null } ] } ] } } ],
              "customOAuthRegistrations": [ { "id": "c", "displayName": "c", "clientKind": "NativeAppPkce",
                "resources": [ { "id": "r", "protocols": [ "Imap" ], "allowedHosts": [ "imap.example.org" ], "scopes": { "readOnly": [ "s" ], "manage": [ "s" ] } } ] } ]
            }
            """, TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        var defaults = new GeneralSettings();
        Assert.Equal("cs", loaded.General.Language);
        Assert.Equal(defaults.CompactMode, loaded.General.CompactMode);
        Assert.Equal(NotificationPopupMode.Desktop, loaded.General.NotificationPopup);
        Assert.Equal(10, loaded.General.NotificationPopupSeconds);
        Assert.True(loaded.General.NotificationPopupRespectsFullScreen);
        Assert.True(loaded.General.NotificationPopupRespectsSystemDoNotDisturb);
        Assert.True(loaded.General.NotificationPopupSummaryAfterwards);
        Assert.True(loaded.General.ConfirmOpenLinks);
        Assert.Equal(defaults.MaxConcurrentSyncs, loaded.General.MaxConcurrentSyncs);
        Assert.Equal(defaults.CacheRetentionDays, loaded.General.CacheRetentionDays);
        Assert.True(loaded.Ui.PreviewPaneVisible);
        Assert.Empty(loaded.Ui.Columns);
        var account = Assert.Single(loaded.Accounts);
        Assert.True(account.IsEnabled);
        Assert.Equal(TimeSpan.FromMinutes(5), account.PollInterval);
        Assert.True(account.Notifications.Enabled);
        Assert.Equal(AuthenticationKind.None, account.Authentication.Kind);
        Assert.Empty(account.MonitoredFolders);
        Assert.Empty(account.RuleIds);
        var rule = Assert.Single(loaded.Rules);
        Assert.True(rule.IsEnabled);
        Assert.Empty(rule.Actions);
        Assert.Equal(string.Empty, Assert.Single(rule.Conditions.Conditions).Value);
        Assert.Equal(string.Empty, Assert.Single(Assert.Single(rule.Conditions.Groups).Conditions).Value);
        var registration = Assert.Single(loaded.CustomOAuthRegistrations);
        Assert.Equal(OAuthAccountTypes.Both, registration.AccountTypes);
        Assert.Empty(registration.RedirectUris);
        Assert.Empty(registration.EmailDomains);
    }

    [Fact]
    public async Task Unknown_properties_are_ignored()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, """{ "schemaVersion": 1, "somethingNew": [1], "general": { "language": "cs", "extra": true } }""",
            TestContext.Current.CancellationToken);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal("cs", loaded.General.Language);
    }

    [Fact]
    public async Task Saved_file_contains_no_secret_values()
    {
        var configuration = CreateFullConfiguration();
        configuration = configuration with
        {
            CustomOAuthRegistrations = [configuration.CustomOAuthRegistrations[0] with { ClientSecret = "GOCSPX-not-really-secret" }],
        };
        using var store = CreateStore();

        await store.SaveAsync(configuration, TestContext.Current.CancellationToken);

        var text = await File.ReadAllTextAsync(ConfigPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("GOCSPX", text, StringComparison.Ordinal);
        AssertNoSecretLookingValues(JsonNode.Parse(text)!, "$");
    }

    [Fact]
    public async Task Export_strips_credential_bindings()
    {
        var configuration = CreateFullConfiguration();
        configuration = configuration with
        {
            CustomOAuthRegistrations = [configuration.CustomOAuthRegistrations[0] with { ClientSecret = "GOCSPX-x" }],
        };
        using var store = CreateStore();
        using var output = new MemoryStream();

        await store.ExportAsync(configuration, output, TestContext.Current.CancellationToken);

        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("secret:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("1234567890", text, StringComparison.Ordinal);
        Assert.DoesNotContain("GOCSPX", text, StringComparison.Ordinal);
        Assert.Contains("Work IMAP", text, StringComparison.Ordinal);
        Assert.Contains("\"registrationId\": \"google\"", text, StringComparison.Ordinal);
        AssertNoSecretLookingValues(JsonNode.Parse(text)!, "$");
        Assert.False(File.Exists(ConfigPath));
    }

    private static void AssertNoSecretLookingValues(JsonNode node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    var lower = name.ToLowerInvariant();
                    var looksSecret = lower.Contains("password", StringComparison.Ordinal)
                        || lower.Contains("token", StringComparison.Ordinal)
                        || lower.Contains("secret", StringComparison.Ordinal);
                    if (looksSecret && value is JsonValue scalar)
                    {
                        // Only opaque secret-store references are allowed (or URLs for token/revocation endpoints).
                        var text = scalar.ToString();
                        var allowed = SecretReference.TryParse(text, out _)
                            || (lower.EndsWith("endpoint", StringComparison.Ordinal) && text.StartsWith("https://", StringComparison.Ordinal));
                        Assert.True(allowed, $"Property {path}.{name} carries a secret-looking value.");
                    }

                    if (value is not null)
                    {
                        AssertNoSecretLookingValues(value, path + "." + name);
                    }
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is { } item)
                    {
                        AssertNoSecretLookingValues(item, $"{path}[{i}]");
                    }
                }

                break;
        }
    }

    private sealed class RecordingMigration(int fromVersion) : IConfigurationMigration
    {
        public int Calls { get; private set; }

        public int FromVersion { get; } = fromVersion;

        public JsonObject Migrate(JsonObject document)
        {
            Calls++;
            return document;
        }
    }
}
