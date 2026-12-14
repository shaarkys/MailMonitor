using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Desktop.Resources;
using MailMonitor.Providers.Mock;

namespace MailMonitor.Desktop.Services;

/// <summary>Creates demo accounts backed by the mock provider (no network, no credentials).</summary>
internal static class DemoAccountSeeder
{
    /// <summary>
    /// Adds the three demo accounts when no account exists. Returns the number of accounts created
    /// (0 when accounts already existed).
    /// </summary>
    public static async Task<int> SeedIfEmptyAsync(IAccountService accounts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var existing = await accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count > 0)
        {
            return 0;
        }

        foreach (var account in CreateDemoAccounts())
        {
            await accounts.AddAsync(account, cancellationToken).ConfigureAwait(false);
        }

        return 3;
    }

    /// <summary>
    /// Adds one more default demo account (account dialog "Add demo account"), coloured with the first palette colour
    /// that no existing account uses.
    /// </summary>
    public static async Task<AccountSettings> AddDemoAccountAsync(IAccountService accounts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var existing = await accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        var color = AccountColorPalette.NextColor(existing.Select(a => a.Color));
        return await accounts.AddAsync(
            CreateMockAccount(Strings.Demo_NewAccountName, MockPresets.Default, AccessMode.Manage, color),
            cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<AccountSettings> CreateDemoAccounts()
    {
        // Distinct palette colours in palette order (the first three palette entries).
        var used = new List<string>();
        AccountSettings Create(string name, string presetId, AccessMode accessMode)
        {
            var color = AccountColorPalette.NextColor(used);
            used.Add(color);
            return CreateMockAccount(name, presetId, accessMode, color);
        }

        return
        [
            Create(Strings.Demo_Personal, MockPresets.Default, AccessMode.Manage),
            Create(Strings.Demo_Work, MockPresets.Flaky, AccessMode.Manage),
            Create(Strings.Demo_Large, MockPresets.Large, AccessMode.ReadOnly),
        ];
    }

    private static AccountSettings CreateMockAccount(string name, string presetId, AccessMode accessMode, string color) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Mock,
        PresetId = presetId,
        AccessMode = accessMode,
        Color = color,
        PollInterval = TimeSpan.FromMinutes(2),
    };
}
