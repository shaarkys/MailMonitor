# Credential Storage Design (`ISecretStore`)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: Phase 0 design. Verified against primary sources on 2026-12-09.
Related: [threat-model.md](threat-model.md), [oauth-security-checklist.md](oauth-security-checklist.md). Spec basis: Instructions.MD §11, §12 (credential handling), §13, §15.

## 1. Goals and non-goals

Goals:
- Persist mail passwords, app passwords, OAuth refresh tokens and MSAL cache data only in OS-protected stores, or in an explicitly chosen encrypted portable vault.
- Keep config (JSON) and SQLite free of secrets. They hold only opaque references.
- Fail closed. Never fall back to plaintext silently.
- Delete secrets reliably on account removal.

Non-goals and honest limits:
- No store here protects against **malware running as the same OS user** while the user is logged in. DPAPI CurrentUser, Credential Manager, Secret Service with an unlocked collection, and the macOS file-based keychain with a permissive ACL all release secrets to same-user code. See threat-model T-LOCAL-2.
- Managed memory cannot be fully zeroized (§9).

## 2. Verified platform facts

| Fact | Source |
|---|---|
| `ProtectedData` (DPAPI) is Windows-only and throws `PlatformNotSupportedException` elsewhere. Package `System.Security.Cryptography.ProtectedData`. NuGet latest stable 11.0.1, 10.0.x line latest 10.0.16. | https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.protecteddata ; https://api.nuget.org/v3-flatcontainer/system.security.cryptography.protecteddata/index.json |
| DPAPI: "only a user with logon credentials that match … can decrypt", "usually only … on the computer where the data was encrypted. However, a user with a roaming profile can decrypt the data from another computer". `pOptionalEntropy` must match at decrypt. Output includes a MAC. The prompt-struct flow is deprecated and will be removed April 2027, so never pass a prompt. | https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata |
| DPAPI decryption can fail with "Key not valid for use in specified state" when the profile is not loaded. | ProtectedData page (above) |
| Credential Manager `CREDENTIALW.CredentialBlobSize` max = `CRED_MAX_CREDENTIAL_BLOB_SIZE` **(5*512) = 2560 bytes**. Generic `TargetName` max 32767 chars and case-insensitive. `CRED_MAX_ATTRIBUTES` = 64. Microsoft suggests prefixing the generic target name with the company/service. | https://learn.microsoft.com/en-us/windows/win32/api/wincred/ns-wincred-credentialw |
| `CRED_PERSIST_LOCAL_MACHINE`: persists on this computer, "not visible to logon sessions for this user on other computers". `CRED_PERSIST_ENTERPRISE`: also visible "to logon sessions for this user on other computers" (roams with roaming profiles). `CRED_PERSIST_SESSION`: logon session only. | same |
| `AesGcm` is supported on Windows, Linux and macOS. Nonce: **12 bytes only**. Tag: 12–16 bytes on Windows/Linux, but **16 bytes only on Apple platforms** (CryptoKit). Use `AesGcm.IsSupported` for runtime detection. Since .NET 10, OpenSSL support on macOS is removed, so macOS AES-GCM uses Apple CryptoKit. | https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography ; https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.aesgcm.issupported?view=net-10.0 |
| There is **no Argon2 in .NET 10 BCL**. The `System.Security.Cryptography.Argon2` docs URL returns 404. | https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.argon2?view=net-10.0 (404 on 2026-12-09) |
| RFC 9106 §4: 1st recommended option Argon2id t=1, p=4, m=2 GiB. 2nd recommended option (less memory) **t=3, p=4, m=64 MiB**. 128-bit salt, 256-bit tag. | https://www.rfc-editor.org/rfc/rfc9106.html#section-4 |
| OWASP Password Storage Cheat Sheet Argon2id minimums: m=47104 KiB (46 MiB) t=1 p=1; **m=19456 KiB (19 MiB) t=2 p=1**; m=12288 t=3; m=9216 t=4; m=7168 t=5 (all p=1). | https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html |
| libsodium Argon2id always uses **1 lane** (`argon2id_hash_raw(..., 1U, ...)`). NSec (`NSec.Cryptography` 26.4.0, libsodium 1.0.22) throws if `DegreeOfParallelism != 1`. libsodium presets: Interactive t=2/64 MiB, Moderate t=3/256 MiB, Sensitive t=4/1 GiB. Salt 16 bytes. | https://github.com/jedisct1/libsodium/blob/master/src/libsodium/crypto_pwhash/argon2/pwhash_argon2id.c ; https://github.com/ektrah/nsec/blob/master/src/Cryptography/Argon2id.cs |
| MSAL cross-platform cache = `Microsoft.Identity.Client.Extensions.Msal` (4.93.0, same version as `Microsoft.Identity.Client` 4.93.0). Windows: DPAPI-encrypted file (`ProtectedData.Protect(..., optionalEntropy: null, DataProtectionScope.CurrentUser)`). macOS: Keychain via deprecated `SecKeychainAddGenericPassword`/`SecKeychainFindGenericPassword` (file-based keychain). Linux: libsecret (`libsecret-1.so.0`, `secret_password_store_sync`/`lookup`/`clear`). Plaintext options: `WithUnprotectedFile()` / `WithLinuxUnprotectedFile()` (chmod 600). `MsalCacheHelper.VerifyPersistence()` throws `MsalCachePersistenceException`. A cross-process lock uses `<cache>.lockfile`. | https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/tree/main/src/client/Microsoft.Identity.Client.Extensions.Msal (Storage.cs, Accessors/*, Shared/Mac/SecurityFramework.cs, Shared/Linux/Libsecret.cs, PublicApi/PublicAPI.Shipped.txt); https://learn.microsoft.com/en-us/entra/msal/dotnet/how-to/token-cache-serialization |
| Apple: `SecKeychain*` is deprecated since macOS 10.10. Use the **SecItem** API. SecItem defaults to the file-based keychain. Setting `kSecUseDataProtectionKeychain=true` targets the data protection keychain, which is only available in a user login context. Its access groups come from code-signing **entitlements that must be authorized by a provisioning profile**, which needs an app-like bundle. From macOS 26.4, file-based keychain files may depend on protected entropy files in `/var/db/SystemKeys`. | https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains ; https://developer.apple.com/documentation/security/ksecusedataprotectionkeychain |
| Secret Service spec: collections, a `default` alias, locked items unreadable, prompts shown by the service. "This specification does not mandate any form of access control". `dh-ietf1024-sha256-aes128-cbc-pkcs7` transfer encryption "is not envisioned to withstand man in the middle attacks". | https://specifications.freedesktop.org/secret-service/latest-single |
| "Since KDE Frameworks 5.97.0 KDE Wallet supports org.freedesktop.secrets DBus API". "Plasma 6 uses `ksecretd` as secret service API for `kwallet`", and the wiki tells users to "Enable the Secret Service interface", so Secret Service may be unavailable on Plasma until enabled. Whether KWallet ships an `org.freedesktop.secrets` D-Bus activation file by default is UNVERIFIED (the wiki's enable steps could not be fetched in full). | https://wiki.archlinux.org/title/KDE_Wallet (raw page, fetched 2026-12-09) |
| Secret portal `org.freedesktop.portal.Secret`: `RetrieveSecret(IN h fd, IN a{sv} options, OUT o handle)` "Retrieves a master secret for a sandboxed application"; the secret is "unique per application", written to the fd, opaque (may need a KDF). libsecret ≥ 0.20.0 has a local-file backend for Flatpak that encrypts secrets with the portal-provided key and stores them under `~/.var/app/$APPID/data/keyrings`; Snap support from 0.20.5 (core22+). Known Flatpak issues exist (libsecret #55, #58). | https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.Secret.html ; https://snapcraft.io/docs/how-to-guides/snap-development/use-the-secret-portal/ ; https://gitlab.gnome.org/GNOME/libsecret/-/issues/55 (libsecret version details from secondary sources: UNVERIFIED against libsecret NEWS) |
| libsecret non-variadic API: `gboolean secret_password_storev_sync(const SecretSchema*, GHashTable* attributes, const gchar* collection, const gchar* label, const gchar* password, GCancellable*, GError**)`; `gchar* secret_password_lookupv_sync(const SecretSchema*, GHashTable*, GCancellable*, GError**)` (caller frees with `secret_password_free`); `secret_password_free(gchar*)`: "Clear the memory used by a password, and then free it." `secret_password_store_sync`/`lookup_sync`/`clear_sync` are the variadic (`...`, NULL-terminated attribute list) C forms. | https://gnome.pages.gitlab.gnome.org/libsecret/func.password_storev_sync.html ; https://gnome.pages.gitlab.gnome.org/libsecret/func.password_lookupv_sync.html ; https://gnome.pages.gitlab.gnome.org/libsecret/func.password_free.html |
| Google `FileDataStore` writes `NewtonsoftJsonSerializer` output with `File.WriteAllText`, which is **plaintext JSON**. `IDataStore` = `StoreAsync<T>`, `GetAsync<T>`, `DeleteAsync<T>`, `ClearAsync`. `Google.Apis.Auth` latest 1.79.0. | https://github.com/googleapis/google-api-dotnet-client/blob/main/Src/Support/Google.Apis/Util/Store/FileDataStore.cs ; .../Google.Apis.Core/Util/Store/IDataStore.cs |
| Google desktop OAuth supports optional, recommended DPoP: a proof (ES256, P-256) at code exchange makes the **refresh token** DPoP-bound; access tokens stay `Bearer`; later refreshes need a proof with the same private key; `DPoP-Nonce`/`use_dpop_nonce` handling; store the key "in a way that it cannot be copied off-device" ("TPMs, Secure Enclaves, or other hardware-backed keystores"). | https://developers.google.com/identity/protocols/oauth2/native-app |
| Enterprise State Roaming (now part of Windows settings backup and restore) catalog lists "Web Account Credentials" as backed up. It does not list Credential Manager generic credentials. | https://learn.microsoft.com/en-us/windows/configuration/windows-backup/catalog-esr |
| TN3137: "In macOS 26.4 and later … A keychain file might reference a protected entropy file. To unlock such a keychain you need both the keychain password and the protected entropy file" (stored under `/var/db/SystemKeys`, not API). The file-based keychain is "on the road to deprecation"; some of its APIs are deprecated. SecItem targets it "through a shim" with limitations. | https://developer.apple.com/documentation/technotes/tn3137-on-mac-keychains |
| `SecureString` "shouldn't be used" (DE0001). | https://github.com/dotnet/platform-compat/blob/master/docs/DE0001.md |
| Microsoft RTs "replace themselves with a fresh token upon every use", old RTs are not revoked, and the app should "securely delete the old refresh token". Default RT lifetime: 24 hours for single-page applications, 24 hours for apps using the email one-time-passcode flow, 90 days for all other scenarios (ours). RTs "can be revoked by the sign-in service at any time before their expiration" (e.g. password change, admin reset, user or admin revocation; see the revocation table on the page). | https://learn.microsoft.com/en-us/entra/identity-platform/refresh-tokens |

## 3. What is stored where

| Data | Location | Protection | Notes |
|---|---|---|---|
| Account settings (server, port, TLS mode, username, provider ID, auth profile ID, intervals) | `config/*.json` (versioned) | OS file permissions only | Contains `secretRef` strings (opaque) and never secrets. |
| Message metadata, sync cursors | SQLite | OS file permissions only | Never contains secrets. Never contains `secretRef` values that embed identities (refs are GUID-based). |
| IMAP/POP password or app password | `ISecretStore` kind `password` | OS vault or portable vault | |
| Google OAuth token record (refresh token, access token, expiry, scope, issuer, client ID) | `ISecretStore` kind `oauth-google` via `SecretStoreGoogleDataStore : IDataStore` | OS vault or portable vault | Never `FileDataStore` (Instructions.MD §11). |
| Generic or advanced OAuth token record | `ISecretStore` kind `oauth-generic` | OS vault or portable vault | |
| Microsoft tokens | MSAL token cache, one cache per `(clientId, cloud)` auth profile | MSAL.Extensions storage (§6) or the portable vault through custom serialization | We do not extract or persist MS refresh tokens ourselves (Instructions.MD §11). |
| Advanced-mode user-supplied client secret (if any) | `ISecretStore` kind `client-secret` | OS vault or portable vault | Client ID and endpoints are not secret, so they go in config. |
| Vault master password | **nowhere** | n/a | Instructions.MD §11. |

Plaintext secrets never appear in: JSON config, SQLite, INI, logs, environment variables, crash reports, settings export, or the diagnostic bundle.

## 4. Opaque reference format

```
mmsecret:v1:<backend>:<kind>:<secretId>
```

| Field | Values | Rule |
|---|---|---|
| `v1` | format version | Parser rejects unknown versions (fail closed). |
| `backend` | `wincred`, `dpapi`, `secretsvc`, `secretportal`, `keychain`, `vault`, `msal` | The backend that holds the item. Mismatch with the active backend → `SecretUnavailable` (not "empty"). |
| `kind` | `password`, `oauth-google`, `oauth-generic`, `client-secret`, `msal-account`, `dpop-key` | Kind is checked on read. Asking for a `password` with an `oauth-*` ref is an error. This prevents cross-kind confusion. |
| `secretId` | random 128-bit value, lowercase hex (32 chars) | **Not** derived from email, host or account name. This avoids leaking PII into OS vault UIs and logs, and makes refs unguessable. Bound to `accountId` through metadata (below). |

Each stored item also carries non-secret metadata `{accountId, kind, providerId, authProfileId, createdUtc}`. Every read checks that the requesting `accountId` equals the stored `accountId`. This stops cross-account mixups even if a config file is edited to point account B at account A's ref (threat-model T-XACCT).

For `msal-account`, `secretId` holds MSAL's `HomeAccountId.Identifier`, which is stored in config. The token material stays in the MSAL cache.

Native item naming (not secret, visible in OS UIs):

| Backend | Item identity |
|---|---|
| Windows Credential Manager | `TargetName = "MailMonitor/v1/<kind>/<secretId>"`, `Type = CRED_TYPE_GENERIC`, `Persist = CRED_PERSIST_LOCAL_MACHINE`, `Comment = "MailMonitor credential"` (no PII), `UserName` empty |
| Secret Service | schema `app.mailmonitor.Secret` (final reverse-DNS TBD with app ID), attributes `{ "mm-secret-id": <secretId>, "mm-kind": <kind>, "mm-version": "1" }`, label `MailMonitor credential`, collection = `default` alias |
| macOS Keychain | `kSecClassGenericPassword`, `kSecAttrService = "<bundle-id>.secret.v1"`, `kSecAttrAccount = "<kind>/<secretId>"`, `kSecAttrSynchronizable = false` |

## 5. `ISecretStore` contract

```csharp
public interface ISecretStore
{
    SecretBackendInfo Backend { get; }            // id, persistent?, unlocked?, user-visible description
    Task<SecretStoreHealth> CheckAsync(CancellationToken ct);  // write/read/delete a probe item
    Task<SecretRef> CreateAsync(AccountId owner, SecretKind kind, ReadOnlyMemory<byte> value, CancellationToken ct);
    Task UpdateAsync(SecretRef r, AccountId owner, ReadOnlyMemory<byte> value, CancellationToken ct); // atomic replace
    Task<SecretValue> ReadAsync(SecretRef r, AccountId owner, CancellationToken ct); // SecretValue: IDisposable, zeroes buffer
    Task DeleteAsync(SecretRef r, AccountId owner, CancellationToken ct);            // idempotent
    Task<IReadOnlyList<SecretRef>> ListOwnedAsync(CancellationToken ct);            // for orphan cleanup
}
```

This is a design sketch, not existing code. Rules:
- Values are bytes (UTF-8 for passwords). `SecretValue` exposes `ReadOnlySpan<byte>` and zeroes its pinned buffer on `Dispose` (§9).
- Errors are typed: `SecretStoreUnavailable` (no backend or locked), `SecretNotFound`, `SecretOwnerMismatch`, `SecretCorrupt`, `SecretTooLarge`. **No method returns null or an empty value for an error.**
- Backend selection happens once at startup and is shown in the diagnostics screen. A backend never changes silently. Migration between backends is an explicit user action (§11).
- Every call logs `{operation, kind, backend, result}` and never the value, `secretId` or account email.

## 6. Per-OS backends

### 6.1 Windows (primary platform)

| Option | Pros | Cons | Decision |
|---|---|---|---|
| Credential Manager (`CredWriteW`/`CredReadW`/`CredDeleteW`/`CredFree`, P/Invoke `advapi32.dll`) | OS-managed, user-visible and removable in Control Panel, survives app reinstall | 2560-byte blob limit. `CRED_PERSIST_ENTERPRISE` roams. Any same-user process can `CredRead` | **Default for `password`, `oauth-google`, `oauth-generic`, `client-secret`**. Persist = `CRED_PERSIST_LOCAL_MACHINE` (never ENTERPRISE, because tokens must not roam to other machines). Microsoft documents LOCAL_MACHINE as "not visible to logon sessions for this user on other computers". The ESR/settings-backup catalog lists only "Web Account Credentials", not generic credentials; that `CRED_TYPE_GENERIC` + LOCAL_MACHINE items are never synced by ESR or settings backup is UNVERIFIED (test on an ESR-enabled tenant before release). Even if they were copied, a Google RT whose DPoP key is TPM-held (§6.4) would not be usable on another machine. Enforce `value.Length <= 2560`, otherwise `SecretTooLarge`. Google RT records are small, but the size is checked at runtime anyway. |
| DPAPI CurrentUser file (`ProtectedData.Protect(data, entropy, DataProtectionScope.CurrentUser)`) | No size limit. MAC included. Used by MSAL.Extensions | Roams with roaming profiles. An admin password reset can make data unrecoverable (still UNVERIFIED on 2026-12-09: the CryptProtectData page documents only the logon-credential, same-computer and roaming-profile dependencies, not master-key recovery after a reset; treat loss as possible and recover by re-authentication, §7). Entropy is in our binary, so it only stops casual cross-app `Unprotect` and is no defense against same-user malware | **Used for the MSAL cache (via MSAL.Extensions)** and as the overflow backend `dpapi` for items > 2560 bytes. Files go in `%LOCALAPPDATA%\MailMonitor\secrets\` (Local, not Roaming), written with the atomic-write procedure (§8.5). Entropy = UTF-8 `"MailMonitor/dpapi/v1/" + kind`. |
| `CRED_PERSIST_SESSION` | Not persisted | Lost at logoff | Used only for "don't remember password" sessions, if that feature is added. |

Never use the DPAPI `LocalMachine` scope. Any user on the machine can decrypt it (CryptProtectData remarks).

### 6.2 macOS (secondary)

- Use the **SecItem API** (`SecItemAdd`, `SecItemCopyMatching`, `SecItemUpdate`, `SecItemDelete` from `/System/Library/Frameworks/Security.framework/Security`) through P/Invoke with CoreFoundation dictionaries. Do not use `SecKeychain*`, which is deprecated (TN3137). Exact P/Invoke signatures are to be written and verified against `SecItem.h` in the implementation phase.
- **Signed and notarized release with provisioning profile and `keychain-access-groups` entitlement:** set `kSecUseDataProtectionKeychain = true`. Items are then bound to our team's access group, so other unsigned apps cannot read them silently.
- **Unsigned or ad-hoc-signed dev builds:** the data protection keychain is not available without provisioning-profile-authorized entitlements (TN3137). SecItem falls back to the **file-based login keychain** through a shim, with ACLs tied to the creating app's code signature. Expect access prompts after every rebuild (UNVERIFIED exact prompt behavior for ad-hoc signatures). This is acceptable for development. Release builds must be signed.
- `kSecAttrSynchronizable = false`, so tokens are not synced to iCloud Keychain.
- Accessibility: `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` (data protection keychain only), so background polling works after login and items are not migrated to other devices. UNVERIFIED that this attribute is honored on macOS for generic passwords. Verify during implementation.
- **MSAL on macOS** uses the file-based keychain through deprecated APIs (verified in MSAL source). This is an accepted dependency (Instructions.MD §11 mandates MSAL caching). Track MSAL releases for a SecItem migration.
  - Unsigned or ad-hoc-signed builds: file-based keychain items carry ACLs (TN3137). The exact ACL entry MSAL creates and whether each rebuild of an ad-hoc-signed app triggers an access prompt (or a silent `VerifyPersistence()` failure in background polling) is UNVERIFIED. Requirement: run `VerifyPersistence()` at startup on every macOS build type; on failure, apply §7 (session-only or vault), never plaintext. Release builds are Developer ID-signed so the ACL identity is stable across updates (UNVERIFIED that the ACL survives updates; test).
  - macOS 26.4 protected entropy (TN3137) affects copying keychain *files* to another Mac (both the keychain file and the protected entropy file are needed). In-place use through the keychain APIs is not described as changed; no MSAL impact is expected (UNVERIFIED). Consequence for us: restoring `~/Library/Keychains` from a backup onto a different Mac may not restore MSAL or MailMonitor items; users re-authenticate.

### 6.3 Linux (secondary)

- Use the **Secret Service D-Bus API** (`org.freedesktop.secrets`) through **libsecret** (`libsecret-1.so.0`). **Do not P/Invoke the variadic `secret_password_store_sync`/`lookup_sync`/`clear_sync`** with fixed-arity signatures, as MSAL does: calling a C variadic function through a non-variadic P/Invoke signature is ABI-dependent (UNVERIFIED that it is safe on every target ABI, e.g. Linux arm64; .NET P/Invoke has no portable varargs support). Use the non-variadic `secret_password_storev_sync`, `secret_password_lookupv_sync` and `secret_password_clearv_sync` with a `GHashTable` built through GLib (`g_hash_table_new(g_str_hash, g_str_equal)`, `g_hash_table_insert`, `g_hash_table_unref`). Pass the secret as a pinned, NUL-terminated UTF-8 byte buffer that we zero after the call. Copy the `gchar*` returned by `lookupv_sync` into a pinned byte buffer (never a managed `string`) and release it with `secret_password_free` (clears memory, then frees). `gboolean secret_password_clearv_sync(const SecretSchema*, GHashTable*, GCancellable*, GError**)` (https://gnome.pages.gitlab.gnome.org/libsecret/func.password_clearv_sync.html). The alternative is the managed D-Bus client `Tmds.DBus.Protocol` 0.95.2 (avoids the native dependency, but we would implement the session/transfer-encryption handshake ourselves). **Decision needed** (see §13). Default recommendation: libsecret, for parity with MSAL and less custom crypto.
- Providers: GNOME Keyring, KeePassXC (Secret Service integration), and KWallet ≥ KF 5.97 when its Secret Service interface is enabled. **Plasma 6:** the Secret Service API is provided by `ksecretd`, and the user may need to enable the Secret Service interface first (§2). `CheckAsync` failure on a KDE session shows a specific hint ("enable the Secret Service interface for KDE Wallet in System Settings", wording to be verified against the current Plasma UI) before offering §7 options.
- **Flatpak/Snap:** a sandbox normally has no `org.freedesktop.secrets` access. Path: libsecret's local-file backend, which takes its key from the `org.freedesktop.portal.Secret` portal (`RetrieveSecret`) and stores an encrypted keyring in the app data dir (§2). Treat it as a distinct backend id `secretportal` in the reference format (it is not the user's main keyring, and items do not move with host keyrings). Availability is tested by `CheckAsync` like any backend; known libsecret Flatpak issues mean a failure falls back to §7, never plaintext. The MSAL cache under Flatpak goes through the same MSAL libsecret path; if `VerifyPersistence()` fails, §7 applies.
- **Availability check at startup**: `CheckAsync` writes, reads and deletes a probe item. Failure cases include missing libsecret, no D-Bus session bus (headless, SSH, some Wayland/minimal sessions), a locked collection with the prompt dismissed, or a Flatpak sandbox without portal support. Any of these makes persistent OS storage **unavailable**, and §7 applies.
- Locked collections: a read may trigger an unlock prompt from the provider. Background polling must not loop on prompts. On `Locked`, mark accounts `CredentialsLocked`, pause polling, and show a single notification.
- Same-user readability: the spec mandates no per-app access control. Any same-user process can read unlocked items. Document this.

### 6.4 DPoP key for Google refresh tokens (all OS)

Basis: Google DPoP for desktop apps (§2; oauth-security-checklist §0, T8). Google binds the RT to the key used at code exchange, so the key is as sensitive as the RT and must outlive it.

| Platform | Key store (preferred → fallback) | Notes |
|---|---|---|
| Windows | CNG persisted ECDSA P-256 key in the **Microsoft Platform Crypto Provider** (TPM), `ExportPolicy = None` → **Microsoft Software Key Storage Provider**, `ExportPolicy = None` | .NET: `CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters { Provider = …, ExportPolicy = CngExportPolicies.None, KeyCreationOptions = CngKeyCreationOptions.None })`, then `new ECDsaCng(key)` to sign. Name of the provider constant (`CngProvider.MicrosoftPlatformCryptoProvider`) and TPM P-256 availability on target hardware: UNVERIFIED, check at implementation. Software KSP keys are per-user and DPAPI-protected (UNVERIFIED detail); "non-exportable" there is a policy flag, not hardware isolation. |
| macOS | **Secure Enclave** P-256 key (`SecKeyCreateRandomKey` with `kSecAttrTokenID = kSecAttrTokenIDSecureEnclave`), signed release builds only → software P-256 key stored as a keychain key item with `kSecAttrIsExtractable = false` | Secure Enclave keys need the data protection keychain and therefore provisioning-profile entitlements (TN3137). Exact attribute set and P/Invoke signatures: UNVERIFIED, write against `SecKey.h` in the implementation phase. Unsigned/dev builds use the software fallback. |
| Linux | No portable hardware keystore → software P-256 key (PKCS#8 bytes) stored as its own `ISecretStore` item (kind `dpop-key`) in the same backend as the RT | Binding is then only as strong as the Secret Service/vault. Still useful against RT-only leaks (e.g. an exported token record without the key). TPM2 via `tpm2-tss` is out of scope for phase 1. |
| Portable vault | Software key as vault item kind `dpop-key` | Same caveat. |

Rules:
- One key per Google grant (`accountId` + auth profile), created immediately before the code exchange. Never share keys across accounts or client IDs. Key handle/name is a random ID stored in the token record, not derived from PII.
- The token record (`oauth-google`) stores `{dpopKeyRef, dpopKeyStore, jkt}` (`jkt` = RFC 7638 thumbprint of the public key) so a mismatch is detectable before a refresh.
- `DPoP-Nonce` values are cached **in memory only** per (grant, token endpoint). They are not secret but have no value across restarts; on startup the first refresh may receive `use_dpop_nonce` and retries once.
- **Key loss** (TPM cleared, key container deleted, keychain reset, profile copied to another machine, vault restored without the key item): the RT cannot be used. Map to `ReauthRequired`, delete the orphaned RT, and never retry without a proof. Account removal deletes the key together with the RT (§12).
- Key-store selection is logged (`dpopKeyStore = tpm | ksp | secure-enclave | keychain-sw | secret-store-sw`) without key material.
- Kind `dpop-key` is added to the reference-format kinds (§4).

## 7. Fail-closed behavior

| Situation | Behavior |
|---|---|
| OS backend unavailable at first run | Offer two choices: (a) **session-only** (secrets in memory, re-entered or re-authorized each launch, background monitoring stops after exit), or (b) **create portable vault** (§8). There is no plaintext option. |
| MSAL `VerifyPersistence()` throws `MsalCachePersistenceException` | Do **not** call `WithUnprotectedFile()`/`WithLinuxUnprotectedFile()`. Use either an in-memory MSAL cache (session-only) or custom serialization into the portable vault (`SetBeforeAccess`/`SetAfterAccess` → vault item kind `msal-cache`). |
| OS backend becomes unavailable later (vault locked, D-Bus gone) | Affected accounts go to `CredentialsUnavailable`. Polling for them stops and the user is notified. No retries tighter than the normal schedule. |
| Read returns `SecretCorrupt` or DPAPI `CryptographicException` | Treat it as missing credentials. Prompt for re-entry or re-auth. Never delete the item automatically. Log the category only. |
| Portable mode selected but vault locked | Background monitoring is not possible. The UI says so explicitly (Instructions.MD §11). |

## 8. Portable vault specification (`vault` backend)

Purpose: portable ZIP installs, or systems without an OS vault. **It is not automatically "secure"**: its strength is the master password plus Argon2id cost. Once unlocked, the key lives in process memory, and same-user malware can read it.

### 8.1 Primitives

| Item | Choice | Source/justification |
|---|---|---|
| KDF | Argon2id v1.3 (0x13) | RFC 9106 |
| KDF library | **Decision needed**: `NSec.Cryptography` 26.4.0 (libsodium native, MIT, p fixed at 1) vs `Konscious.Security.Cryptography.Argon2` 1.3.1 (managed, supports p>1; slower and less scrutinized). Recommendation: NSec/libsodium, because it is better reviewed and has a native implementation. | NuGet index, NSec source |
| Default params (libsodium, p=1) | **m = 262144 KiB (256 MiB), t = 3, p = 1** (= libsodium "Moderate"). Unlock is interactive and rare, so the high cost is acceptable. | libsodium presets; exceeds OWASP minimums |
| Floor (low-memory devices, user-selectable) | m = 65536 KiB (64 MiB), t = 3, p = 1. Never below the OWASP minimum m = 19456 KiB, t = 2, p = 1. | OWASP; RFC 9106 2nd option memory/t (lanes differ because of the libsodium limit) |
| Salt | 16 random bytes (`RandomNumberGenerator`) | RFC 9106 (128-bit), libsodium `SALTBYTES` |
| KDF output | 32 bytes = KEK | |
| AEAD | AES-256-GCM, `System.Security.Cryptography.AesGcm`, constructed with an explicit `tagSizeInBytes: 16` (16 is the only size valid on Apple platforms) | cross-platform-cryptography doc |
| Nonce | 12 random bytes per encryption, fresh on every write | AesGcm supports only 12-byte nonces |
| Key hierarchy | KEK (from password) wraps a random 32-byte DEK. The DEK encrypts the payload. A password change re-wraps the DEK only. | |
| Startup check | `if (!AesGcm.IsSupported) → vault unavailable` (fail closed) | IsSupported API |

### 8.2 File format v1 (`secrets.mmvault`, little-endian)

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Magic `4D 4D 56 41 55 4C 54 00` ("MMVAULT\0") |
| 8 | 2 | Format version = 1 |
| 10 | 2 | Flags (0) |
| 12 | 1 | KDF id (1 = Argon2id-1.3) |
| 13 | 4 | m (KiB) |
| 17 | 4 | t |
| 21 | 1 | p |
| 22 | 16 | Salt |
| 38 | 1 | AEAD id (1 = AES-256-GCM) |
| 39 | 8 | Generation counter (u64, incremented on every write) |
| 47 | 16 | Vault ID (random, fixed for vault lifetime) |
| 63 | 12 | DEK-wrap nonce |
| 75 | 32 | Wrapped DEK ciphertext |
| 107 | 16 | DEK-wrap tag |
| 123 | 12 | Payload nonce |
| 135 | 4 | Payload ciphertext length N (u32, ≤ 16 MiB) |
| 139 | N | Payload ciphertext |
| 139+N | 16 | Payload tag |

AAD binding:
- DEK wrap AAD = bytes `[0, 39)` ‖ bytes `[47, 63)`. This covers magic, version, flags, KDF id and params, salt, AEAD id and vault ID, which change only on a password change or never. It deliberately **excludes the generation counter** `[39, 47)`: AEAD decryption requires the same AAD as encryption (RFC 5116 §2.2), so if the wrap AAD included a field changed on every write, every write would have to re-wrap the DEK, which needs the KEK. The KEK is zeroed after unlock (§8.4), so a stale wrap would make the next unlock fail as "wrong password or damaged vault" and the vault would be lost. Tampering with the KDF parameters (for example lowering them) still breaks the unwrap.
- Payload AAD = bytes `[0, 139)`, which includes the generation counter, so the payload is bound to the full header (including generation) and to the wrapped DEK. The generation is therefore authenticated on every write without touching the DEK wrap.
- A normal write copies bytes `[63, 123)` (DEK-wrap nonce, wrapped DEK, tag) unchanged. Only a password change (new salt and/or KDF params, new KEK) re-wraps the DEK with a fresh nonce and the new wrap AAD.

Payload plaintext: UTF-8 JSON `{"v":1,"items":{"<secretId>":{"kind":"password","accountId":"…","createdUtc":"…","value":"<base64>"}}}`. A record-level format is allowed later, with a version bump.

### 8.3 Parsing and validation (fail closed)

1. Check the file size: at most 16 MiB + 139 + 16 bytes.
2. Check that the magic and version are known. Reject unknown versions, and never "best-effort" parse them.
3. Check the KDF params against bounds: t ∈ [1, 10], m ∈ [19456 KiB, 4 GiB], p = 1 for libsodium. Out-of-range values → `SecretCorrupt`. This stops a crafted file from forcing a 1 TiB allocation (DoS) or a trivially weak KDF.
4. Derive the KEK and unwrap the DEK. **A tag failure here = wrong password or tampered header** (indistinguishable by design). Show "wrong password or damaged vault". Rate-limit attempts in the UI with progressive delay. This is not a security boundary for offline attacks.
5. Decrypt the payload. A tag failure with a valid DEK = **corruption or tampering**. Try `secrets.mmvault.bak`, show the user what happened, and never overwrite the `.bak` automatically in this state.
6. Rollback: remember the last seen `generation` and `vaultId` in config (non-secret). A lower generation on load produces a warning ("vault replaced by an older copy"). This is a detection aid only, because an attacker who controls the directory can also edit config.

### 8.4 Key handling

- The KEK is zeroed right after unwrap. This is consistent with §8.2 only because the DEK wrap AAD excludes the generation: normal writes need the DEK alone. A password change re-derives the new KEK from the new password (and verifies the old one by unwrapping). The DEK is kept in a pinned array (`GC.AllocateArray<byte>(32, pinned: true)`) while the vault is unlocked, and zeroed on lock, exit or auto-lock timeout (configurable, default: lock on OS session lock if detectable, otherwise never while background monitoring is active).
- Never store the master password. Never derive it into a reversible form.

### 8.5 Atomic write procedure (shared by vault and DPAPI overflow files)

1. Serialize, then encrypt the payload into a new buffer with a fresh payload nonce and incremented generation (the DEK wrap is copied unchanged, §8.2).
2. Write `secrets.mmvault.tmp-<random>` in the **same directory**, opened with `FileMode.CreateNew`, owner-only permissions (Unix: create with mode 0600. Windows: inherit from a per-user directory under `%LOCALAPPDATA%`, or the portable directory, whose ACL we set at creation). Then `FileStream.Flush(flushToDisk: true)`.
3. Re-read the temp file and verify that it decrypts (catches disk or serialization faults).
4. Replace:
   - Windows: `File.Replace(tmp, dest, dest + ".bak", ignoreMetadataErrors: true)` when `dest` exists, otherwise `File.Move(tmp, dest)`. `File.Replace` throws for cross-volume use, and same-directory placement avoids that.
   - Linux/macOS: `File.Move(tmp, dest, overwrite: true)`, which uses `rename(2)` and is atomic on the same filesystem. Before that, copy the old file to `.bak` (or hard-link it). Atomicity of `rename` is a POSIX property. Durability of the directory entry needs an `fsync` on the directory, which .NET does not expose (UNVERIFIED whether the runtime does it internally; accepted risk).
5. Delete stale `*.tmp-*` files at startup, without reading them.

### 8.6 Portable-mode honesty (UI copy requirement)

The UI must say: encrypted at rest with a password you choose. While unlocked, the key is in memory. Anyone who copies the file can attempt offline password guessing, and the KDF only slows them. Background monitoring requires the vault to stay unlocked.

## 9. Memory hygiene limits

- Use `CryptographicOperations.ZeroMemory(Span<byte>)` (exists in .NET 10: https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cryptographicoperations.zeromemory?view=net-10.0) on every byte buffer that held a secret: decrypted payloads, DEK, KEK, password UTF-8 bytes, and SASL buffers we own.
- Use pinned arrays (`GC.AllocateArray<byte>(n, pinned: true)`) for long-lived keys, so the GC does not leave copies behind during compaction.
- **Strings cannot be zeroed.** Avalonia `TextBox.Text`, MSAL token strings, Google `TokenResponse` strings, MailKit credential strings and JSON (de)serialization all create immutable `string` copies that live until GC and may be paged or appear in crash dumps. We minimize their lifetime and scope. We do **not** claim complete zeroization (Instructions.MD §11).
- Do not use `SecureString` (DE0001).
- Crash dumps: full user-mode dumps contain these strings. Diagnostics export never includes dumps. Whether to opt out of Windows Error Reporting dump collection for the process is to be evaluated (UNVERIFIED API choice).

## 10. MSAL integration

- One `IPublicClientApplication` per auth profile `(clientId, authority/cloud)`. Standard-mode and each advanced-mode client ID get **separate cache files and keychain/keyring entries**, so tokens of different client registrations never mix.
- Storage: `new StorageCreationPropertiesBuilder("msal-<profileHash>.cache", <LocalAppData>/MailMonitor/msal)`, then `.WithMacKeyChain("<bundle-id>.msal", "<profileHash>")` and `.WithLinuxKeyring(schemaName, "default", "MailMonitor Microsoft token cache", new("mm-profile", profileHash), new("mm-version","1"))`, then `.Build()`. Then `MsalCacheHelper.CreateAsync(props)`, `helper.VerifyPersistence()` and `helper.RegisterCache(pca.UserTokenCache)`. Method signatures were verified in `PublicAPI.Shipped.txt`.
- Never call `WithUnprotectedFile`/`WithLinuxUnprotectedFile` (§7).
- Portable-vault mode: no `MsalCacheHelper`. Use `pca.UserTokenCache.SetBeforeAccessAsync` and `SetAfterAccessAsync`, with `SerializeMsalV3`/`DeserializeMsalV3` mapped to vault item kind `msal-cache` (see the MS Learn token-cache serialization page).
- Account binding: config stores the MSAL `HomeAccountId.Identifier` per MailMonitor account. Token acquisition always passes the matching `IAccount`, never "first account in cache".
- Account removal: `await pca.RemoveAsync(account)` for that account only, then verify `GetAccountsAsync()` no longer returns it.
- **Optional WAM broker (Windows only)** via `Microsoft.Identity.Client.Broker` and `.WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows))` plus `.WithParentActivityOrWindow(...)` (required window handle; redirect URI `ms-appx-web://microsoft.aad.brokerplugin/{client_id}` registered under "Mobile and desktop applications"; Windows 10 1703+/Server 2019+; MSAL falls back to the browser elsewhere; Entra ID only, no third-party IdPs) (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam). Storage consequences: WAM "ensures that the refresh tokens are device bound", i.e. the Windows broker keeps the RT, not our store. Whether MSAL's own `UserTokenCache` (and therefore `MsalCacheHelper` files) still holds access tokens, ID tokens and account metadata when the broker is enabled is UNVERIFIED; we keep `MsalCacheHelper` registered in both modes and treat the cache as secret either way. WAM requires an interactive user session: background silent refresh from a non-interactive context (service, scheduled task, `runas`) "will result in errors by design". `RemoveAsync` with the broker removes the account from the app's view; whether it signs the account out of Windows is UNVERIFIED, so the account-removal UI must not promise it. Broker accounts and browser accounts are different auth profiles (different redirect URIs), so they get separate cache files (rule above). Decision on enabling WAM by default is owned by the Microsoft auth doc.

## 11. Google token storage

- Implement `SecretStoreGoogleDataStore : Google.Apis.Util.Store.IDataStore`. Keys map to `mmsecret` refs with kind `oauth-google`. The value is the serialized `TokenResponse` plus `{issuer:"https://accounts.google.com", clientId, scopes, accountId}`.
- `StoreAsync` uses `UpdateAsync` (atomic replace), so after a refresh only the newest RT exists (T4 in the checklist).
- Size guard: if the record exceeds 2560 bytes on Windows Credential Manager, use the `dpapi` overflow backend automatically. This is an OS-protected backend with no plaintext, so it is not a silent downgrade. Log the backend choice.
- On removal: revoke the token at Google's revocation endpoint (best effort, endpoint per the provider registry), then delete locally whatever the revocation result.

## 12. Deletion on account removal

Order (each step idempotent, failures reported and not swallowed):
1. Stop polling. Cancel in-flight operations for the account.
2. Optional, user-confirmed: revoke remote grant (Google revoke). For Microsoft, tell the user how to remove app consent, because there is no client-side RT revocation endpoint for public clients (UNVERIFIED that none exists; check in the auth doc).
3. Delete every `ISecretStore` item whose metadata `accountId` matches, using `ListOwnedAsync` and not just the refs in config.
4. MSAL: `RemoveAsync(account)`. Google: delete the DPoP key (§6.4) after the RT.
5. Delete SQLite rows for the account.
6. Remove the account from config (atomic config write).
7. Run orphan sweep: `ListOwnedAsync()` minus refs in config, then offer deletion (never automatic for items of unknown accounts, because they might belong to a second profile).

"Delete all local data" also deletes MSAL cache files and keychain/keyring entries, DPoP keys (CNG key containers, keychain/Secure Enclave keys, `dpop-key` items), `secrets.mmvault` plus `.bak`, and the DPAPI overflow directory.

## 13. Decisions needed

1. Argon2id library: NSec (libsodium, p=1) vs Konscious (managed, p≥1). Recommendation: NSec.
2. Linux transport: libsecret P/Invoke of the non-variadic `*v_sync` functions plus GLib `GHashTable` (native dependency `libsecret-1-0`) vs `Tmds.DBus.Protocol` managed client. Recommendation: libsecret (also gives the Flatpak/Snap portal backend).
6. DPoP key store fallbacks (§6.4): accept software keys on Windows (KSP) and Linux, or require TPM/Secure Enclave and otherwise skip DPoP? Recommendation: accept software fallback and log it; Google DPoP is optional, and a software-bound RT is no weaker than an unbound one.
3. Windows default: Credential Manager (recommended) vs DPAPI files for everything.
4. macOS release signing with provisioning profile and keychain access group. This is required for the data protection keychain, so the macOS packaging doc must confirm it.
5. Default Argon2id memory (256 MiB vs 64 MiB) on low-RAM devices.

## 14. Tests

| Test | Type |
|---|---|
| Round-trip create/read/update/delete per backend, including the >2560-byte Windows overflow | Integration per OS (CI matrix) |
| `SecretOwnerMismatch` when account B reads A's ref | Unit |
| Unknown ref version, backend mismatch, or kind mismatch → typed error, not empty | Unit |
| Linux without D-Bus session (container) → `SecretStoreUnavailable`. Setup offers session-only or vault. No plaintext file created anywhere (filesystem diff) | Integration |
| MSAL `VerifyPersistence` failure injected → no `*.plaintext` cache file created | Integration |
| Vault: known-answer test for Argon2id with **p = 1** vectors. The RFC 9106 §5.3 Argon2id vectors use "Parallelism: 4 lanes", an 8-byte Secret and 12-byte Associated data, which libsodium (1 lane, no secret/AD inputs) and NSec (`DegreeOfParallelism != 1` throws) cannot run. Use libsodium's own Argon2id test vectors (https://github.com/jedisct1/libsodium/blob/master/test/default/pwhash_argon2id.c and `.exp`) or vectors generated offline with the reference implementation (https://github.com/P-H-C/phc-winner-argon2) at p=1 without K/X, committed as fixtures with the generation command. If Konscious (p>1, secret/AD support UNVERIFIED) is chosen instead, also run RFC 9106 §5.3. | Unit |
| Vault: write N times without re-entering the password, then lock and unlock → succeeds (guards the DEK-wrap AAD/generation rule, §8.2) | Unit |
| DPoP key: delete the key after a successful grant → next refresh yields `ReauthRequired`, no unbound refresh request (§6.4) | Unit |
| Vault: flip each header byte → unwrap fails. Flip a payload byte → `SecretCorrupt` and `.bak` recovery offered | Unit (exhaustive over header) |
| Vault: KDF params out of bounds → rejected before any allocation | Unit |
| Vault: kill process at each step of the atomic write (fault injection) → either the old or the new vault is readable | Integration |
| Vault: nonce uniqueness across 10k writes | Unit |
| Canary secrets never appear in config JSON, SQLite file bytes, logs or diagnostic export | Integration |
| Account removal leaves zero owned items (`ListOwnedAsync`) and no MSAL account | Integration |
