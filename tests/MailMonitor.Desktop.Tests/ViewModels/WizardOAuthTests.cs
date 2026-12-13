using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The account wizard's OAuth route with a substituted sign-in service (no identity server is contacted).</summary>
public sealed class WizardOAuthTests
{
    private const string Sub = "provider-account-1";

    private static readonly OAuthResource ImapResource = new()
    {
        Id = "outlook-imap",
        Protocols = [MailProtocol.Imap],
        AllowedHosts = ["outlook.office365.com"],
        Scopes = new OAuthScopeSets(["https://outlook.office.com/IMAP.AccessAsUser.All"], ["https://outlook.office.com/IMAP.AccessAsUser.All"]),
    };

    private static readonly OAuthResource PopResource = ImapResource with
    {
        Id = "outlook-pop",
        Protocols = [MailProtocol.Pop3],
        Scopes = new OAuthScopeSets(["https://outlook.office.com/POP.AccessAsUser.All"], ["https://outlook.office.com/POP.AccessAsUser.All"]),
    };

    private static readonly OAuthResource GmailResource = new()
    {
        Id = "gmail-imap-pop",
        Protocols = [MailProtocol.Imap, MailProtocol.Pop3],
        AllowedHosts = ["imap.gmail.com", "pop.gmail.com"],
        Scopes = new OAuthScopeSets(["https://mail.google.com/"], ["https://mail.google.com/"]),
        RequiresBroadScope = true,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OAuthProviderRegistration Microsoft(string? clientId) => new()
    {
        Id = "microsoft",
        DisplayName = "Microsoft",
        ClientKind = OAuthClientKind.Msal,
        ClientId = clientId,
        Authority = "https://login.microsoftonline.com/common",
        Resources = [ImapResource, PopResource],
        IsBuiltIn = true,
    };

    private static OAuthProviderRegistration Google(string id) => new()
    {
        Id = id,
        DisplayName = "My Google",
        ClientKind = OAuthClientKind.NativeAppPkce,
        ClientId = "1234.apps.googleusercontent.com",
        AuthorizationEndpoint = new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
        TokenEndpoint = new Uri("https://oauth2.googleapis.com/token"),
        Resources = [GmailResource],
    };

    private static OAuthChoice MicrosoftChoice(MailProtocol protocol, bool canSignIn = true) => new(
        Microsoft(canSignIn ? "00000000-0000-0000-0000-000000000001" : null),
        OAuthRegistrationOrigin.BuiltIn,
        OAuthConfigurationMode.Standard,
        OAuthProviderFamily.Microsoft,
        protocol,
        protocol == MailProtocol.Pop3 ? PopResource : ImapResource,
        canSignIn,
        RequiresBroadScope: false,
        AuthorizationHost: "login.microsoftonline.com");

    private static OAuthChoice GoogleAdvancedChoice(MailProtocol protocol) => new(
        Google("my-google"),
        OAuthRegistrationOrigin.User,
        OAuthConfigurationMode.Advanced,
        OAuthProviderFamily.Google,
        protocol,
        GmailResource,
        CanSignIn: true,
        RequiresBroadScope: true,
        AuthorizationHost: "accounts.google.com");

    private sealed class Fixture
    {
        public Fixture()
        {
            Wizard.Accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>(Existing));
            Wizard.OAuth.Find("microsoft").Returns(Microsoft("00000000-0000-0000-0000-000000000001"));
            Wizard.OAuth.Find("google").Returns(Google("google") with { ClientId = null, IsBuiltIn = true });
            SignIn.IsSignInSupported.Returns(true);
            SignIn.GetChoices(Arg.Any<OAuthProviderFamily>(), Arg.Any<MailProtocol>()).Returns([]);
            SignIn.SignInAsync(default!, default, default, default, Ct).ReturnsForAnyArgs(new OAuthSignInResult(Sub, "user@outlook.com", []));
        }

        public WizardFixture Wizard { get; } = new();

        public IOAuthSignInService SignIn { get; } = Substitute.For<IOAuthSignInService>();

        public IOAuthRegistrationsLauncher Settings { get; } = Substitute.For<IOAuthRegistrationsLauncher>();

        public List<AccountSettings> Existing { get; } = [];

        public AccountWizardViewModel Create() => new(
            Wizard.Accounts, Wizard.Discovery, Wizard.Presets, Wizard.OAuth, Wizard.Tester, Wizard.SecretStore, Wizard.Launcher, Wizard.Dialogs,
            NullLogger<AccountWizardViewModel>.Instance, SignIn, Settings);

        public void OfferMicrosoft(bool configured = true)
        {
            SignIn.GetChoices(OAuthProviderFamily.Microsoft, MailProtocol.Imap).Returns([MicrosoftChoice(MailProtocol.Imap, configured)]);
            SignIn.GetChoices(OAuthProviderFamily.Microsoft, MailProtocol.Pop3).Returns([MicrosoftChoice(MailProtocol.Pop3, configured)]);
        }

        public static AccountDiscoveryResult MicrosoftResult() =>
            WizardFixture.Result(WizardFixture.Imap("outlook.office365.com", recommended: true, authentication: AuthenticationKind.OAuth2) with { OAuthRegistrationId = "microsoft" })
            with { OAuthRegistrationId = "microsoft", EmailAddress = "user@outlook.com", Domain = "outlook.com" };
    }

