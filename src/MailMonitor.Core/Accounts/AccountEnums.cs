namespace MailMonitor.Core.Accounts;

/// <summary>Mailbox access protocol used by an account.</summary>
public enum MailProtocol
{
    Imap = 0,
    Pop3 = 1,
    MicrosoftGraph = 2,
    GmailApi = 3,

    /// <summary>Synthetic in-process provider for development, demos and tests.</summary>
    Mock = 100,
}

/// <summary>
/// Transport security for IMAP/POP3. There is deliberately no plaintext option: the application
/// never sends credentials or reads mail over an unencrypted connection (spec section 10).
/// </summary>
public enum TransportSecurity
{
    /// <summary>TLS from the first byte (IMAPS 993, POP3S 995). Preferred per RFC 8314.</summary>
    ImplicitTls = 0,

    /// <summary>STARTTLS/STLS is mandatory; the connection fails if the upgrade is not offered.</summary>
    StartTlsRequired = 1,
}

/// <summary>How the account authenticates against its mailbox.</summary>
public enum AuthenticationKind
{
    /// <summary>No credentials (mock provider only).</summary>
    None = 0,

    /// <summary>Regular account password (legacy-compatible mode).</summary>
    Password = 1,

    /// <summary>Provider-issued application-specific password (legacy-compatible mode).</summary>
    AppPassword = 2,

    /// <summary>OAuth 2.0 authorization code flow with PKCE.</summary>
    OAuth2 = 3,
}

/// <summary>Which OAuth client registration an OAuth account uses (authentication amendment).</summary>
public enum OAuthConfigurationMode
{
    /// <summary>Application-owned registration shipped with the build (default).</summary>
    Standard = 0,

    /// <summary>User-supplied client ID / endpoints, configured without recompiling.</summary>
    Advanced = 1,
}

/// <summary>Least-privilege permission profile of an account.</summary>
public enum AccessMode
{
    /// <summary>Monitoring only; every write operation is rejected locally.</summary>
    ReadOnly = 0,

    /// <summary>Mailbox management (flags, move to Trash, archive, ...).</summary>
    Manage = 1,
}
