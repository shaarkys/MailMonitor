using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Accounts;

/// <summary>Cleanup steps of an account change that can fail independently (the UI localizes them).</summary>
public enum AccountCleanupStep
{
    /// <summary>A step without a specific code (only from the message-based constructors).</summary>
    Other = 0,

    /// <summary>Deleting the account's stored password from the secret store.</summary>
    DeleteStoredPassword,

    /// <summary>Deleting the previous password after the account switched to another authentication method.</summary>
    DeletePreviousPassword,

    /// <summary>Signing out and removing cached tokens.</summary>
    SignOut,

    /// <summary>Deleting the account's cached messages and synchronization state.</summary>
    DeleteCachedData,

    /// <summary>Closing the account's mailbox connection.</summary>
    CloseConnection,
}

/// <summary>
/// The account change itself was saved, but one or more cleanup steps (deleting stored credentials,
/// signing out, deleting cached data, closing the provider) failed. The user must be told, because
/// for example a password may still be present in the secret store. Never contains secret material.
/// </summary>
public sealed class AccountCleanupException : AggregateException
{
    public AccountCleanupException(AccountId accountId, IReadOnlyList<AccountCleanupStep> steps, IEnumerable<Exception> innerExceptions)
        : base($"Account {accountId} was changed, but these cleanup steps failed: {string.Join("; ", DescribeAll(steps))}.", innerExceptions)
    {
        AccountId = accountId;
        Steps = steps;
        FailedSteps = DescribeAll(steps);
    }

    public AccountCleanupException() : this(default, [], []) { }

    public AccountCleanupException(string message) : base(message)
    {
        Steps = [AccountCleanupStep.Other];
        FailedSteps = [message];
    }

    public AccountCleanupException(string message, Exception innerException) : base(message, innerException)
    {
        Steps = [AccountCleanupStep.Other];
        FailedSteps = [message];
    }

    public AccountId AccountId { get; }

    /// <summary>The failed steps, for localized presentation.</summary>
    public IReadOnlyList<AccountCleanupStep> Steps { get; }

    /// <summary>Invariant English descriptions of the failed steps (logs and tests; not for display).</summary>
    public IReadOnlyList<string> FailedSteps { get; }

    /// <summary>Invariant English description of a cleanup step.</summary>
    public static string Describe(AccountCleanupStep step) => step switch
    {
        AccountCleanupStep.DeleteStoredPassword => "The stored password could not be deleted from the secret store",
        AccountCleanupStep.DeletePreviousPassword => "The previously stored password could not be deleted from the secret store",
        AccountCleanupStep.SignOut => "Signing out and removing cached tokens failed",
        AccountCleanupStep.DeleteCachedData => "Cached messages of the account could not be deleted",
        AccountCleanupStep.CloseConnection => "The mailbox connection could not be closed",
        _ => "A cleanup step failed",
    };

    private static string[] DescribeAll(IReadOnlyList<AccountCleanupStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return [.. steps.Select(Describe)];
    }
}
