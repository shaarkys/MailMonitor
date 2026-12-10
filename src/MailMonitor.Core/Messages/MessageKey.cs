using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Messages;

/// <summary>
/// Account-scoped, provider-specific stable message identity. Never based on the RFC 5322
/// Message-ID header. <see cref="ProviderMessageId"/> is unique within the account and built by
/// the provider, e.g. IMAP "{folder}\n{uidvalidity}\n{uid}", POP3 UIDL, Graph immutable ID,
/// Gmail message ID (one entry even when a message carries several labels).
/// </summary>
public readonly record struct MessageKey(AccountId AccountId, string ProviderMessageId)
{
    public override string ToString() => $"{AccountId}/{ProviderMessageId}";
}
