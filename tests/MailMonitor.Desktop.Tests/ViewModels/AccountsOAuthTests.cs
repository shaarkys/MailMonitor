using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Sign-in state, "Sign in again", "Sign out" and the password/sign-in badges of the accounts window.</summary>
public sealed class AccountsOAuthTests
{
    private const string Sub = "sub-1";

    private static readonly OAuthResource ImapResource = new()
    {
        Id = "outlook-imap",
        Protocols = [MailProtocol.Imap],
        AllowedHosts = ["outlook.office365.com"],
        Scopes = new OAuthScopeSets(["https://outlook.office.com/IMAP.AccessAsUser.All"], ["https://outlook.office.com/IMAP.AccessAsUser.All"]),
    };

    private static readonly OAuthChoice Choice = new(
        new OAuthProviderRegistration
        {
            Id = "microsoft",
            DisplayName = "Microsoft",
            ClientKind = OAuthClientKind.Msal,
            ClientId = "00000000-0000-0000-0000-000000000001",
            Authority = "https://login.microsoftonline.com/common",
            Resources = [ImapResource],
        },
        OAuthRegistrationOrigin.BuiltIn,
        OAuthConfigurationMode.Standard,
        OAuthProviderFamily.Microsoft,
        MailProtocol.Imap,
        ImapResource,
        CanSignIn: true,
        RequiresBroadScope: false,
        AuthorizationHost: "login.microsoftonline.com");

    private readonly IAccountService _accounts = Substitute.For<IAccountService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IOAuthSignInService _oauth = Substitute.For<IOAuthSignInService>();
    private readonly List<AccountSettings> _stored = [];

