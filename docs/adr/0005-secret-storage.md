# ADR 0005: Secret storage

- **Status:** Accepted for the OS-backed store; **Proposed — owner approval required** for the portable vault (section "Portable vault")
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §11 (secure credential storage, portable vault, password migration)
- **Related decisions:** D4 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); [ADR 0004](0004-local-storage.md), [ADR 0006](0006-authentication-architecture.md)

## Context

Passwords, app passwords and non-Microsoft OAuth refresh tokens must be stored only in OS-protected stores (DPAPI or
Credential Manager on Windows, Keychain on macOS, Secret Service on Linux) or in an explicitly unlocked encrypted
vault. Microsoft tokens must use MSAL's official token cache. Storage must fail closed and never fall back to
plaintext.

Verified facts ([dependencies.md §2.8](../architecture/dependencies.md#28-notifications-tray-and-platform-integration),
[credential-storage.md §2](../security/credential-storage.md#2-verified-platform-facts)):

- `Microsoft.Identity.Client.Extensions.Msal` exposes a public, generic `Storage` class
  (`Storage.Create(StorageCreationProperties)`, `ReadData`, `WriteData`, `Clear`, `VerifyPersistence`) that uses a
  DPAPI-encrypted file (CurrentUser) on Windows, the Keychain on macOS and libsecret on Linux.
- Plaintext is opt-in only (`WithUnprotectedFile()`, `WithLinuxUnprotectedFile()`).
- `VerifyPersistence()` performs a write–read–clear probe and throws on failure.
- The package is already required for the MSAL token cache.

The detailed design in [credential-storage.md](../security/credential-storage.md) compared several per-OS backends
(Credential Manager, DPAPI files, SecItem, libsecret). For v1 one implementation on all operating systems minimizes the
amount of security-critical code.

## Decision

1. `ISecretStore` (`MailMonitor.Core.Security`) is implemented in `MailMonitor.Security` on top of
   **MSAL.Extensions `Storage`** on all operating systems, one protected blob per `SecretReference`. Secrets are bytes
   (UTF-8 for passwords).
2. `SecretReference` is an opaque, non-secret handle with the format `secret:<32 lowercase hex digits>` (a random
   GUID). It is never derived from the address, host or account name. Only references appear in `settings.json`.
3. **Fail closed.** `GetStatusAsync` runs a write–read–delete probe. If it fails, the status is `Unavailable` and
   every create/update throws `SecretStoreException`; accounts whose credential cannot be loaded report
   `AuthenticationStatus.CredentialStoreUnavailable` / `ProviderErrorCategory.CredentialStoreUnavailable`. There is no
   plaintext fallback, and `WithUnprotectedFile`/`WithLinuxUnprotectedFile` must never be called.
4. **Microsoft tokens** stay in the MSAL token cache (`MsalCacheHelper` with the same protected storage, one cache per
   client registration). Microsoft refresh tokens are never extracted. With WAM, refresh tokens stay in the Windows
   broker.
5. **Google and advanced-provider tokens** (refresh tokens) are stored through `ISecretStore`; access tokens live in
   memory only. Google's default `FileDataStore` (plaintext JSON) is never used.
6. Secrets and the values of secret files never appear in logs, exception messages, configuration, the cache,
   exports or diagnostic bundles. Callers clear byte buffers after use; complete memory zeroization is not promised.
7. Account removal deletes the account's secrets and MSAL account; duplication never copies credentials
   (`IAccountService.DuplicateAsync`).

### Portable vault (Proposed — owner approval required)

A portable encrypted vault (`SecretStoreAvailability.Locked` exists in the contract for it) is **deferred**. Candidate
design for approval: Argon2id key derivation via **Geralt** (libsodium 1.0.22, ships win-x64/win-arm64/linux-x64/
linux-arm64/osx-x64/osx-arm64; decision D4, NSec as equal-risk fallback) and BCL `AesGcm` (256-bit key, 96-bit random
nonce, 128-bit tag), versioned header with KDF parameters, atomic writes and corruption detection, master password
never stored. File format and parameters: [credential-storage.md §8](../security/credential-storage.md#8-portable-vault-specification-vault-backend).
Until approved, an unavailable OS store leaves the user with session-only credentials (re-entered each start).

## Consequences

- One code path to review and test on all three operating systems.
- Windows: secrets are DPAPI CurrentUser–encrypted files under the per-user local application data directory, not
  Credential Manager entries; they are not visible or removable in the Credential Manager control panel. This
  deviates from the Credential Manager recommendation in credential-storage.md §6.1 and §13 item 3.
- macOS: MSAL.Extensions uses the deprecated file-based keychain API (threat model RR-6); unsigned development builds may
  show keychain prompts.
- Linux: requires a running, unlocked Secret Service (GNOME Keyring, KWallet with Secret Service enabled, KeePassXC);
  headless sessions fail closed.
- No store protects against malware running as the same user while the session is active (threat model RR-1).
- A storage backend change later (for example Credential Manager or SecItem) is a migration that needs its own ADR and
  must not change `SecretReference` values silently.

## Alternatives considered

| Alternative | Why not chosen (for v1) |
|---|---|
| Per-OS native backends (Credential Manager, SecItem, libsecret `*v_sync`) | More native interop to write and verify; deferred until a concrete need (credential-storage.md keeps the design). |
| DPAPI via `ProtectedData` directly on Windows | Windows-only; `Storage` already wraps DPAPI with the same protection. |
| KeySharp or other wrappers | Stale, no SPDX license ([dependencies.md §2.8](../architecture/dependencies.md#28-notifications-tray-and-platform-integration)). |
| Plaintext or "obfuscated" file fallback | Forbidden by spec §11. |
| Managed Argon2 (Konscious, Isopoh) for the vault | Stale, unaudited ([dependencies.md §2.6](../architecture/dependencies.md#26-storage-and-cryptography)). |

## References

- [Credential storage design](../security/credential-storage.md)
- [Threat model](../security/threat-model.md) (AS-1, AS-2, RR-1, RR-6, RR-7)
- [Microsoft authentication §9](../authentication/microsoft.md#9-token-cache-and-the-provider-registry)
- Code: `src/MailMonitor.Core/Security/ISecretStore.cs`, `src/MailMonitor.Core/Security/SecretReference.cs`
