using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Substitutes for everything the account wizard talks to.</summary>
internal sealed class WizardFixture
{
    public const string Password = "s3cret pässword";

    public WizardFixture()
    {
        Accounts.AddAsync(Arg.Any<AccountSettings>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.Arg<AccountSettings>() with { Id = AccountId.New() }));
        Accounts.SetPasswordAsync(Arg.Any<AccountId>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                StoredPassword = Encoding.UTF8.GetString(call.Arg<ReadOnlyMemory<byte>>().Span);
                return Task.FromResult(new AccountSettings
                {
                    Id = call.Arg<AccountId>(),
                    DisplayName = "Stored",
                    Protocol = MailProtocol.Imap,
                    Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
                });
            });
        SecretStore.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        Tester.TestAsync(Arg.Any<AccountSettings>(), Arg.Any<ReadOnlyMemory<byte>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                TestedPassword = call.ArgAt<ReadOnlyMemory<byte>?>(1) is { } bytes ? Encoding.UTF8.GetString(bytes.Span) : null;
                TestedAccount = call.Arg<AccountSettings>();
                return Task.FromResult(Outcome);
            });
        Presets.Find(Arg.Any<string>()).Returns(call => call.Arg<string>() == "example"
            ? new ProviderPreset
            {
                Id = "example",
                DisplayName = "Example Mail",
                Domains = ["example.com"],
                IncomingServers = [],
                VerifiedOn = new DateOnly(2026, 11, 1),
                SourceUrls = ["https://example.com/help"],
            }
            : null);
        OAuth.Find(Arg.Any<string>()).Returns(call => call.Arg<string>() switch
        {
            "microsoft" => new OAuthProviderRegistration { Id = "microsoft", DisplayName = "Microsoft", ClientKind = OAuthClientKind.NativeAppPkce, Resources = [] },
            "google" => new OAuthProviderRegistration { Id = "google", DisplayName = "Google", ClientKind = OAuthClientKind.NativeAppPkce, Resources = [] },
            _ => null,
        });
    }

    public IAccountService Accounts { get; } = Substitute.For<IAccountService>();

    public IAccountDiscoveryService Discovery { get; } = Substitute.For<IAccountDiscoveryService>();

    public IProviderPresetCatalog Presets { get; } = Substitute.For<IProviderPresetCatalog>();

    public IOAuthProviderRegistry OAuth { get; } = Substitute.For<IOAuthProviderRegistry>();

    public IConnectionTester Tester { get; } = Substitute.For<IConnectionTester>();

    public ISecretStore SecretStore { get; } = Substitute.For<ISecretStore>();

    public IExternalLauncher Launcher { get; } = Substitute.For<IExternalLauncher>();

    public IDialogService Dialogs { get; } = Substitute.For<IDialogService>();

    public ConnectionTestOutcome Outcome { get; set; } = new(
        true,
        ProviderCapabilities.Folders | ProviderCapabilities.MoveToTrash | ProviderCapabilities.MoveToFolder | ProviderCapabilities.PermanentDelete,
        null,
        null,
        [
            new MailFolder("Archive", "Archive", FolderRole.Archive, FolderKind.Folder),
            new MailFolder("INBOX", "INBOX", FolderRole.Inbox, FolderKind.Folder),
        ]);

    public string? TestedPassword { get; private set; }

    public AccountSettings? TestedAccount { get; private set; }

    public string? StoredPassword { get; private set; }

    public AccountWizardViewModel Create() => new(
        Accounts, Discovery, Presets, OAuth, Tester, SecretStore, Launcher, Dialogs, NullLogger<AccountWizardViewModel>.Instance);

    public static DiscoveredConfiguration Imap(
        string host = "imap.example.com",
        DiscoverySource source = DiscoverySource.BuiltInPreset,
        bool recommended = false,
        bool verified = true,
        params AuthenticationKind[] authentication) => new()
    {
        Source = source,
        Protocol = MailProtocol.Imap,
        Server = new ServerEndpoint(host, 993, TransportSecurity.ImplicitTls),
        SupportedAuthentication = authentication.Length > 0 ? authentication : [AuthenticationKind.Password],
        Recommended = recommended,
        IsVerified = verified,
    };

    public static AccountDiscoveryResult Result(params DiscoveredConfiguration[] candidates) => new()
    {
        EmailAddress = "user@example.com",
        Domain = "example.com",
        Candidates = candidates,
        Steps = [new DiscoveryStep(DiscoverySource.BuiltInPreset, "example.com", DiscoveryStepOutcome.Found, null, candidates.Length)],
    };

    /// <summary>Fills a valid manual IMAP configuration on the settings page.</summary>
    public static void FillManual(AccountWizardViewModel vm)
    {
        vm.EmailAddress = "user@example.com";
        vm.ConfigureManuallyCommand.Execute(null);
        vm.Host = "imap.example.com";
        vm.UserName = "user@example.com";
        vm.Password = Password;
    }
}

