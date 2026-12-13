using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;

namespace MailMonitor.Infrastructure.Import;

/// <summary>
/// <see cref="IImportTarget"/> on top of <see cref="IConfigurationStore"/>: accounts, rules and general settings of one
/// import are written in a single configuration save, so an import is all-or-nothing.
/// <para>
/// The composition root must pass the process-wide configuration write gate (Application's
/// <c>ConfigurationWriteGate.WaitAsync</c>/<c>Release</c>) and the application's account validator
/// (<c>AccountValidator.Validate</c>), and should refresh account-dependent services (the account service raises no
/// <c>AccountsChanged</c> for writes it did not make) from <see cref="Committed"/>.
/// </para>
/// </summary>
public sealed class ConfigurationImportTarget : IImportTarget
{
    private readonly IConfigurationStore _store;
    private readonly Func<AccountSettings, IReadOnlyList<string>> _validateAccount;
    private readonly Func<CancellationToken, Task>? _enterWriteGate;
    private readonly Action? _exitWriteGate;

    /// <param name="store">The configuration store.</param>
    /// <param name="validateAccount">Account validator; a built-in structural check is used when null.</param>
    /// <param name="enterWriteGate">Acquires the shared configuration write gate; must be given together with <paramref name="exitWriteGate"/>.</param>
    /// <param name="exitWriteGate">Releases the shared configuration write gate.</param>
    public ConfigurationImportTarget(
        IConfigurationStore store,
        Func<AccountSettings, IReadOnlyList<string>>? validateAccount = null,
        Func<CancellationToken, Task>? enterWriteGate = null,
        Action? exitWriteGate = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if ((enterWriteGate is null) != (exitWriteGate is null))
        {
            throw new ArgumentException("The write gate needs both an enter and an exit delegate.", nameof(enterWriteGate));
        }

        _store = store;
        _validateAccount = validateAccount ?? ValidateStructure;
        _enterWriteGate = enterWriteGate;
        _exitWriteGate = exitWriteGate;
    }

    /// <summary>Raised after a commit was saved (on the saving thread).</summary>
    public event EventHandler<ImportTargetState>? Committed;

    public async Task<ImportTargetState> LoadAsync(CancellationToken cancellationToken)
    {
        var configuration = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new ImportTargetState(configuration.Accounts, configuration.Rules, configuration.General);
    }

    public IReadOnlyList<string> ValidateAccount(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return _validateAccount(account);
    }

    public async Task<ImportTargetState> CommitAsync(ImportCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ImportTargetState saved;
        if (_enterWriteGate is not null)
        {
            await _enterWriteGate(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var configuration = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var accountIds = configuration.Accounts.Select(a => a.Id).ToHashSet();
            var ruleIds = configuration.Rules.Select(r => r.Id).ToHashSet();
            var errors = new List<string>();

            var nextSortOrder = configuration.Accounts.Count == 0 ? 0 : configuration.Accounts.Max(a => a.SortOrder) + 1;
            var accounts = new List<AccountSettings>(configuration.Accounts);
            foreach (var account in commit.AccountsToAdd)
            {
                if (account.Id.IsEmpty || !accountIds.Add(account.Id))
                {
                    errors.Add("An imported account has an empty or duplicate identifier.");
                    continue;
                }

                if (account.Authentication.PasswordReference is not null)
                {
                    // Imports never carry credentials (ADR 0012).
                    errors.Add("An imported account must not reference a stored password.");
                    continue;
                }

                errors.AddRange(_validateAccount(account));
                accounts.Add(account with { SortOrder = nextSortOrder++ });
            }

            var nextOrder = configuration.Rules.Count == 0 ? 0 : configuration.Rules.Max(r => r.Order) + 1;
            var rules = new List<MailRule>(configuration.Rules);
            foreach (var rule in commit.RulesToAdd)
            {
                if (rule.Id == Guid.Empty || !ruleIds.Add(rule.Id))
                {
                    errors.Add("An imported rule has an empty or duplicate identifier.");
                    continue;
                }

                if (rule.Mode != RuleExecutionMode.Simulation || rule.DestructiveActionsAuthorized)
                {
                    errors.Add("Imported rules must start in simulation mode without destructive authorization.");
                    continue;
                }

                if (rule.AccountScope.Any(id => !accountIds.Contains(id)))
                {
                    errors.Add("An imported rule refers to an unknown account.");
                    continue;
                }

                rules.Add(rule with { Order = nextOrder++ });
            }

            if (errors.Count > 0)
            {
                throw new ImportValidationException(errors.Distinct(StringComparer.Ordinal).ToList());
            }

            var updated = configuration with
            {
                Accounts = accounts,
                Rules = rules,
                General = commit.GeneralSettings is { } general ? general.ApplyTo(configuration.General) : configuration.General,
            };
            await _store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            saved = new ImportTargetState(updated.Accounts, updated.Rules, updated.General);
        }
        finally
        {
            _exitWriteGate?.Invoke();
        }

        Committed?.Invoke(this, saved);
        return saved;
    }

    /// <summary>Minimal structural check used when no application validator is supplied (tests, tools).</summary>
    private static List<string> ValidateStructure(AccountSettings account)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(account.DisplayName))
        {
            errors.Add("Display name must not be empty.");
        }

        if (account.Protocol is MailProtocol.Imap or MailProtocol.Pop3)
        {
            if (account.Server is null || string.IsNullOrWhiteSpace(account.Server.Host))
            {
                errors.Add("Server settings are required for IMAP and POP3 accounts.");
            }
            else if (account.Server.Port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort || !Enum.IsDefined(account.Server.Security))
            {
                errors.Add("Server port or transport security is invalid.");
            }
        }

        if (account.Authentication.Kind == AuthenticationKind.OAuth2 && string.IsNullOrWhiteSpace(account.Authentication.OAuth?.RegistrationId))
        {
            errors.Add("OAuth settings with a registration are required for OAuth authentication.");
        }

        if (account.Protocol is MailProtocol.MicrosoftGraph or MailProtocol.GmailApi && account.Authentication.Kind != AuthenticationKind.OAuth2)
        {
            errors.Add("Microsoft Graph and Gmail API accounts require OAuth authentication.");
        }

        if (account.PollInterval < AccountSettings.MinimumPollInterval)
        {
            errors.Add("Poll interval is too short.");
        }

        return errors;
    }
}
