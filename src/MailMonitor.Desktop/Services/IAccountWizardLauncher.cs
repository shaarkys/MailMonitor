using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Starts the "add account" flow (accounts window, main window empty state, File menu). The application registers
/// <see cref="AccountWizardLauncher"/>, which shows the account wizard.
/// </summary>
internal interface IAccountWizardLauncher
{
    /// <summary>
    /// Runs the flow on the UI thread and returns the account that was added, or null when the user
    /// cancelled. Implementations add the account through <see cref="IAccountService"/> themselves and
    /// throw on failure (the caller reports the error); they never return an account that was not saved.
    /// </summary>
    Task<AccountSettings?> AddAccountAsync(CancellationToken cancellationToken);
}