public sealed class AccountWizardViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Discovery_runs_without_the_third_party_database_unless_the_user_opts_in()
    {
        var fixture = new WizardFixture();
        fixture.Discovery.DiscoverAsync(default!, default!, Ct).ReturnsForAnyArgs(WizardFixture.Result(WizardFixture.Imap(recommended: true)));
        using var vm = fixture.Create();
        vm.EmailAddress = "  User@Example.com ";

        await vm.NextCommand.ExecuteAsync(null);

        await fixture.Discovery.Received(1).DiscoverAsync(
            "User@example.com",
            Arg.Is<AccountDiscoveryOptions>(o => !o.AllowIspdbLookup && !o.SendEmailAddressToAutoconfig),
            Arg.Any<CancellationToken>());
        Assert.Equal(WizardPage.Results, vm.Page);

        vm.BackCommand.Execute(null);
        vm.AllowIspdb = true;
        await vm.NextCommand.ExecuteAsync(null);
        await fixture.Discovery.Received(1).DiscoverAsync(Arg.Any<string>(), Arg.Is<AccountDiscoveryOptions>(o => o.AllowIspdbLookup), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_invalid_address_is_rejected_before_anything_is_contacted()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        vm.EmailAddress = "not an address";

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Address, vm.Page);
        Assert.Equal(Strings.Wizard_Error_InvalidAddress, vm.ErrorText);
        await fixture.Discovery.DidNotReceiveWithAnyArgs().DiscoverAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_failing_discovery_keeps_the_address_page_and_offers_manual_setup()
    {
        var fixture = new WizardFixture();
        fixture.Discovery.DiscoverAsync(default!, default!, Ct).ThrowsAsyncForAnyArgs(new HttpRequestException("dns"));
        using var vm = fixture.Create();
        vm.EmailAddress = "user@example.com";

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Address, vm.Page);
        Assert.Equal(Strings.Wizard_DiscoveryFailed, vm.ErrorText);
        Assert.False(vm.IsBusy);
        Assert.True(vm.ConfigureManuallyCommand.CanExecute(null));
    }

    [Fact]
    public void Discovery_results_map_to_candidates_recognized_provider_and_localized_notes()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        var preset = WizardFixture.Imap(recommended: true) with
        {
            PresetId = "example",
            HelpUrl = "https://example.com/help",
            Notes = [DiscoveryNoteKeys.StartTlsOnly, "Discovery_Note_DoesNotExist"],
        };
        var pop = WizardFixture.Imap("pop.example.com") with { Protocol = MailProtocol.Pop3, PresetId = "example", Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls) };
        var guess = WizardFixture.Imap("mail.example.com", DiscoverySource.Guess, verified: false);

        vm.ShowDiscoveryResult(WizardFixture.Result(pop, preset, guess) with { RecognizedProviderId = "example" });

        Assert.Equal(3, vm.Candidates.Count);
        Assert.Same(vm.Candidates[1], vm.SelectedCandidate);
        Assert.True(vm.SelectedCandidate!.IsRecommended);
        Assert.Equal("imap.example.com:993", vm.SelectedCandidate.EndpointText);
        Assert.Equal("Example Mail", vm.RecognizedProviderName);
        Assert.True(vm.Candidates[2].IsGuess);
        Assert.False(vm.Candidates[1].IsGuess);
        Assert.Contains(Strings.Wizard_Unverified, vm.Candidates[2].AutomationName, StringComparison.Ordinal);
        Assert.Equal([Strings.Discovery_Note_StartTlsOnly], vm.Notes);
        Assert.Single(vm.DiscoveryLog);
        Assert.True(vm.HasHelpLink);
        Assert.False(vm.HasOAuthOption);
    }

    [Fact]
    public void Microsoft_without_a_sign_in_service_is_offered_only_as_disabled_oauth_sign_in()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        var oauthOnly = WizardFixture.Imap("outlook.office365.com", recommended: true, authentication: AuthenticationKind.OAuth2) with { OAuthRegistrationId = "microsoft" };

        vm.ShowDiscoveryResult(WizardFixture.Result(oauthOnly) with { OAuthRegistrationId = "microsoft" });

        Assert.True(vm.HasOAuthOption);
        Assert.Contains("Microsoft", vm.OAuthButtonText, StringComparison.Ordinal);
        Assert.Equal(Strings.Wizard_OAuth_Unavailable, vm.OAuthExplanation);
        Assert.False(vm.CanStartOAuth);
        Assert.True(vm.HasNoUsableCandidate);
        Assert.Null(vm.SelectedCandidate);
        Assert.Equal(Strings.Wizard_Candidate_OAuthOnly, vm.Candidates.Single().UnusableReason);
        Assert.False(vm.NextCommand.CanExecute(null) && vm.Page == WizardPage.Results);
        Assert.True(vm.ConfigureManuallyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Google_offers_imap_with_an_app_password_next_to_the_disabled_oauth_option()
    {
        var fixture = new WizardFixture();
        var appPassword = WizardFixture.Imap("imap.gmail.com", recommended: true, authentication: [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword]) with
        {
            RequiresAppPassword = true,
            HelpUrl = "https://support.google.com/accounts/answer/185833",
            UserName = "user@gmail.com",
        };
        fixture.Discovery.DiscoverAsync(default!, default!, Ct).ReturnsForAnyArgs(WizardFixture.Result(appPassword) with { OAuthRegistrationId = "google" });
        using var vm = fixture.Create();
        vm.EmailAddress = "user@gmail.com";

        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Wizard_OAuth_Unavailable, vm.OAuthExplanation);
        Assert.False(vm.CanStartOAuth);
        Assert.True(vm.SelectedCandidate!.IsUsable);

        // The recommendation names only the method usable now, not the disabled OAuth sign-in.
        Assert.Equal(MailMonitor.Desktop.Localization.UiCulture.Format(Strings.Wizard_RecommendedMethod_AppPassword, Strings.Protocol_Imap), vm.RecognizedMethodText);
        Assert.DoesNotContain(Strings.AuthKind_OAuth2, vm.RecognizedMethodText, StringComparison.Ordinal);
        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Settings, vm.Page);
        Assert.Equal("imap.gmail.com", vm.Host);
        Assert.Equal(993m, vm.Port);
        Assert.Equal(AuthenticationKind.AppPassword, vm.SelectedAuthentication.Value);
        Assert.Equal(Strings.Wizard_AppPassword, vm.PasswordLabel);
        Assert.Equal("user@gmail.com", vm.UserName);
    }

    [Fact]
    public async Task The_help_link_opens_only_after_confirmation_and_only_over_https()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(WizardFixture.Result(WizardFixture.Imap(recommended: true) with { HelpUrl = "https://example.com/app-passwords" }));
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);

        await vm.OpenHelpCommand.ExecuteAsync(null);
        await fixture.Launcher.DidNotReceiveWithAnyArgs().OpenUrlAsync(default!, Ct);
        await fixture.Dialogs.Received(1).ConfirmAsync(
            Arg.Any<string>(), Arg.Is<string>(m => m.Contains("https://example.com/app-passwords", StringComparison.Ordinal)), Arg.Any<string>(), false);

        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        fixture.Launcher.OpenUrlAsync(default!, Ct).ReturnsForAnyArgs(true);
        await vm.OpenHelpCommand.ExecuteAsync(null);
        await fixture.Launcher.Received(1).OpenUrlAsync(new Uri("https://example.com/app-passwords"), Arg.Any<CancellationToken>());

        fixture.Launcher.ClearReceivedCalls();
        vm.ShowDiscoveryResult(WizardFixture.Result(WizardFixture.Imap(recommended: true) with { HelpUrl = "http://example.com/plain" }));
        await vm.OpenHelpCommand.ExecuteAsync(null);
        await fixture.Launcher.DidNotReceiveWithAnyArgs().OpenUrlAsync(default!, Ct);
    }

    [Fact]
    public async Task Switching_the_protocol_uses_the_discovered_server_for_that_protocol()
    {
        var fixture = new WizardFixture();
        var pop = WizardFixture.Imap("pop.example.com") with
        {
            Protocol = MailProtocol.Pop3,
            Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls),
        };
        fixture.Discovery.DiscoverAsync(default!, default!, Ct).ReturnsForAnyArgs(WizardFixture.Result(WizardFixture.Imap(recommended: true), pop));
        using var vm = fixture.Create();
        vm.EmailAddress = "user@example.com";
        await vm.NextCommand.ExecuteAsync(null);
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal("imap.example.com", vm.Host);

        vm.SelectedProtocol = vm.ProtocolOptions.First(o => o.Value == MailProtocol.Pop3);

        Assert.Equal("pop.example.com", vm.Host);
        Assert.Equal(995m, vm.Port);
        Assert.False(vm.HasHostProtocolHint);

        vm.SelectedProtocol = vm.ProtocolOptions.First(o => o.Value == MailProtocol.Imap);
        Assert.Equal("imap.example.com", vm.Host);
        Assert.Equal(993m, vm.Port);
    }

    [Fact]
    public void Switching_the_protocol_keeps_a_typed_server_but_warns_when_its_name_does_not_fit()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        Assert.False(vm.HasHostProtocolHint);

        vm.SelectedProtocol = vm.ProtocolOptions.First(o => o.Value == MailProtocol.Pop3);

        Assert.Equal("imap.example.com", vm.Host);
        Assert.Equal(995m, vm.Port);
        Assert.Equal(Strings.Wizard_Hint_HostLooksImap, vm.HostProtocolHint);

        vm.Host = "mail.example.com";
        Assert.False(vm.HasHostProtocolHint);
    }

    [Fact]
    public void Manual_settings_refuse_a_password_for_a_microsoft_host()
    {
        var fixture = new WizardFixture();
        fixture.Presets.Presets.Returns(
        [
            new ProviderPreset
            {
                Id = "microsoft-365",
                IsVerified = true,
                DisplayName = "Microsoft 365",
                Domains = [],
                IncomingServers =
                [
                    new PresetIncomingServer
                    {
                        Protocol = MailProtocol.Imap,
                        Endpoint = new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls),
                        Authentication = [AuthenticationKind.OAuth2],
                        UserNameTemplate = "%EMAILADDRESS%",
                    },
                ],
                VerifiedOn = new DateOnly(2026, 11, 1),
                SourceUrls = ["https://example.com/help"],
            },
        ]);
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);

        vm.Host = "Outlook.Office365.com.";
        Assert.Equal(Strings.Wizard_Error_OAuthOnlyHost, vm.ValidateSettings());

        vm.Host = "imap.example.com";
        Assert.Null(vm.ValidateSettings());
    }

    [Fact]
    public void Manual_settings_are_validated_before_any_connection()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        Assert.Null(vm.ValidateSettings());

        vm.Host = " ";
        Assert.NotNull(vm.ValidateSettings());
        vm.Host = "bad host name";
        Assert.Equal(Strings.Wizard_Error_InvalidHost, vm.ValidateSettings());
        vm.Host = "imap.example.com";

        vm.Port = 0;
        Assert.NotNull(vm.ValidateSettings());
        vm.Port = 70000;
        Assert.NotNull(vm.ValidateSettings());
        vm.Port = 993;

        vm.UserName = "";
        Assert.Equal(Strings.Wizard_Error_UserNameRequired, vm.ValidateSettings());
        vm.UserName = "user@example.com";

        vm.Password = "";
        Assert.Equal(Strings.Wizard_Error_PasswordRequired, vm.ValidateSettings());
        vm.Password = new string('x', AccountWizardViewModel.MaxPasswordLength + 1);
        Assert.Equal(Strings.Wizard_Error_PasswordTooLong, vm.ValidateSettings());
        vm.Password = WizardFixture.Password;

        vm.PollIntervalMinutes = 0;
        Assert.NotNull(vm.ValidateSettings());
        vm.PollIntervalMinutes = 10;
        Assert.Null(vm.ValidateSettings());
    }

    [Theory]
    [InlineData("IMAP.Example.COM", "imap.example.com")]
    [InlineData("pošta.example.cz", "xn--pota-h6a.example.cz")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("mailserver", "mailserver")]
    [InlineData("imap.example.com:993", null)]
    [InlineData("imaps://imap.example.com", null)]
    [InlineData("imap.example.com/path", null)]
    [InlineData("-bad", null)]
    [InlineData("12345", null)]
    [InlineData("::1", null)]
    [InlineData("", null)]
    public void Manual_host_names_are_normalized_or_rejected(string input, string? expected) =>
        Assert.Equal(expected, AccountWizardViewModel.NormalizeHost(input));

    [Fact]
    public async Task An_invalid_settings_page_stays_open_and_does_not_connect()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        vm.Password = "";

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Settings, vm.Page);
        Assert.Equal(Strings.Wizard_Error_PasswordRequired, vm.ErrorText);
        await fixture.Tester.DidNotReceiveWithAnyArgs().TestAsync(default!, default, default, Ct);
    }

    [Fact]
    public void Only_tls_security_options_exist_and_the_port_follows_protocol_and_security()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();

        Assert.Equal([TransportSecurity.ImplicitTls, TransportSecurity.StartTlsRequired], vm.SecurityOptions.Select(o => o.Value));
        Assert.Equal(AccessMode.ReadOnly, vm.SelectedAccessMode.Value);
        Assert.Equal(993m, vm.Port);
        vm.SelectedSecurity = vm.SecurityOptions[1];
        Assert.Equal(143m, vm.Port);
        vm.SelectedProtocol = vm.ProtocolOptions.Single(o => o.Value == MailProtocol.Pop3);
        Assert.Equal(110m, vm.Port);
        vm.Port = 2110;
        vm.SelectedSecurity = vm.SecurityOptions[0];
        Assert.Equal(2110m, vm.Port);
    }

    [Fact]
    public void The_pop3_warning_is_shown_on_the_settings_page_for_pop3_only()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        Assert.False(vm.ShowPop3Warning);

        vm.SelectedProtocol = vm.ProtocolOptions.Single(o => o.Value == MailProtocol.Pop3);

        Assert.True(vm.ShowPop3Warning);
        Assert.Contains("5", vm.StepText, StringComparison.Ordinal);
        vm.BackCommand.Execute(null);
        Assert.False(vm.ShowPop3Warning);
    }

    [Fact]
    public async Task Nothing_is_persisted_before_finish_and_finish_saves_account_then_password_then_enables()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        var closed = new List<bool>();
        vm.CloseRequested += (_, saved) => closed.Add(saved);
        WizardFixture.FillManual(vm);

        await vm.NextCommand.ExecuteAsync(null); // settings -> test
        Assert.Equal(WizardPage.Test, vm.Page);
        Assert.True(vm.TestSucceeded);
        Assert.Equal(WizardFixture.Password, fixture.TestedPassword);
        Assert.Null(fixture.TestedAccount!.Authentication.PasswordReference);
        Assert.NotEmpty(vm.CapabilityItems);

        await vm.NextCommand.ExecuteAsync(null); // test -> folders
        Assert.Equal(WizardPage.Folders, vm.Page);
        Assert.Equal("INBOX", vm.Folders[0].Id);
        Assert.True(vm.Folders[0].IsSelected);
        Assert.False(vm.Folders[1].IsSelected);
        vm.Folders[1].IsSelected = true;

        await vm.NextCommand.ExecuteAsync(null); // folders -> finish
        Assert.Equal(WizardPage.Finish, vm.Page);
        Assert.Equal("user@example.com", vm.AccountName);

        // Up to here nothing was stored anywhere.
        await fixture.Accounts.DidNotReceiveWithAnyArgs().AddAsync(default!, Ct);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        await fixture.SecretStore.DidNotReceiveWithAnyArgs().CreateAsync(default, Ct);

        vm.AccountName = "Personal";
        await vm.NextCommand.ExecuteAsync(null);

        Received.InOrder(() =>
        {
            fixture.Accounts.AddAsync(
                Arg.Is<AccountSettings>(a => !a.IsEnabled && a.DisplayName == "Personal" && a.Protocol == MailProtocol.Imap
                    && a.AccessMode == AccessMode.ReadOnly && a.MonitoredFolders.SequenceEqual(new[] { "INBOX", "Archive" })
                    && a.Authentication.PasswordReference == null),
                Arg.Any<CancellationToken>());
            fixture.Accounts.SetPasswordAsync(Arg.Any<AccountId>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
            fixture.Accounts.SetEnabledAsync(Arg.Any<AccountId>(), true, Arg.Any<CancellationToken>());
        });
        Assert.Equal(WizardFixture.Password, fixture.StoredPassword);
        Assert.NotNull(vm.SavedAccount);
        Assert.Equal([true], closed);
        Assert.Equal(string.Empty, vm.Password);
    }

    [Fact]
    public async Task A_failing_password_store_rolls_the_account_back()
    {
        var fixture = new WizardFixture();
        fixture.Accounts.SetPasswordAsync(default, default, Ct).ThrowsAsyncForAnyArgs(new SecretStoreException("backend gone"));
        using var vm = await AtFinishAsync(fixture);
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        await vm.FinishCommand.ExecuteAsync(null);

        await fixture.Accounts.Received(1).RemoveAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>());
        await fixture.Accounts.DidNotReceiveWithAnyArgs().SetEnabledAsync(default, default, Ct);
        Assert.Equal(Strings.Wizard_SecretStoreUnavailable, vm.ErrorText);
        Assert.Null(vm.SavedAccount);
        Assert.False(closed);
        Assert.DoesNotContain("backend gone", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_rollback_is_reported()
    {
        var fixture = new WizardFixture();
        fixture.Accounts.SetPasswordAsync(default, default, Ct).ThrowsAsyncForAnyArgs(new InvalidOperationException("x"));
        fixture.Accounts.RemoveAsync(default, Ct).ThrowsAsyncForAnyArgs(new IOException("disk"));
        using var vm = await AtFinishAsync(fixture);

        await vm.FinishCommand.ExecuteAsync(null);

        Assert.Contains(Strings.Wizard_RollbackFailed, vm.ErrorText, StringComparison.Ordinal);
        Assert.Null(vm.SavedAccount);
    }

    [Theory]
    [InlineData(SecretStoreAvailability.Unavailable)]
    [InlineData(SecretStoreAvailability.Locked)]
    public async Task Without_a_usable_secret_store_nothing_is_saved(SecretStoreAvailability availability)
    {
        var fixture = new WizardFixture();
        fixture.SecretStore.GetStatusAsync(Ct).ReturnsForAnyArgs(Task.FromResult(new SecretStoreStatus(availability, "os", null)));
        using var vm = await AtFinishAsync(fixture);

        await vm.FinishCommand.ExecuteAsync(null);

        await fixture.Accounts.DidNotReceiveWithAnyArgs().AddAsync(default!, Ct);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        Assert.Equal(availability == SecretStoreAvailability.Locked ? Strings.Wizard_SecretStoreLocked : Strings.Wizard_SecretStoreUnavailable, vm.ErrorText);
        Assert.Null(vm.SavedAccount);
        Assert.Equal(WizardPage.Finish, vm.Page);
    }

    [Fact]
    public async Task Changing_the_server_after_the_test_requires_a_new_test()
    {
        var fixture = new WizardFixture();
        using var vm = await AtFinishAsync(fixture);
        vm.Host = "other.example.com";

        await vm.FinishCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Wizard_Error_TestAgain, vm.ErrorText);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().AddAsync(default!, Ct);
    }

    [Fact]
    public async Task A_tls_failure_shows_the_certificate_and_cannot_be_overridden()
    {
        var fixture = new WizardFixture
        {
            Outcome = ConnectionTestOutcome.Failed(ProviderErrorCategory.TlsFailure, TlsSample),
        };
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Test, vm.Page);
        Assert.True(vm.TestFailed);
        Assert.NotNull(vm.Certificate);
        Assert.Equal("CN=mail.example.com", vm.Certificate!.Subject);
        Assert.Equal("CN=Evil CA", vm.Certificate.Issuer);
        Assert.StartsWith("AB:CD", vm.Certificate.Fingerprint, StringComparison.Ordinal);
        Assert.Equal(Strings.Wizard_Hint_Tls, vm.TestHint);
        Assert.False(vm.NextCommand.CanExecute(null));
        Assert.True(vm.RetryTestCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_authentication_failure_suggests_an_app_password_with_the_providers_help()
    {
        var fixture = new WizardFixture
        {
            Outcome = ConnectionTestOutcome.Failed(ProviderErrorCategory.AuthenticationFailed, "NO [AUTHENTICATIONFAILED]"),
        };
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(WizardFixture.Result(WizardFixture.Imap(recommended: true) with { HelpUrl = "https://example.com/app" }));
        WizardFixture.FillManual(vm);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.True(vm.TestFailed);
        Assert.True(vm.ShowAppPasswordHelp);
        Assert.Equal(Strings.Wizard_Hint_AuthWithHelp, vm.TestHint);
        Assert.Null(vm.Certificate);
    }

    [Fact]
    public async Task A_policy_block_explains_the_provider_setting()
    {
        var fixture = new WizardFixture
        {
            Outcome = ConnectionTestOutcome.Failed(ProviderErrorCategory.PolicyBlocked, "[ALERT] IMAP is disabled"),
        };
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Wizard_Hint_Policy, vm.TestHint);
        Assert.Contains("IMAP is disabled", vm.TestDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pop3_skips_the_folder_page_and_saves_without_folders()
    {
        var fixture = new WizardFixture
        {
            Outcome = new ConnectionTestOutcome(true, ProviderCapabilities.PermanentDelete | ProviderCapabilities.HeadersOnlyRetrieval | ProviderCapabilities.RawMime, null, null, []),
        };
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        vm.SelectedProtocol = vm.ProtocolOptions.Single(o => o.Value == MailProtocol.Pop3);

        await vm.NextCommand.ExecuteAsync(null);
        await fixture.Tester.Received(1).TestAsync(Arg.Is<AccountSettings>(a => a.Protocol == MailProtocol.Pop3 && a.Server!.Port == 995), Arg.Any<ReadOnlyMemory<byte>?>(), false, Arg.Any<CancellationToken>());
        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.Finish, vm.Page);
        Assert.True(vm.ShowPop3Warning);
        Assert.Contains(vm.CapabilityItems, i => i.Text == Strings.Capability_Pop3Limits);
        await vm.NextCommand.ExecuteAsync(null);
        await fixture.Accounts.Received(1).AddAsync(Arg.Is<AccountSettings>(a => a.Protocol == MailProtocol.Pop3 && a.MonitoredFolders.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Capability_summary_names_missing_imap_extensions_as_limitations()
    {
        var items = CapabilityItem.Describe(MailProtocol.Imap, ProviderCapabilities.Folders);

        Assert.Contains(items, i => i.Text == Strings.Capability_NoIdle && !i.IsSupported);
        Assert.Contains(items, i => i.Text == Strings.Capability_NoMove && i.IsLimitation);
        Assert.Contains(items, i => i.Text == Strings.Capability_NoUidPlus);
        Assert.Contains(items, i => i.Text == Strings.Capability_NoCondStore);

        var full = CapabilityItem.Describe(
            MailProtocol.Imap,
            ProviderCapabilities.PushNotifications | ProviderCapabilities.MoveToTrash | ProviderCapabilities.PermanentDelete | ProviderCapabilities.IncrementalSync | ProviderCapabilities.ReportsDeletions);
        Assert.All(full, i => Assert.True(i.IsSupported));
        Assert.Contains(full, i => i.Text == Strings.Capability_QResync);
    }

    [Fact]
    public async Task Cancel_closes_without_saving_and_clears_the_password()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        bool? result = null;
        vm.CloseRequested += (_, saved) => result = saved;

        vm.CancelCommand.Execute(null);

        Assert.False(result);
        Assert.Equal(string.Empty, vm.Password);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().AddAsync(default!, Ct);
    }

    internal const string TlsSample =
        "The server certificate was rejected (RemoteCertificateChainErrors: UntrustedRoot). SHA-256: AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89; " +
        "Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z; Issuer: CN=Evil CA; Subject: CN=mail.example.com";

    private static async Task<AccountWizardViewModel> AtFinishAsync(WizardFixture fixture)
    {
        var vm = fixture.Create();
        WizardFixture.FillManual(vm);
        await vm.NextCommand.ExecuteAsync(null); // test
        await vm.NextCommand.ExecuteAsync(null); // folders
        await vm.NextCommand.ExecuteAsync(null); // finish
        Assert.Equal(WizardPage.Finish, vm.Page);
        return vm;
    }
}
