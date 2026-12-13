namespace MailMonitor.Core.AccountSetup;

/// <summary>
/// Proposes account settings for an e-mail address (ADR 0015, docs/providers/autoconfig.md).
/// The result is a list of <em>proposals</em> with provenance; nothing is applied, stored or
/// connected to. The caller must show the proposals and let the user confirm the final host before
/// any credential is entered or sent.
/// </summary>
public interface IAccountDiscoveryService
{
    /// <summary>
    /// Runs the discovery pipeline: built-in presets, OAuth registry e-mail domains, and, if the
    /// options allow it, HTTPS-only domain autoconfig, MX-based provider detection and the opt-in
    /// Mozilla ISPDB lookup. Falls back to unverified guesses that must be connection-tested.
    /// </summary>
    /// <param name="emailAddress">Address typed by the user. Validated with <see cref="EmailAddressNormalizer"/>.</param>
    /// <param name="options">Privacy and network switches.</param>
    /// <param name="cancellationToken">Cancels the whole run; the method then throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>
    /// Candidates ordered by recommendation and the transparency log. When <see cref="AccountDiscoveryOptions.Timeout"/>
    /// elapses, the method does not throw: it returns what was found so far and marks the unfinished steps
    /// <see cref="DiscoveryStepOutcome.TimedOut"/>.
    /// </returns>
    /// <exception cref="ArgumentException">The address is malformed (see <see cref="EmailAddressNormalizer.TryNormalize"/>).</exception>
    Task<AccountDiscoveryResult> DiscoverAsync(string emailAddress, AccountDiscoveryOptions options, CancellationToken cancellationToken);
}
