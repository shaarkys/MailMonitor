# ADR 0016: Plaintext mail protocols are not supported

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §7.3, §7.4, §10 (network security), §12 (migration)
- **Related decisions:** [ADR 0012](0012-popman-migration-policy.md), [ADR 0015](0015-account-autoconfiguration.md)

## Context

The specification requires TLS 1.2 or newer, certificate and hostname validation, no global disabling of validation,
no automatic acceptance of self-signed or expired certificates, no silent fallback to unencrypted connections, and no
credentials before TLS is established. RFC 8314 prefers implicit TLS and requires certificate validation by default.
MailKit's `SecureSocketOptions.Auto` and `StartTlsWhenAvailable` can continue without encryption, and `None` is
plaintext ([imap-pop3.md §2.1](../providers/imap-pop3.md#21-securesocketoptions)).

## Decision

1. `TransportSecurity` (`MailMonitor.Core.Accounts`) has exactly two members: `ImplicitTls` (default; IMAPS 993,
   POP3S 995) and `StartTlsRequired` (STARTTLS/STLS mandatory; the connection fails if the upgrade is not offered).
   **There is no plaintext member**, so a plaintext account cannot be represented in configuration, presets, imports
   or the UI.
2. These map only to MailKit `SslOnConnect` and `StartTls`. `Auto`, `StartTlsWhenAvailable` and `None` are never used
   by production code. After a STARTTLS upgrade the connection must report `IsSecure` before authenticating.
3. Minimum TLS 1.2; the OS chooses protocol and cipher suites (TLS 1.3 preferred where available).
4. Certificate and hostname validation is never disabled globally and there is no "connect anyway" for existing
   accounts. Enterprise and private CAs are supported through the OS trust store.
5. No automatic security downgrade anywhere (implicit TLS → STARTTLS, or TLS → plaintext). A user may change an account
   from implicit TLS to STARTTLS-required explicitly, with a warning.
6. Credentials (passwords, tokens) are never sent before the required TLS level is reached; before TLS only capability
   discovery and STARTTLS are permitted.
7. Imported plaintext configurations (PopMan `POP3` on port 110) are upgraded to `StartTlsRequired`
   ([ADR 0012](0012-popman-migration-policy.md)).

## Consequences

- Servers without any TLS support cannot be monitored. This is accepted and documented as a known limitation.
- Local test servers (GreenMail) must be configured with TLS/STARTTLS; tests do not need a plaintext switch in
  production code.
- Certificate failures surface as `ProviderErrorCategory.TlsFailure`, which is never retried silently.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Plaintext option hidden behind an advanced setting | Spec §10 forbids unencrypted connections for credentials and mail; any switch invites misuse. |
| Opportunistic STARTTLS | Strippable by an active attacker. |
| Per-account certificate pinning / "accept this certificate" | Not in Phase 1; if ever added, only at account setup per RFC 8314 §5.4. |

## References

- [IMAP and POP3 providers §2](../providers/imap-pop3.md#2-connection-and-tls-policy-mandatory)
- [OAuth and transport security checklist §6](../security/oauth-security-checklist.md#6-transport-security-for-mail-protocols-rfc-8314)
- Code: `src/MailMonitor.Core/Accounts/AccountEnums.cs`
