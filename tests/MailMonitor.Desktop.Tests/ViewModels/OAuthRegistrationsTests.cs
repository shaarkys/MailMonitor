using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Headless;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// "Advanced: OAuth registrations" on the real composition (JSON configuration in a temporary folder, in-memory secret
/// store): listing with sources, the editor's validation, saving without restart, client secrets and removal.
/// </summary>
public sealed class OAuthRegistrationsTests
{
    private const string ClientId = "11111111-2222-3333-4444-555555555555";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DemoEnvironment Environment, OAuthRegistrationsViewModel ViewModel)> CreateAsync()
    {
        var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var viewModel = ActivatorUtilities.CreateInstance<OAuthRegistrationsViewModel>(environment.Services);
        await viewModel.LoadAsync(Ct);
        return (environment, viewModel);
    }

    [Fact]
    public async Task Lists_the_built_in_registrations_with_source_and_client_id_state()
    {
        var (environment, vm) = await CreateAsync();
        await using var _ = environment;

        var microsoft = vm.Registrations.Single(r => r.Id == "microsoft");
        Assert.Equal(Strings.OAuth_Origin_BuiltIn, microsoft.OriginText);
        Assert.False(microsoft.IsUserDefined);
        Assert.Equal(Strings.OAuthSettings_ClientId_NotSet, microsoft.ClientIdText);
        Assert.Equal(Strings.OAuthSettings_Status_NoClientId, microsoft.StatusText);
        Assert.Equal(UiCulture.Format(Strings.OAuthSettings_Host, "login.microsoftonline.com"), microsoft.HostText);
        Assert.Contains(vm.Registrations, r => r.Id == "google");

        vm.SelectedRegistration = microsoft;
        Assert.False(vm.EditCommand.CanExecute(null));
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public void Client_id_is_shown_only_as_a_short_prefix()
    {
        var text = OAuthRegistrationsViewModel.ClientIdText(ClientId);

        Assert.Equal(UiCulture.Format(Strings.OAuthSettings_ClientId_Set, "11111111…"), text);
        Assert.DoesNotContain("2222", text, StringComparison.Ordinal);
        Assert.Equal(Strings.OAuthSettings_ClientId_NotSet, OAuthRegistrationsViewModel.ClientIdText("  "));
    }

    [Fact]
    public async Task The_editor_validates_before_saving()
    {
        var (environment, vm) = await CreateAsync();
        await using var _ = environment;
        vm.AddCommand.Execute(null);
        Assert.True(vm.IsEditing);
        Assert.True(vm.IsMicrosoft);

        vm.EditDisplayName = "Contoso";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_ClientIdRequired, vm.ErrorText);

        // Editor errors are shown next to Save, not in the window's button row.
        Assert.True(vm.HasEditorError);
        Assert.False(vm.HasWindowError);

        vm.EditClientId = ClientId;
        vm.EditId = "Bad ID";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_IdFormat, vm.ErrorText);

        vm.EditId = "microsoft";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_IdInUse, vm.ErrorText);

        vm.EditId = "contoso";
        vm.EditTenant = "not a tenant!";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_Tenant, vm.ErrorText);

        // A generic provider must use https and may not claim the hosts of a built-in provider.
        vm.SelectedProvider = vm.ProviderOptions.Single(o => o.Value == OAuthProviderFamily.Other);
        vm.EditAuthorizationEndpoint = "http://auth.example.com/authorize";
        vm.EditTokenEndpoint = "https://auth.example.com/token";
        vm.EditImapHosts = "imap.example.com";
        vm.EditScopes = "mail.read";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_Https, vm.ErrorText);

        vm.EditAuthorizationEndpoint = "https://auth.example.com/authorize";
        vm.EditImapHosts = "outlook.office365.com";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_BuiltInHosts, vm.ErrorText);

        vm.EditImapHosts = string.Empty;
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal(Strings.OAuthSettings_Validation_HostsRequired, vm.ErrorText);

        Assert.True(vm.IsEditing);
        var configuration = await environment.Services.GetRequiredService<IConfigurationStore>().LoadAsync(Ct);
        Assert.Empty(configuration.CustomOAuthRegistrations);
    }

    [Fact]
    public async Task A_saved_microsoft_registration_is_usable_immediately_without_restart()
    {
        var (environment, vm) = await CreateAsync();
        await using var _ = environment;
        vm.AddCommand.Execute(null);
        vm.EditId = "contoso";
        vm.EditDisplayName = "Contoso Microsoft 365";
        vm.EditClientId = ClientId;
        vm.EditTenant = "contoso.onmicrosoft.com";

        await vm.SaveEditCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.ErrorText);
        Assert.False(vm.IsEditing);
        var row = vm.Registrations.Single(r => r.Id == "contoso");
        Assert.True(row.IsUserDefined);
        Assert.Equal(Strings.OAuth_Origin_User, row.OriginText);
        Assert.Same(row, vm.SelectedRegistration);

        var registry = environment.Services.GetRequiredService<OAuthProviderRegistry>();
        var saved = registry.Find("contoso")!;
        Assert.Equal(ClientId, saved.ClientId);
        Assert.Equal("https://login.microsoftonline.com/contoso.onmicrosoft.com", saved.Authority);
        Assert.Equal(OAuthRegistrationOrigin.User, registry.GetOrigin("contoso"));
        Assert.Contains(saved.Resources, r => r.Protocols.Contains(MailProtocol.Imap) && r.AllowedHosts.SequenceEqual(["outlook.office365.com"]));

        // The sign-in service offers it as an advanced-mode Microsoft registration that can sign in.
        var choices = environment.Services.GetRequiredService<IOAuthSignInService>().GetChoices(OAuthProviderFamily.Microsoft, MailProtocol.Imap);
        var choice = Assert.Single(choices, c => c.Registration.Id == "contoso");
        Assert.True(choice.CanSignIn);
        Assert.Equal(OAuthConfigurationMode.Advanced, choice.Mode);
        Assert.Equal("login.microsoftonline.com", choice.AuthorizationHost);
    }

    [Fact]
    public async Task A_google_client_secret_goes_to_the_secret_store_not_to_the_settings()
    {
        var (environment, vm) = await CreateAsync();
        await using var _ = environment;
        vm.AddCommand.Execute(null);
        vm.SelectedProvider = vm.ProviderOptions.Single(o => o.Value == OAuthProviderFamily.Google);
        vm.EditId = "my-google";
        vm.EditDisplayName = "My Google";
        vm.EditClientId = "1234-abc.apps.googleusercontent.com";
        vm.EditClientSecret = "GOCSPX-not-confidential";

        await vm.SaveEditCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.ErrorText);
        var store = environment.Services.GetRequiredService<IConfigurationStore>();
        var configuration = await store.LoadAsync(Ct);
        var stored = Assert.Single(configuration.CustomOAuthRegistrations);
        Assert.Null(stored.ClientSecret);
        var settingsJson = await File.ReadAllTextAsync(Directory.EnumerateFiles(environment.Services.GetRequiredService<MailMonitor.Infrastructure.Paths.AppPaths>().ConfigDirectory, "settings.json").Single(), Ct);
        Assert.DoesNotContain("GOCSPX", settingsJson, StringComparison.Ordinal);

        var secrets = environment.Services.GetRequiredService<ISecretStore>();
        Assert.NotNull(await secrets.ReadAsync(OAuthRegistrationStore.ClientSecretReference("my-google"), Ct));
        Assert.Equal("GOCSPX-not-confidential", environment.Services.GetRequiredService<OAuthProviderRegistry>().Find("my-google")!.ClientSecret);

        // Editing without typing a secret keeps it; "remove" deletes it.
        vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "my-google");
        await vm.EditCommand.ExecuteAsync(null);
        Assert.True(vm.HasStoredSecret);
        Assert.True(vm.IsIdReadOnly);
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.NotNull(await secrets.ReadAsync(OAuthRegistrationStore.ClientSecretReference("my-google"), Ct));

        vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "my-google");
        await vm.EditCommand.ExecuteAsync(null);
        vm.RemoveClientSecret = true;
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Null(await secrets.ReadAsync(OAuthRegistrationStore.ClientSecretReference("my-google"), Ct));
    }

    [Fact]
    public async Task Removing_a_registration_in_use_asks_with_the_account_count()
    {
        var (environment, vm) = await CreateAsync();
        await using var _ = environment;
        vm.AddCommand.Execute(null);
        vm.EditId = "contoso";
        vm.EditDisplayName = "Contoso";
        vm.EditClientId = ClientId;
        await vm.SaveEditCommand.ExecuteAsync(null);
        await environment.Services.GetRequiredService<IAccountService>().AddAsync(new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Work",
            Protocol = MailProtocol.Imap,
            EmailAddress = "user@contoso.example",
            UserName = "user@contoso.example",
            Server = new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = "contoso", Mode = OAuthConfigurationMode.Advanced },
            },
        }, Ct);
        var dialogs = environment.Dialogs;
        dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false, true);
        vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "contoso");

        await vm.RemoveCommand.ExecuteAsync(null);
        Assert.Contains(vm.Registrations, r => r.Id == "contoso");

        vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "contoso");
        await vm.RemoveCommand.ExecuteAsync(null);

        await dialogs.Received(2).ConfirmAsync(
            Strings.OAuthSettings_Remove_Title,
            UiCulture.Format(Strings.OAuthSettings_Remove_InUse, "Contoso", 1),
            Strings.OAuthSettings_Remove,
            true);
        Assert.DoesNotContain(vm.Registrations, r => r.Id == "contoso");
        Assert.Null(environment.Services.GetRequiredService<OAuthProviderRegistry>().Find("contoso"));
    }
}
