namespace MailMonitor.Providers.Mock;

/// <summary>Behaviour variant of a mock account.</summary>
internal enum MockBehavior
{
    Normal = 0,

    /// <summary>Every third synchronization call fails with a simulated network error.</summary>
    Flaky = 1,

    /// <summary>Every mailbox access fails with an authentication error.</summary>
    AuthenticationError = 2,

    /// <summary>The initial mailbox holds <see cref="MockMailbox.LargeMessageCount"/> messages.</summary>
    Large = 3,
}

/// <summary>
/// Preset identifiers (<see cref="Core.Accounts.AccountSettings.PresetId"/>) that select a behaviour
/// variant of the mock provider. Any other value, or none, selects the normal behaviour.
/// </summary>
public static class MockPresets
{
    public const string Default = "mock";
    public const string Flaky = "mock-flaky";
    public const string AuthenticationError = "mock-auth-error";
    public const string Large = "mock-large";

    internal static MockBehavior Parse(string? presetId) => presetId switch
    {
        Flaky => MockBehavior.Flaky,
        AuthenticationError => MockBehavior.AuthenticationError,
        Large => MockBehavior.Large,
        _ => MockBehavior.Normal,
    };
}