    [Fact]
    public async Task Microsoft_sign_in_binds_the_identity_tests_with_the_token_and_saves_an_enabled_oauth_account()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft();
        using var vm = fixture.Create();
        vm.EmailAddress = "user@outlook.com";
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());

        Assert.True(vm.CanStartOAuth);
        Assert.Equal(Strings.Wizard_OAuth_MicrosoftReady, vm.OAuthExplanation);
        Assert.Contains("login.microsoftonline.com", vm.OAuthHostText, StringComparison.Ordinal);

        vm.StartOAuthCommand.Execute(null);
        Assert.Equal(WizardPage.SignIn, vm.Page);
        Assert.Equal([MailProtocol.Imap, MailProtocol.Pop3], vm.OAuthProtocolOptions.Select(o => o.Value));
        Assert.Contains(Strings.Protocol_Imap, vm.OAuthProtocolOptions[0].Label, StringComparison.Ordinal);
        Assert.Equal("login.microsoftonline.com", vm.SignInHostText);
        Assert.False(vm.ShowBroadScopeWarning);

        await vm.NextCommand.ExecuteAsync(null);

        await fixture.SignIn.Received(1).SignInAsync(
            Arg.Is<OAuthChoice>(c => c.Registration.Id == "microsoft" && c.Protocol == MailProtocol.Imap),
            AccessMode.ReadOnly,
            "user@outlook.com",
            Arg.Is<string?>(x => x == null),
            Arg.Any<CancellationToken>());
        Assert.Equal(WizardPage.Test, vm.Page);
        Assert.Null(fixture.Wizard.TestedPassword);
        var tested = fixture.Wizard.TestedAccount!;
        Assert.Equal(AuthenticationKind.OAuth2, tested.Authentication.Kind);
        Assert.Equal("microsoft", tested.Authentication.OAuth!.RegistrationId);
        Assert.Equal(Sub, tested.Authentication.OAuth.ProviderAccountId);
        Assert.Equal(new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls), tested.Server);
        Assert.True(vm.TestSucceeded);

        await vm.NextCommand.ExecuteAsync(null);
        if (vm.Page == WizardPage.Folders)
        {
            await vm.NextCommand.ExecuteAsync(null);
        }

        Assert.Equal(WizardPage.Finish, vm.Page);
        await vm.NextCommand.ExecuteAsync(null);

        await fixture.Wizard.Accounts.Received(1).AddAsync(
            Arg.Is<AccountSettings>(a => a.IsEnabled
                && a.Protocol == MailProtocol.Imap
                && a.Authentication.Kind == AuthenticationKind.OAuth2
                && a.Authentication.PasswordReference == null
                && a.Authentication.OAuth!.ProviderAccountId == Sub),
            Arg.Any<CancellationToken>());
        await fixture.Wizard.Accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, Ct);
        Assert.NotNull(vm.SavedAccount);
    }

    [Fact]
    public void Without_a_client_id_the_wizard_explains_it_and_links_to_the_advanced_registrations()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft(configured: false);
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());

        Assert.False(vm.CanStartOAuth);
        Assert.False(vm.StartOAuthCommand.CanExecute(null));
        Assert.True(vm.ShowOAuthSettingsLink);
        Assert.Equal(UiCulture.Format(Strings.Wizard_OAuth_NoRegistration, "Microsoft"), vm.OAuthExplanation);

        // Never suggests borrowing another application's registration.
        Assert.Contains("Thunderbird", Strings.Wizard_OAuth_NoRegistration, StringComparison.Ordinal);
        Assert.Contains("PopMan", Strings.Wizard_OAuth_NoRegistration, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Opening_the_advanced_registrations_refreshes_the_oauth_card()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft(configured: false);
        fixture.Settings.ShowAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            // The user adds a registration with a client ID in the window.
            fixture.OfferMicrosoft(configured: true);
            return Task.CompletedTask;
        });
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());
        Assert.False(vm.CanStartOAuth);

        await vm.OpenOAuthSettingsCommand.ExecuteAsync(null);

        await fixture.Settings.Received(1).ShowAsync(Arg.Any<CancellationToken>());
        Assert.True(vm.CanStartOAuth);
        Assert.False(vm.ShowOAuthSettingsLink);
    }

    [Fact]
    public async Task A_cancelled_sign_in_stays_on_the_sign_in_page_and_tests_nothing()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft();
        fixture.SignIn.SignInAsync(default!, default, default, default, Ct).ThrowsAsyncForAnyArgs(new TokenAcquisitionException(TokenFailureKind.Cancelled, "cancelled"));
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());
        vm.StartOAuthCommand.Execute(null);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(WizardPage.SignIn, vm.Page);
        Assert.Equal(Strings.OAuth_Error_Cancelled, vm.ErrorText);
        Assert.Null(fixture.Wizard.TestedAccount);
        Assert.False(vm.IsSignedIn);
    }

    [Fact]
    public async Task A_policy_block_names_the_provider_and_is_not_retried()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft();
        fixture.SignIn.SignInAsync(default!, default, default, default, Ct).ThrowsAsyncForAnyArgs(new TokenAcquisitionException(TokenFailureKind.PolicyBlocked, "AADSTS53003"));
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());
        vm.StartOAuthCommand.Execute(null);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(UiCulture.Format(Strings.OAuth_Error_PolicyBlocked, "Microsoft"), vm.ErrorText);
        Assert.DoesNotContain("AADSTS", vm.ErrorText, StringComparison.Ordinal);
        await fixture.SignIn.ReceivedWithAnyArgs(1).SignInAsync(default!, default, default, default, Ct);
        Assert.Null(fixture.Wizard.TestedAccount);
    }

    [Fact]
    public async Task A_not_configured_failure_points_to_the_advanced_registrations()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft();
        fixture.SignIn.SignInAsync(default!, default, default, default, Ct).ThrowsAsyncForAnyArgs(new TokenAcquisitionException(TokenFailureKind.NotConfigured, "no client id"));
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());
        vm.StartOAuthCommand.Execute(null);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(UiCulture.Format(Strings.OAuth_Error_NotConfigured, "Microsoft"), vm.ErrorText);
        Assert.Equal(WizardPage.SignIn, vm.Page);
    }

    [Fact]
    public async Task An_identity_already_bound_to_another_account_is_refused()
    {
        var fixture = new Fixture();
        fixture.OfferMicrosoft();
        fixture.Existing.Add(new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Existing",
            Protocol = MailProtocol.Imap,
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = "microsoft", ProviderAccountId = Sub },
            },
        });
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(Fixture.MicrosoftResult());
        vm.StartOAuthCommand.Execute(null);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Wizard_SignIn_AlreadyAdded, vm.ErrorText);
        Assert.Equal(WizardPage.SignIn, vm.Page);
        Assert.Null(fixture.Wizard.TestedAccount);
    }

    [Fact]
    public void Gmail_without_an_advanced_registration_explains_the_standard_mode_limit()
    {
        var fixture = new Fixture();
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(WizardFixture.Result(WizardFixture.Imap("imap.gmail.com", recommended: true, authentication: [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword]))
            with { OAuthRegistrationId = "google" });

        Assert.Equal(Strings.Wizard_OAuth_GoogleStandardUnavailable, vm.OAuthExplanation);
        Assert.False(vm.CanStartOAuth);
        Assert.False(vm.HasAdvancedOAuth);
        Assert.True(vm.ShowOAuthSettingsLink);
        Assert.True(vm.SelectedCandidate!.IsUsable);
    }

    [Fact]
    public async Task Gmail_advanced_sign_in_requires_the_full_mailbox_confirmation()
    {
        var fixture = new Fixture();
        fixture.SignIn.GetChoices(OAuthProviderFamily.Google, MailProtocol.Imap).Returns([GoogleAdvancedChoice(MailProtocol.Imap)]);
        fixture.SignIn.GetChoices(OAuthProviderFamily.Google, MailProtocol.Pop3).Returns([GoogleAdvancedChoice(MailProtocol.Pop3)]);
        using var vm = fixture.Create();
        vm.ShowDiscoveryResult(WizardFixture.Result(WizardFixture.Imap("imap.gmail.com", recommended: true, authentication: [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword]))
            with { OAuthRegistrationId = "google" });

        Assert.False(vm.CanStartOAuth);
        Assert.True(vm.HasAdvancedOAuth);
        vm.StartAdvancedOAuthCommand.Execute(null);

        Assert.Equal(WizardPage.SignIn, vm.Page);
        Assert.True(vm.ShowBroadScopeWarning);
        Assert.Equal(Strings.Wizard_SignIn_ModeAdvanced, vm.SignInModeText);
        Assert.False(vm.NextCommand.CanExecute(null));

        vm.BroadScopeAcknowledged = true;
        Assert.True(vm.NextCommand.CanExecute(null));
        await vm.NextCommand.ExecuteAsync(null);

        await fixture.SignIn.Received(1).SignInAsync(Arg.Is<OAuthChoice>(c => c.RequiresBroadScope && c.Mode == OAuthConfigurationMode.Advanced), Arg.Any<AccessMode>(), Arg.Any<string?>(), Arg.Is<string?>(x => x == null), Arg.Any<CancellationToken>());
        Assert.Equal(new ServerEndpoint("imap.gmail.com", 993, TransportSecurity.ImplicitTls), fixture.Wizard.TestedAccount!.Server);
        Assert.Equal(OAuthConfigurationMode.Advanced, fixture.Wizard.TestedAccount.Authentication.OAuth!.Mode);
    }
}
