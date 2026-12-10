using Xunit;
using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Core.Tests.Application;

public sealed class AccountServiceTests : IDisposable
{
    private readonly InMemoryConfigurationStore _store = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemoryMailboxCache _cache = new();
    private readonly FakeProviderRegistry _providers = new();
    private readonly List<IAccessTokenProvider> _tokenProviders = [];
    private AccountService? _service;

    private AccountService Service => _service ??= new AccountService(
        _store, _secrets, _cache, _providers, _tokenProviders, NullLogger<AccountService>.Instance);

    public void Dispose() => _service?.Dispose();

    [Fact]
    public async Task Add_AssignsIdAndSortOrderAtTheEnd_AndRaisesAccountsChanged()
    {
        var changed = 0;
        Service.AccountsChanged += (_, _) => changed++;

        var first = await Service.AddAsync(TestAccounts.Mock("First") with { Id = default }, TestContext.Current.CancellationToken);
        var second = await Service.AddAsync(TestAccounts.Mock("Second") with { SortOrder = 42 }, TestContext.Current.CancellationToken);

        Assert.False(first.Id.IsEmpty);
        Assert.Equal(0, first.SortOrder);
        Assert.Equal(1, second.SortOrder);
        Assert.Equal(2, changed);
        Assert.Equal(["First", "Second"], (await Service.GetAccountsAsync(TestContext.Current.CancellationToken)).Select(a => a.DisplayName));
    }

    [Fact]
    public async Task Add_InvalidAccount_IsRejectedAndNotSaved()
    {
        var invalid = TestAccounts.Mock() with { DisplayName = " " };

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() => Service.AddAsync(invalid, TestContext.Current.CancellationToken));

