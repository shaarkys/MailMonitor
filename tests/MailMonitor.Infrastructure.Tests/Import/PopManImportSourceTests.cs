using System.Text.Json;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>PopMan account, settings and data-file mapping with synthetic fixtures (popman.md §4–§10, ADR 0012).</summary>
public sealed class PopManImportSourceTests
{
    internal static readonly string PortableFolder = InMemoryImportFileSystem.PathOf("PortablePopMan");
    internal static readonly string IniPath = Path.Combine(PortableFolder, "PopMan.ini");
    internal static readonly string DataFolder = Path.Combine(PortableFolder, "Data");

    /// <summary>Synthetic portable INI (Windows-1252, CRLF): reserved domains only, dummy Pass placeholders.</summary>
    internal static readonly string BasicIni = Fixtures.Crlf($"""
        [Accounts\Acc1]
        Name=Home POP
        Server=pop.example.com
        Port=110
        User=alice@example.com
        Pass={Fixtures.PassCanary}
        Active=1
        UseCustomColor=1
        CustomColor=255
        UseCustomInterval=1
        CustomInterval=15
        RetrieveMode=1
        Lines=50
        TimeOutVal=30

        [Accounts\Acc2]
        Name=Work POP TLS
        Protocol=POP3 TLS
        Server=mail.example.net
        Port=995
        User=bob
        Pass=
        Active=0

        [Accounts\Acc3]
        Name=Office IMAP
        Protocol=IMAP4rev1 (SSL)
        Server=imap.example.org
        Port=993
        User=carol@example.org
        Pass=
        Parameters=Mailbox = "Lists/Important"; UseSearchCmd = "1"; Expunge = "1"; TLS = "0"

        [Settings]
        UpdateInterval=20
        CustomAutoCheck=1
        NewMailTip=1
        DetailedTip=0
        SoundNotify=0
        SuspendAutoCheck=1
        SuspendFrom=79200
        SuspendTo=25200
        Translation=Czech.lng
        KeyboardLight=2
        DUN=0
        LastKW=1
        CurrPd={Fixtures.PassCanary}
        FancyNewKey=1

        [MainWindow]
        XHide=1
        MinHide=0
        Width=800

        """);

