namespace MailMonitor.Core.Authentication;

/// <summary>Read access to the merged registry (built-in + developer-local + user advanced entries).</summary>
public interface IOAuthProviderRegistry
{
    IReadOnlyList<OAuthProviderRegistration> Registrations { get; }

    OAuthProviderRegistration? Find(string registrationId);

    /// <summary>Finds the registration whose <see cref="OAuthProviderRegistration.EmailDomains"/> contains the address's domain.</summary>
    OAuthProviderRegistration? FindByEmailDomain(string emailAddress);
}