    public AccountsOAuthTests()
    {
        _accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>([.. _stored]));
        _accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call =>
        {
            var updated = call.Arg<AccountSettings>();
            _stored[_stored.FindIndex(a => a.Id == updated.Id)] = updated;
            return Task.FromResult(updated);
        });
        _oauth.IsSignInSupported.Returns(true);
        _oauth.Describe("microsoft", MailProtocol.Imap).Returns(Choice);
        _oauth.SignInAsync(default!, default, default, default, Ct).ReturnsForAnyArgs(new OAuthSignInResult(Sub, "user@outlook.com", []));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccountSettings OAuthAccount(string name, string? providerAccountId, bool enabled = true) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@outlook.com",
        UserName = "user@outlook.com",
        Server = new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls),
        IsEnabled = enabled,
        Authentication = new AuthenticationSettings
        {
            Kind = AuthenticationKind.OAuth2,
            OAuth = new OAuthAccountSettings { RegistrationId = "microsoft", ProviderAccountId = providerAccountId },
        },
    };

    private async Task<AccountsViewModel> CreateAsync(params AccountSettings[] accounts)
    {
        _stored.AddRange(accounts);
        var vm = new AccountsViewModel(
            _accounts, _dialogs, Substitute.For<IAccountWizardLauncher>(), Substitute.For<IConnectionTester>(), Substitute.For<ISecretStore>(),
            NullLogger<AccountsViewModel>.Instance, _oauth);
        await vm.LoadAsync(Ct);
        return vm;
    }

    [Fact]
    public async Task Imported_accounts_show_password_and_sign_in_badges()
    {
        var password = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Imported POP3",
            Protocol = MailProtocol.Pop3,
            Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
        };
        var withPassword = password with { Id = AccountId.New(), DisplayName = "Ready", Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() } };
        var vm = await CreateAsync(password, withPassword, OAuthAccount("Imported Outlook", providerAccountId: null), OAuthAccount("Signed in", Sub));

        var items = vm.Items.ToDictionary(i => i.OriginalName);
        Assert.True(items["Imported POP3"].NeedsAttention);
        Assert.Equal(Strings.Accounts_Badge_Password, items["Imported POP3"].AttentionText);
        Assert.False(items["Ready"].NeedsAttention);
        Assert.True(items["Imported Outlook"].NeedsAttention);
        Assert.Equal(Strings.Accounts_Badge_SignIn, items["Imported Outlook"].AttentionText);
        Assert.Contains(Strings.Accounts_Badge_SignIn, items["Imported Outlook"].AutomationName, StringComparison.Ordinal);
        Assert.Equal(Strings.Accounts_NotSignedIn, items["Imported Outlook"].SignInStateText);
        Assert.Equal(Strings.Accounts_SignIn, items["Imported Outlook"].SignInButtonText);
        Assert.False(items["Signed in"].NeedsAttention);
        Assert.Equal(Strings.Accounts_SignInAgain, items["Signed in"].SignInButtonText);
        Assert.Equal("login.microsoftonline.com", items["Signed in"].SignInHostText);
    }

    [Fact]
    public async Task First_sign_in_binds_the_identity_and_turns_monitoring_on()
    {
        var account = OAuthAccount("Imported Outlook", providerAccountId: null, enabled: false);
        var vm = await CreateAsync(account);
        Assert.True(vm.SignInAgainCommand.CanExecute(null));
        Assert.False(vm.SignOutCommand.CanExecute(null));

        await vm.SignInAgainCommand.ExecuteAsync(null);

        await _oauth.Received(1).SignInAsync(Arg.Is(Choice), Arg.Is(AccessMode.ReadOnly), Arg.Is<string?>("user@outlook.com"), Arg.Is<string?>(x => x == null), Arg.Any<CancellationToken>());
        await _accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => a.Id == account.Id && a.IsEnabled && a.Authentication.OAuth!.ProviderAccountId == Sub),
            Arg.Any<CancellationToken>());
        Assert.Equal(Strings.Accounts_SignedInStatus, vm.StatusText);
        Assert.False(vm.IsError);
        Assert.False(vm.SelectedItem!.NeedsAttention);
    }

    [Fact]
    public async Task Sign_in_again_expects_the_bound_identity_and_keeps_the_enabled_state()
    {
        var account = OAuthAccount("Outlook", Sub, enabled: false);
        var vm = await CreateAsync(account);

        await vm.SignInAgainCommand.ExecuteAsync(null);

        await _oauth.Received(1).SignInAsync(Arg.Is(Choice), Arg.Is(AccessMode.ReadOnly), Arg.Is<string?>("user@outlook.com"), Arg.Is<string?>(Sub), Arg.Any<CancellationToken>());
        await _accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => !a.IsEnabled), Arg.Any<CancellationToken>());
        Assert.Equal(Strings.Accounts_SignedInPausedStatus, vm.StatusText);
    }

    [Fact]
    public async Task A_sign_in_identity_used_by_another_account_is_refused()
    {
        var other = OAuthAccount("Other", Sub);
        var imported = OAuthAccount("Imported", providerAccountId: null);
        var vm = await CreateAsync(other, imported);
        vm.SelectedItem = vm.Items.Single(i => i.Id == imported.Id);

        await vm.SignInAgainCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.Equal(Strings.Accounts_SignIn_IdentityInUse, vm.StatusText);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task A_failed_sign_in_changes_nothing_and_shows_a_localized_reason()
    {
        _oauth.SignInAsync(default!, default, default, default, Ct).ThrowsAsyncForAnyArgs(new TokenAcquisitionException(TokenFailureKind.PolicyBlocked, "AADSTS53003"));
        var vm = await CreateAsync(OAuthAccount("Outlook", Sub));

        await vm.SignInAgainCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.DoesNotContain("AADSTS", vm.StatusText, StringComparison.Ordinal);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task Sign_out_explains_revocation_then_forgets_the_identity_and_pauses_monitoring()
    {
        var account = OAuthAccount("Outlook", Sub);
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        var vm = await CreateAsync(account);
        Assert.True(vm.SignOutCommand.CanExecute(null));

        await vm.SignOutCommand.ExecuteAsync(null);

        await _dialogs.Received(1).ConfirmAsync(Strings.Accounts_SignOut_Title, Strings.OAuth_SignOut_Microsoft, Strings.Accounts_SignOut, true);
        await _oauth.Received(1).SignOutAsync(Arg.Is<AccountSettings>(a => a.Id == account.Id), Arg.Any<CancellationToken>());
        await _accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => !a.IsEnabled && a.Authentication.OAuth!.ProviderAccountId == null && a.Authentication.OAuth.RegistrationId == "microsoft"),
            Arg.Any<CancellationToken>());
        Assert.Equal(Strings.Accounts_SignedOutStatus, vm.StatusText);
    }

    [Fact]
    public async Task Sign_out_warns_about_accounts_sharing_the_same_sign_in()
    {
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        var vm = await CreateAsync(OAuthAccount("Outlook", Sub), OAuthAccount("Outlook POP", Sub) with { Protocol = MailProtocol.Imap });

        await vm.SignOutCommand.ExecuteAsync(null);

        await _dialogs.Received(1).ConfirmAsync(
            Strings.Accounts_SignOut_Title,
            Arg.Is<string>(m => m.Contains(MailMonitor.Desktop.Localization.UiCulture.Format(Strings.Accounts_SignOut_Shared, 1), StringComparison.Ordinal)),
            Strings.Accounts_SignOut,
            true);
        await _oauth.DidNotReceiveWithAnyArgs().SignOutAsync(default!, Ct);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task A_failed_sign_out_keeps_the_binding()
    {
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        _oauth.SignOutAsync(default!, Ct).ThrowsAsyncForAnyArgs(new SecretStoreException("locked"));
        var vm = await CreateAsync(OAuthAccount("Outlook", Sub));

        await vm.SignOutCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.Equal(Strings.OAuth_Error_SecretStore, vm.StatusText);
        await _accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct);
    }

    [Fact]
    public async Task A_registration_without_client_id_offers_no_sign_in()
    {
        _oauth.Describe("microsoft", MailProtocol.Imap).Returns(Choice with { CanSignIn = false });
        var vm = await CreateAsync(OAuthAccount("Imported", providerAccountId: null));

        Assert.False(vm.SignInAgainCommand.CanExecute(null));
        Assert.Equal(Strings.Accounts_SignInUnavailable, vm.SelectedItem!.SignInStateText);
    }
}