    [Fact]
    public async Task Basic_ini_maps_accounts_without_credentials_and_upgrades_plaintext()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, BasicIni, Fixtures.Windows1252);

        // The detected ANSI code page depends on the host locale; pin the fixture's code page explicitly.
        var options = new ImportReadOptions { CodePageOverride = 1252 };
        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), options, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Accounts.Count);
        var pop = result.Accounts.Single(a => a.ItemId == "Acc1");
        Assert.Equal("Home POP", pop.Settings.DisplayName);
        Assert.Equal(MailProtocol.Pop3, pop.Settings.Protocol);
        Assert.Equal(new ServerEndpoint("pop.example.com", 110, TransportSecurity.StartTlsRequired), pop.Settings.Server);
        Assert.True(pop.SecurityUpgraded);
        Assert.Contains(pop.Notices, n => n.Code == ImportNoticeCodes.AccountSecurityUpgraded);
        Assert.Equal(new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls), pop.Alternative!.Server);
        Assert.Equal(AuthenticationKind.Password, pop.Settings.Authentication.Kind);
        Assert.Null(pop.Settings.Authentication.PasswordReference);
        Assert.True(pop.RequiresPassword);
        Assert.True(pop.SourceHadSavedPassword);
        Assert.Equal("alice@example.com", pop.Settings.EmailAddress);
        Assert.Equal("alice@example.com", pop.Settings.UserName);
        Assert.Equal("#FF0000", pop.Settings.Color);
        Assert.Equal(TimeSpan.FromMinutes(15), pop.Settings.PollInterval);
        Assert.Equal(string.Empty, pop.Settings.Notifications.SoundName);
        Assert.Equal(AccessMode.ReadOnly, pop.Settings.AccessMode);
        Assert.Contains(pop.Notices, n => n.Code == ImportNoticeCodes.AccountRetrievalPolicyNotMapped);
        Assert.Contains(pop.Notices, n => n.Code == ImportNoticeCodes.AccountTimeoutNotMapped);

        var tls = result.Accounts.Single(a => a.ItemId == "Acc2");
        Assert.Equal(new ServerEndpoint("mail.example.net", 995, TransportSecurity.ImplicitTls), tls.Settings.Server);
        Assert.False(tls.SecurityUpgraded);
        Assert.False(tls.Settings.IsEnabled);
        Assert.False(tls.SourceHadSavedPassword);
        Assert.Null(tls.Settings.EmailAddress);
        Assert.Equal(TimeSpan.FromMinutes(20), tls.Settings.PollInterval);

        var imap = result.Accounts.Single(a => a.ItemId == "Acc3");
        Assert.Equal(MailProtocol.Imap, imap.Settings.Protocol);
        Assert.Equal(new ServerEndpoint("imap.example.org", 993, TransportSecurity.ImplicitTls), imap.Settings.Server);
        Assert.Equal(["Lists/Important"], imap.Settings.MonitoredFolders);
        Assert.Contains(imap.Notices, n => n.Code == ImportNoticeCodes.AccountExpungeNotImported);
        Assert.Contains(imap.Notices, n => n.Code == ImportNoticeCodes.AccountParameterNotImported && n.Argument == "UseSearchCmd");

        Assert.Equal("windows-1252", result.EncodingName);
        Assert.Single(result.Fingerprints);
        Assert.Equal("PopMan.ini", result.Fingerprints[0].LogicalName);
    }

    [Fact]
    public async Task Global_settings_map_where_equivalents_exist_and_report_the_rest()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, BasicIni, Fixtures.Windows1252);

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);
        var general = result.GeneralSettings!;

        Assert.True(general.NotificationsEnabled);
        Assert.True(general.HideNotificationDetails);
        Assert.Equal(new TimeOnly(22, 0), general.DoNotDisturbFrom);
        Assert.Equal(new TimeOnly(7, 0), general.DoNotDisturbUntil);
        Assert.Equal("cs", general.Language);
        Assert.True(general.CloseToTray);
        Assert.False(general.MinimizeToTray);
        Assert.Contains(general.Notices, n => n.Code == ImportNoticeCodes.SettingNotSupported && n.Argument == "KeyboardLight");
        Assert.Contains(general.Notices, n => n.Code == ImportNoticeCodes.SettingObsolete && n.Argument == "DUN");
        Assert.Contains(general.Notices, n => n.Code == ImportNoticeCodes.SettingStartupPasswordPresent);
        Assert.Contains(general.Notices, n => n.Code == ImportNoticeCodes.SettingLayoutNotImported);
        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.SourceUnknownKey && n.Argument == @"Settings\FancyNewKey");

        var applied = general.ApplyTo(new Core.Configuration.GeneralSettings());
        Assert.Equal(new TimeOnly(22, 0), applied.DoNotDisturbFrom);
        Assert.True(applied.HideNotificationDetails);
    }

    [Fact]
    public async Task Plan_and_logs_never_contain_the_password_placeholder_or_account_data()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, BasicIni, Fixtures.Windows1252);
        var service = harness.Service();

        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, TestContext.Current.CancellationToken);
        var json = JsonSerializer.Serialize(plan);

        Assert.DoesNotContain(Fixtures.PassCanary, json, StringComparison.Ordinal);
        Assert.DoesNotContain(Fixtures.PassCanary, harness.AllLogText, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", harness.AllLogText, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", harness.AllLogText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Protocol_table_maps_plugins_and_rejects_unknown_protocols()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, Fixtures.Crlf("""
            [Accounts\Acc1]
            Name=Apop
            Protocol=POP3 APOP
            Server=pop.example.com
            Port=110
            User=u1
            Pass=
            [Accounts\Acc2]
            Name=Lower
            Protocol=pop3
            Server=pop2.example.com
            Port=110
            User=u2
            Pass=
            [Accounts\Acc3]
            Name=Plugin
            Protocol=Exotic Plugin 2000
            Server=x.example.com
            Port=1
            User=u3
            Pass=
            [Accounts\Acc4]
            Name=Imap plain
            Protocol=imap4rev1
            Server=imap.example.com
            Port=143
            User=u4
            Pass=
            [Accounts\Acc5]
            Name=Pop ssl
            Protocol=POP3 SSL
            Server=pops.example.com
            User=u5
            Pass=
            Port=995
            [Accounts\Acc6]
            Name=Pop on 995
            Server=pop6.example.com
            Port=995
            User=u6
            Pass=

            """));

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        var apop = result.Accounts.Single(a => a.ItemId == "Acc1");
        Assert.Equal(TransportSecurity.StartTlsRequired, apop.Settings.Server!.Security);
        Assert.Contains(apop.Notices, n => n.Code == ImportNoticeCodes.AccountApopNotSupported);

        var lower = result.Accounts.Single(a => a.ItemId == "Acc2");
        Assert.Equal(ImportItemStatus.NeedsReview, lower.Status);
        Assert.Contains(lower.Notices, n => n.Code == ImportNoticeCodes.AccountProtocolCaseMismatch);

        var unsupported = Assert.Single(result.Unsupported, u => u.Reason.Code == ImportNoticeCodes.AccountProtocolUnsupported);
        Assert.Equal("Plugin", unsupported.Name);
        Assert.Equal("Exotic Plugin 2000", unsupported.Reason.Argument);

        var imap = result.Accounts.Single(a => a.ItemId == "Acc4");
        Assert.Equal(new ServerEndpoint("imap.example.com", 143, TransportSecurity.StartTlsRequired), imap.Settings.Server);
        Assert.True(imap.SecurityUpgraded);
        Assert.Equal(993, imap.Alternative!.Server!.Port);

        Assert.Equal(TransportSecurity.ImplicitTls, result.Accounts.Single(a => a.ItemId == "Acc5").Settings.Server!.Security);

        // "POP3" (plaintext in PopMan) configured on 995 can only have worked with TLS.
        var on995 = result.Accounts.Single(a => a.ItemId == "Acc6");
        Assert.Equal(new ServerEndpoint("pop6.example.com", 995, TransportSecurity.ImplicitTls), on995.Settings.Server);
        Assert.True(on995.SecurityUpgraded);
    }

    [Fact]
    public async Task Gmail_and_outlook_accounts_bind_to_application_oauth_registrations()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, Fixtures.Crlf($"""
            [Accounts\Acc1]
            Name=Gmail
            Protocol=POP3 TLS
            Server=pop.gmail.com
            Port=995
            User=someone@gmail.com
            Pass={Fixtures.PassCanary}
            [Accounts\Acc2]
            Name=Outlook
            Server=pop-mail.outlook.com
            Port=110
            User=someone@outlook.com
            Pass=
            [Accounts\Acc3]
            Name=Work 365
            Protocol=IMAP4rev1 (SSL)
            Server=outlook.office365.com
            Port=993
            User=someone@contoso.example
            Pass=

            """));

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        var gmail = result.Accounts.Single(a => a.ItemId == "Acc1");
        Assert.Equal(MailProtocol.GmailApi, gmail.Settings.Protocol);
        Assert.Null(gmail.Settings.Server);
        Assert.Equal("gmail", gmail.Settings.PresetId);
        Assert.Equal(AuthenticationKind.OAuth2, gmail.Settings.Authentication.Kind);
        Assert.Equal("google", gmail.Settings.Authentication.OAuth!.RegistrationId);
        Assert.Equal(OAuthConfigurationMode.Standard, gmail.Settings.Authentication.OAuth.Mode);
        Assert.Null(gmail.Settings.Authentication.OAuth.ProviderAccountId);
        Assert.True(gmail.RequiresSignIn);
        Assert.False(gmail.RequiresPassword);
        Assert.Equal(AuthenticationKind.AppPassword, gmail.Alternative!.Authentication.Kind);
        Assert.Equal(new ServerEndpoint("pop.gmail.com", 995, TransportSecurity.ImplicitTls), gmail.Alternative.Server);
        Assert.Equal(gmail.Settings.Id, gmail.Alternative.Id);

        var outlook = result.Accounts.Single(a => a.ItemId == "Acc2");
        Assert.Equal(MailProtocol.Pop3, outlook.Settings.Protocol);
        Assert.Equal(new ServerEndpoint("outlook.office365.com", 995, TransportSecurity.ImplicitTls), outlook.Settings.Server);
        Assert.Equal("outlook-com", outlook.Settings.PresetId);
        Assert.Equal(AuthenticationKind.OAuth2, outlook.Settings.Authentication.Kind);
        Assert.Equal("microsoft", outlook.Settings.Authentication.OAuth!.RegistrationId);
        Assert.Null(outlook.Settings.Authentication.OAuth.ProviderAccountId);
        Assert.Null(outlook.Settings.Authentication.PasswordReference);
        Assert.Null(outlook.Alternative);
        Assert.True(outlook.RequiresSignIn);

        var work = result.Accounts.Single(a => a.ItemId == "Acc3");
        Assert.Equal("microsoft-365", work.Settings.PresetId);
        Assert.Equal(MailProtocol.Imap, work.Settings.Protocol);
        Assert.Equal(993, work.Settings.Server!.Port);
    }

    [Fact]
    public async Task Missing_oauth_registration_is_reported()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, "[Accounts\\Acc1]\r\nName=G\r\nServer=imap.gmail.com\r\nProtocol=IMAP4rev1 (SSL)\r\nUser=x@gmail.com\r\nPass=\r\nPort=993\r\n");
        var source = new Infrastructure.Import.PopMan.PopManImportSource(
            harness.Files,
            harness.Environment,
            harness.Registry,
            new Infrastructure.Import.ImportAccountBuilder(null, ImportHarness.CreateOAuthRegistry()),
            harness.PopManLogger);

        var result = await source.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        var draft = Assert.Single(result.Accounts);
        Assert.Equal(ImportItemStatus.NeedsReview, draft.Status);
        Assert.Contains(draft.Notices, n => n.Code == ImportNoticeCodes.AccountOAuthRegistrationUnavailable && n.Argument == "google");
    }

    [Fact]
    public async Task Gaps_duplicates_and_missing_keys_are_imported_for_review()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, Fixtures.Crlf("""
            [Accounts\Acc1]
            Name=One
            Server=one.example.com
            Port=110
            User=one
            Pass=
            [Accounts\Acc3]
            Name=Three
            Server=three.example.com
            Port=110
            User=three
            [Accounts\Acc1]
            Name=One duplicate
            Server=dup.example.com
            [Accounts\Bogus]
            Name=Not an account
            [Accounts\Acc4]
            Name=Bad host
            Server=http://bad host/
            Port=110
            User=x
            Pass=
            [Accounts\Acc5]
            Name=Bad port
            Server=five.example.com
            Port=70000
            User=x
            Pass=

            """));

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Equal(["Acc1", "Acc3", "Acc5"], result.Accounts.Select(a => a.ItemId));
        Assert.Equal("One", result.Accounts[0].Settings.DisplayName);
        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.AccountDuplicateInSource && n.Argument == "Acc1");
        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.SourceUnknownSection && n.Argument == @"Accounts\Bogus");

        var three = result.Accounts[1];
        Assert.Equal(ImportItemStatus.NeedsReview, three.Status);
        Assert.Contains(three.Notices, n => n.Code == ImportNoticeCodes.AccountMissingRequiredKey && n.Argument == "Pass");
        Assert.Contains(three.Notices, n => n.Code == ImportNoticeCodes.AccountNumberingGap);
        Assert.Null(three.SourceHadSavedPassword);

        Assert.Contains(result.Unsupported, u => u.Name == "Bad host" && u.Reason.Code == ImportNoticeCodes.AccountHostInvalid);

        var badPort = result.Accounts[2];
        Assert.Equal(110, badPort.Settings.Server!.Port);
        Assert.Contains(badPort.Notices, n => n.Code == ImportNoticeCodes.AccountPortInvalid);
    }

    [Fact]
    public async Task Registry_mode_reads_dwords_and_case_insensitive_names_and_never_uses_password_values()
    {
        var harness = new ImportHarness();
        harness.Registry
            .Set(@"Accounts\Acc1", "name", "Registry POP")
            .Set(@"Accounts\Acc1", "Server", "pop.example.com")
            .Set(@"Accounts\Acc1", "Port", 995u)
            .Set(@"Accounts\Acc1", "Protocol", "POP3 TLS")
            .Set(@"Accounts\Acc1", "User", "reg@example.com")
            .Set(@"Accounts\Acc1", "Pass", Fixtures.PassCanary)
            .Set(@"Accounts\Acc1", "Active", 1u)
            .SetBinary(@"Accounts\Acc1", "Blob")
            .Set("Settings", "UpdateInterval", 7u);
        var dataFolder = Path.Combine(harness.Environment.RoamingAppDataDirectory!, "PopMan");
        harness.Files.AddDirectory(dataFolder);

        var discovery = await harness.PopMan().DiscoverAsync(TestContext.Current.CancellationToken);
        var location = Assert.Single(discovery.Candidates);
        Assert.Equal(ImportLocationKind.PopManRegistry, location.Kind);
        Assert.Equal(dataFolder, location.DataFolder);

        var result = await harness.PopMan().ReadAsync(location, new ImportReadOptions(), TestContext.Current.CancellationToken);

        var account = Assert.Single(result.Accounts);
        Assert.Equal("Registry POP", account.Settings.DisplayName);
        Assert.Equal(new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls), account.Settings.Server);
        Assert.Equal(TimeSpan.FromMinutes(7), account.Settings.PollInterval);
        Assert.True(account.SourceHadSavedPassword);
        Assert.Equal("registry", Assert.Single(result.Fingerprints).LogicalName);
        Assert.DoesNotContain(Fixtures.PassCanary, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Registry_fingerprint_ignores_password_values_but_tracks_other_changes()
    {
        var harness = new ImportHarness();
        harness.Registry.Set(@"Accounts\Acc1", "Name", "A").Set(@"Accounts\Acc1", "Server", "a.example.com").Set(@"Accounts\Acc1", "Pass", "x");
        var location = new ImportSourceLocation { Source = ImportSourceKind.PopMan, Kind = ImportLocationKind.PopManRegistry };
        var first = await harness.PopMan().ReadAsync(location, new ImportReadOptions(), TestContext.Current.CancellationToken);

        harness.Registry.Set(@"Accounts\Acc1", "Pass", "y");
        var second = await harness.PopMan().ReadAsync(location, new ImportReadOptions(), TestContext.Current.CancellationToken);
        harness.Registry.Set(@"Accounts\Acc1", "Server", "b.example.com");
        var third = await harness.PopMan().ReadAsync(location, new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Equal(first.Fingerprints[0], second.Fingerprints[0]);
        Assert.NotEqual(first.Fingerprints[0], third.Fingerprints[0]);
    }

    [Fact]
    public async Task Empty_ini_yields_no_accounts_and_points_to_the_registry()
    {
        var harness = new ImportHarness();
        harness.Files.AddFile(IniPath, []);
        harness.Registry.Set("Settings", "UpdateInterval", 5u);

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Empty(result.Accounts);
        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.SourceEmptyIniUseRegistry && n.Argument == "registry");
    }

    [Fact]
    public async Task Oversized_and_binary_ini_files_are_rejected()
    {
        var harness = new ImportHarness();
        harness.Files.AddFile(IniPath, new byte[(4 * 1024 * 1024) + 1]);
        var tooLarge = await Assert.ThrowsAsync<ImportSourceException>(() =>
            harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken));
        Assert.Equal(ImportNoticeCodes.SourceFileTooLarge, tooLarge.Code);

        harness.Files.AddFile(IniPath, [0x5B, 0x00, 0x41, 0x00, 0xFF, 0xFE]);
        var binary = await Assert.ThrowsAsync<ImportSourceException>(() =>
            harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken));
        Assert.Equal(ImportNoticeCodes.SourceBinaryContent, binary.Code);
    }

    private const string Noise = "[]=\\\r\nAcc1ServerPortName§~\"'#{}->,;: abc";

    [Fact]
    public async Task Random_garbage_never_throws_beyond_import_errors()
    {
        var random = new Random(12345);
        for (var i = 0; i < 50; i++)
        {
            var harness = new ImportHarness();
            var bytes = new byte[random.Next(1, 4000)];
            random.NextBytes(bytes);
            for (var j = 0; j < bytes.Length; j++)
            {
                // Mostly printable noise with structure characters, no NUL.
                bytes[j] = (byte)Noise[bytes[j] % Noise.Length];
            }

            harness.Files.AddFile(IniPath, [.. "[Accounts\\Acc1]\r\n"u8, .. bytes]);
            harness.Files.AddFile(Path.Combine(DataFolder, "Rules.txt"), bytes);
            harness.Files.AddFile(Path.Combine(DataFolder, "BlackList.dat"), bytes);

            var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);
            Assert.NotNull(result);
        }
    }

    [Fact]
    public async Task Only_the_documented_files_are_opened()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, BasicIni, Fixtures.Windows1252);
        harness.Files.AddText(Path.Combine(DataFolder, "Rules.txt"), "Subject contains \"x\" -> NotNew\r\n");
        harness.Files.AddText(Path.Combine(DataFolder, "BlackList.dat"), "spam@example.com\r\n");
        harness.Files.AddText(Path.Combine(DataFolder, "WhiteList.dat"), "example.org\r\n");
        harness.Files.AddText(Path.Combine(DataFolder, "MailCache.dat"), "cache");
        harness.Files.AddText(Path.Combine(DataFolder, "PopManLogFile.log"), "PASS secret");
        harness.Files.AddText(Path.Combine(DataFolder, "RuleLogFile.log"), "log");

        await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManProgramFolder(PortableFolder), new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Equal(
            ["BlackList.dat", "PopMan.ini", "Rules.txt", "WhiteList.dat"],
            harness.Files.OpenedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Traversing_rules_file_name_is_rejected_and_not_opened()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, "[Settings]\r\nRulesFileName=..\\..\\secret.txt\r\n");
        harness.Files.AddText(InMemoryImportFileSystem.PathOf("secret.txt"), "Subject contains \"x\" -> NotNew");
        harness.Files.AddDirectory(DataFolder);

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.SourceRulesFileNameRejected);
        Assert.False(harness.Files.WasOpened("secret.txt"));
        Assert.Empty(result.Rules);
    }

    [Fact]
    public async Task Data_files_become_whitelist_rules_and_blacklist_in_safe_order()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, BasicIni, Fixtures.Windows1252);
        harness.Files.AddText(Path.Combine(DataFolder, "Rules.txt"), "[Name=\"Quiet\"] Subject contains \"newsletter\" -> NotNew\r\n");
        harness.Files.AddText(Path.Combine(DataFolder, "BlackList.dat"), "spam@example.com\r\nexample.net\r\n*@wild.example\r\nnot an entry\r\n\r\n@example.org\r\n");
        harness.Files.AddText(Path.Combine(DataFolder, "WhiteList.dat"), "friend@example.org\r\n");

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        Assert.Equal(["whitelist", "rule@1", "blacklist"], result.Rules.Select(r => r.ItemId));
        Assert.All(result.Rules, r =>
        {
            Assert.Equal(RuleExecutionMode.Simulation, r.Rule.Mode);
            Assert.False(r.Rule.DestructiveActionsAuthorized);
            Assert.NotNull(r.ContentHash);
        });

        var white = result.Rules[0].Rule;
        Assert.Equal(RuleActionKind.Protect, Assert.Single(white.Actions).Kind);

        var black = result.Rules[2];
        Assert.Equal(RuleActionKind.MoveToTrash, Assert.Single(black.Rule.Actions).Kind);
        Assert.Contains(black.Notices, n => n.Code == ImportNoticeCodes.RuleBlackListWasDelete);
        Assert.Equal(RuleGroupMode.Any, black.Rule.Conditions.Mode);
        Assert.Contains(black.Rule.Conditions.Conditions, c => c is { Field: RuleField.SenderAddress, Operator: RuleOperator.Equals, Value: "spam@example.com" });
        Assert.Contains(black.Rule.Conditions.Conditions, c => c is { Field: RuleField.SenderDomain, Operator: RuleOperator.EndsWith, Value: ".example.net" });
        Assert.Contains(black.Rule.Conditions.Conditions, c => c is { Field: RuleField.SenderDomain, Operator: RuleOperator.Equals, Value: "example.org" });
        Assert.Equal(2, result.Unsupported.Count(u => u.Reason.Code == ImportNoticeCodes.RuleListEntryInvalid));
        Assert.Empty(RuleValidator.Validate(result.Rules[1].Rule));
    }

    [Fact]
    public async Task Data_folder_candidate_without_settings_imports_rules_only()
    {
        var harness = new ImportHarness();
        harness.Registry.IsSupported = false;
        var dataFolder = Path.Combine(harness.Environment.RoamingAppDataDirectory!, "PopMan");
        harness.Files.AddText(Path.Combine(dataFolder, "Rules.txt"), "Subject contains \"x\" -> NotNew\r\n");

        var discovery = await harness.PopMan().DiscoverAsync(TestContext.Current.CancellationToken);
        var location = Assert.Single(discovery.Candidates);
        Assert.Equal(ImportLocationKind.PopManDataFolder, location.Kind);

        var result = await harness.PopMan().ReadAsync(location, new ImportReadOptions(), TestContext.Current.CancellationToken);
        Assert.Empty(result.Accounts);
        Assert.Null(result.GeneralSettings);
        Assert.Single(result.Rules);
    }

    [Fact]
    public async Task Discovery_offers_the_portable_folder_from_the_auto_start_entry_and_warns_when_running()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var harness = new ImportHarness();
        harness.Environment.PopManRunning = true;
        harness.Files.AddText(IniPath, BasicIni);
        harness.Registry.AutoStartCommand = Path.Combine(PortableFolder, "PopMan.exe") + " -minimize";

        var discovery = await harness.PopMan().DiscoverAsync(TestContext.Current.CancellationToken);

        var location = Assert.Single(discovery.Candidates);
        Assert.Equal(ImportLocationKind.PopManIniFile, location.Kind);
        Assert.Equal(IniPath, location.Path);
        Assert.Contains(location.Notices, n => n.Code == ImportNoticeCodes.SourceAppMayBeRunning);
        Assert.Empty(harness.Files.OpenedFiles);
    }

    [Fact]
    public async Task Ini_values_double_escaped_by_popman_registry_import_are_flagged_not_repaired()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, "[Accounts\\Acc1]\r\nName=Two§§nLines\r\nServer=pop.example.com\r\nPort=995\r\nProtocol=POP3 TLS\r\nUser=u\r\nPass=\r\n");

        var result = await harness.PopMan().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), new ImportReadOptions(), TestContext.Current.CancellationToken);

        var account = Assert.Single(result.Accounts);
        Assert.Equal("Two§nLines", account.SourceName);
        Assert.Contains(account.Notices, n => n.Code == ImportNoticeCodes.SourcePossiblyDoubleEscaped && n.Argument == "Name");
    }
}