        Assert.Contains(ex.Errors, e => e.Contains("Display name", StringComparison.Ordinal));
        Assert.Equal([AccountValidationError.DisplayNameRequired], ex.Codes);
        Assert.Equal(0, _store.SaveCount);
    }

    [Fact]
    public async Task Add_DuplicateId_IsRejected()
    {
        var account = await Service.AddAsync(TestAccounts.Mock(), TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() => Service.AddAsync(account, TestContext.Current.CancellationToken));
        Assert.Equal([AccountValidationError.DuplicateAccountId], ex.Codes);
    }

    [Fact]
    public async Task ConcurrentAdds_AreSerialized_SoNoChangeIsLost()
    {
        var adds = Enumerable.Range(0, 20).Select(i => Service.AddAsync(TestAccounts.Mock($"A{i}"), TestContext.Current.CancellationToken));

        await Task.WhenAll(adds);

        var accounts = await Service.GetAccountsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(20, accounts.Count);
        Assert.Equal(Enumerable.Range(0, 20), accounts.Select(a => a.SortOrder));
    }

    [Fact]
    public async Task Update_UnknownAccount_Throws()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Service.UpdateAsync(TestAccounts.Mock(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Update_KeepsStoredPasswordReference_EvenIfCallerOmitsIt()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);
        var withPassword = await Service.SetPasswordAsync(account.Id, "secret"u8.ToArray(), TestContext.Current.CancellationToken);

        var updated = await Service.UpdateAsync(account with { DisplayName = "Renamed" }, TestContext.Current.CancellationToken);

        Assert.Equal(withPassword.Authentication.PasswordReference, updated.Authentication.PasswordReference);
        Assert.Equal(1, _secrets.Count);
    }

    [Fact]
    public async Task SetPassword_CreatesSecretAndLinksReference_ThenUpdatesInPlace()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);

        var first = await Service.SetPasswordAsync(account.Id, Encoding.UTF8.GetBytes("one"), TestContext.Current.CancellationToken);
        var reference = Assert.NotNull(first.Authentication.PasswordReference);
        var second = await Service.SetPasswordAsync(account.Id, Encoding.UTF8.GetBytes("two"), TestContext.Current.CancellationToken);

        Assert.Equal(reference, second.Authentication.PasswordReference);
        Assert.Equal("two", Encoding.UTF8.GetString((await _secrets.ReadAsync(reference, TestContext.Current.CancellationToken))!));
        Assert.Equal(1, _secrets.Count);
        var stored = Assert.Single(_store.Current.Accounts);
        Assert.Equal(reference, stored.Authentication.PasswordReference);
    }

    [Fact]
    public async Task SetPassword_ForNonPasswordAccount_IsRejected()
    {
        var account = await Service.AddAsync(TestAccounts.Mock(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<AccountValidationException>(() =>
            Service.SetPasswordAsync(account.Id, "x"u8.ToArray(), TestContext.Current.CancellationToken));
        Assert.Equal(0, _secrets.Count);
    }

    [Fact]
    public async Task SetPassword_Empty_IsRejected()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<AccountValidationException>(() =>
            Service.SetPasswordAsync(account.Id, ReadOnlyMemory<byte>.Empty, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Remove_DeletesSecretCacheAndProvider_AndSavesConfiguration()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);
        account = await Service.SetPasswordAsync(account.Id, "secret"u8.ToArray(), TestContext.Current.CancellationToken);

        await Service.RemoveAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(0, _secrets.Count);
        Assert.Contains(account.Id, _cache.DeletedAccounts);
        Assert.Contains(account.Id, _providers.Released);
        Assert.Empty(_store.Current.Accounts);
    }

    [Fact]
    public async Task Remove_WhenSecretDeletionFails_CompletesOtherStepsAndThrows()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);
        account = await Service.SetPasswordAsync(account.Id, "secret"u8.ToArray(), TestContext.Current.CancellationToken);
        _secrets.FailDeletes = true;
        var changed = 0;
        Service.AccountsChanged += (_, _) => changed++;

        var ex = await Assert.ThrowsAsync<AccountCleanupException>(() => Service.RemoveAsync(account.Id, TestContext.Current.CancellationToken));

        Assert.Equal(account.Id, ex.AccountId);
        Assert.Single(ex.FailedSteps);
        Assert.Equal([AccountCleanupStep.DeleteStoredPassword], ex.Steps);
        Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(account.Id, _cache.DeletedAccounts);
        Assert.Contains(account.Id, _providers.Released);
        Assert.Empty(_store.Current.Accounts);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Remove_OAuthAccount_SignsOutWhenTokenProviderIsRegistered()
    {
        var tokens = Substitute.For<IAccessTokenProvider>();
        _tokenProviders.Add(tokens);
        var account = await Service.AddAsync(TestAccounts.Graph(), TestContext.Current.CancellationToken);

        await Service.RemoveAsync(account.Id, TestContext.Current.CancellationToken);

        await tokens.Received(1).SignOutAsync(Arg.Is<AccountSettings>(a => a.Id == account.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Remove_OAuthAccount_WhenSignOutFails_ReportsCleanupFailure()
    {
        var tokens = Substitute.For<IAccessTokenProvider>();
        tokens.SignOutAsync(Arg.Any<AccountSettings>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TokenAcquisitionException(TokenFailureKind.Network, "offline"));
        _tokenProviders.Add(tokens);
        var account = await Service.AddAsync(TestAccounts.Graph(), TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<AccountCleanupException>(() => Service.RemoveAsync(account.Id, TestContext.Current.CancellationToken));

        Assert.Single(ex.InnerExceptions);
        Assert.Empty(_store.Current.Accounts);
    }

    [Fact]
    public async Task Remove_OAuthAccount_WithoutTokenProvider_Succeeds()
    {
        var account = await Service.AddAsync(TestAccounts.Graph(), TestContext.Current.CancellationToken);

        await Service.RemoveAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Empty(_store.Current.Accounts);
    }

    [Fact]
    public async Task Remove_UnknownAccount_Throws()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Service.RemoveAsync(AccountId.New(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Duplicate_StripsCredentials_AndIsPlacedDirectlyAfterOriginal()
    {
        var first = await Service.AddAsync(TestAccounts.Imap("First"), TestContext.Current.CancellationToken);
        var graph = await Service.AddAsync(TestAccounts.Graph("Graph"), TestContext.Current.CancellationToken);
        var last = await Service.AddAsync(TestAccounts.Mock("Last"), TestContext.Current.CancellationToken);
        first = await Service.SetPasswordAsync(first.Id, "secret"u8.ToArray(), TestContext.Current.CancellationToken);

        var imapCopy = await Service.DuplicateAsync(first.Id, TestContext.Current.CancellationToken);
        var graphCopy = await Service.DuplicateAsync(graph.Id, TestContext.Current.CancellationToken);

        Assert.NotEqual(first.Id, imapCopy.Id);
        Assert.Equal("First (copy)", imapCopy.DisplayName);
        Assert.Null(imapCopy.Authentication.PasswordReference);
        Assert.Equal(first.Server, imapCopy.Server);
        Assert.Null(graphCopy.Authentication.OAuth!.ProviderAccountId);
        Assert.Equal("microsoft", graphCopy.Authentication.OAuth.RegistrationId);
        Assert.Equal(1, _secrets.Count);

        var order = (await Service.GetAccountsAsync(TestContext.Current.CancellationToken)).Select(a => a.Id).ToList();
        Assert.Equal([first.Id, imapCopy.Id, graph.Id, graphCopy.Id, last.Id], order);
    }

    [Fact]
    public async Task SetEnabled_PersistsAndRaisesEventOnlyOnChange()
    {
        var account = await Service.AddAsync(TestAccounts.Mock(), TestContext.Current.CancellationToken);
        var changed = 0;
        Service.AccountsChanged += (_, _) => changed++;

        await Service.SetEnabledAsync(account.Id, false, TestContext.Current.CancellationToken);
        await Service.SetEnabledAsync(account.Id, false, TestContext.Current.CancellationToken);

        Assert.False(Assert.Single(_store.Current.Accounts).IsEnabled);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task ThrowingAccountsChangedHandler_DoesNotBreakTheOperation()
    {
        var reached = false;
        Service.AccountsChanged += (_, _) => throw new InvalidOperationException("handler bug");
        Service.AccountsChanged += (_, _) => reached = true;

        await Service.AddAsync(TestAccounts.Mock(), TestContext.Current.CancellationToken);

        Assert.True(reached);
        Assert.Single(_store.Current.Accounts);
    }

    [Fact]
    public async Task Update_SwitchingAwayFromPassword_DeletesTheOrphanedSecret()
    {
        var account = await Service.AddAsync(TestAccounts.Imap(), TestContext.Current.CancellationToken);
        account = await Service.SetPasswordAsync(account.Id, "secret"u8.ToArray(), TestContext.Current.CancellationToken);

        var oauth = account with
        {
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = "microsoft" },
            },
        };
        var updated = await Service.UpdateAsync(oauth, TestContext.Current.CancellationToken);

        Assert.Null(updated.Authentication.PasswordReference);
        Assert.Equal(0, _secrets.Count);
    }

    [Fact]
    public async Task GetAccounts_PropagatesUnsupportedConfigurationVersion()
    {
        var store = Substitute.For<IConfigurationStore>();
        store.LoadAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new UnsupportedConfigurationVersionException(9, 1));
        using var service = new AccountService(store, _secrets, _cache, _providers, [], NullLogger<AccountService>.Instance);

        await Assert.ThrowsAsync<UnsupportedConfigurationVersionException>(() => service.GetAccountsAsync(TestContext.Current.CancellationToken));
    }
}
