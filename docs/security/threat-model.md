# MailMonitor Threat Model (STRIDE)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: Phase 0 baseline, 2026-12-09. Review at every phase gate and whenever a provider, protocol, import format or update mechanism is added.
Related: [oauth-security-checklist.md](oauth-security-checklist.md) (IDs A*, R*, M*, T*, S*, L*), [credential-storage.md](credential-storage.md). Spec basis: Instructions.MD §8.6, §10–§16, §18 (Security tests).

## 1. System summary and trust boundaries

MailMonitor is a per-user desktop process (Avalonia UI plus background scheduler). It connects directly to mail servers (IMAP/POP3 over TLS, Microsoft Graph, Gmail API) and to OAuth authorization servers. It has no intermediary cloud backend.

```
 [User] --UI--> [MailMonitor process] --TLS--> [Mail servers / Graph / Gmail API]   (TB1: network)
                     |   |  \--HTTPS--> [OAuth AS: Microsoft, Google, custom]        (TB1)
                     |   |  <--http loopback 127.0.0.1:ephemeral-- [System browser]   (TB2: local IPC)
                     |   +--> [OS secret store / portable vault]                     (TB3: OS vault)
                     +--> [config JSON, SQLite, logs]  (TB4: user profile filesystem)
 Imports: PopMan.ini, rule files, presets, autoconfig responses  (TB5: untrusted input)
 Updates: update metadata + packages                              (TB6: supply chain)
 Email content: headers, bodies, MIME, attachments                (TB7: untrusted content)
```

### Assets

| ID | Asset | Sensitivity |
|---|---|---|
| AS-1 | Mail passwords / app passwords | Critical |
| AS-2 | OAuth refresh tokens, MSAL cache | Critical |
| AS-3 | OAuth access tokens, authorization codes, PKCE verifiers, state | High (short-lived) |
| AS-4 | Mailbox integrity (messages not wrongly deleted or moved) | High |
| AS-5 | Message metadata cache (subjects, senders, timestamps) in SQLite | Medium–High (privacy) |
| AS-6 | Config (servers, rules, account list) | Medium |
| AS-7 | User's machine integrity (no code execution from mail or imports) | Critical |
| AS-8 | User privacy (read receipts, tracking, IP exposure) | Medium |

### Attacker classes and scope

| ID | Attacker | In scope? |
|---|---|---|
| AT-1 | Network attacker (passive/active MITM, malicious Wi-Fi, DNS spoofing) | Yes |
| AT-2 | Malicious or compromised mail server | Yes (cannot protect mailbox content it controls, but must protect the client and other accounts) |
| AT-3 | Malicious email sender (content-level) | Yes |
| AT-4 | Other local user on the same machine (non-admin) | Yes |
| AT-5 | Other local process as the **same user** (malware) | **Boundary**: out of scope for confidentiality of secrets while the session is active (no OS store prevents it). In scope only for things we can cheaply prevent: loopback port squatting, plaintext on disk, secrets in logs. |
| AT-6 | Local administrator / root, kernel malware, physical access to an unlocked session | Out of scope |
| AT-7 | Malicious import file (PopMan.ini, rule export, preset file) supplied via social engineering | Yes |
| AT-8 | Malicious or compromised update or preset distribution channel | Yes |
| AT-9 | Malicious OAuth AS configured via advanced mode, or a mix-up attacker | Yes |
| AT-10 | Malicious autoconfig / SRV / Autodiscover responder | Yes |

## 2. Threat catalogue

Each entry lists STRIDE category, asset, threat, mitigation, residual risk and test. "TEST:" items map to Instructions.MD §18 Security tests.

### 2.1 Local attackers (AT-4, AT-5)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-LOCAL-1 | I | AS-1, AS-2, AS-5, AS-6 | Another OS user reads our config, SQLite, logs or secrets. | Secrets only in per-user OS stores (DPAPI CurrentUser, Credential Manager LOCAL_MACHINE persist per user, Secret Service, Keychain) or the encrypted vault (credential-storage.md). Data directories live under per-user profile paths (`%LOCALAPPDATA%`, `$XDG_DATA_HOME`, `~/Library/Application Support`). On Unix, create them with mode 0700 and files with 0600. Never use DPAPI `LocalMachine`. | Portable mode applies an owner-only DACL (Windows) or 0700 (Unix) and refuses to start when that protection cannot be applied or verified, for example on FAT/exFAT removable media ([configuration.md §2.2](../architecture/configuration.md#22-portable-mode)). Metadata in SQLite is not encrypted (Instructions.MD §13). | Integration: created files and directories have owner-only permissions (Unix mode check, Windows ACL check). |
| T-LOCAL-2 | I | AS-1, AS-2 | Same-user malware reads secrets through OS store APIs, process memory, or by injecting into our process. | **Out of scope** (documented). Reduce exposure: no plaintext on disk, short secret lifetime in memory, zero byte buffers, no secrets in logs or dumps exports. On macOS release builds, the data protection keychain with an access group means other apps cannot silently read items. | High while logged in. This is the same for every desktop mail client. State it in the user-facing security docs. | n/a (documented boundary). Canary test for disk/log leakage. |
| T-LOCAL-3 | T | AS-6, AS-4 | A local attacker edits config or rule files to add destructive rules, or to point an account's `secretRef` at another account's secret. | Owner-only permissions (T-LOCAL-1). Secret reads verify the stored `accountId` (credential-storage §4). Changing an account's host invalidates the OAuth binding (checklist T3). Config schema validation runs on load. | Same-user attacker (AT-5) can still edit. Out of scope. | Unit: tampered ref → `SecretOwnerMismatch`. |
| T-LOCAL-4 | E/S | AS-3 | Loopback **port squatting**, or a local process racing our OAuth callback listener to capture the authorization code. | Bind `127.0.0.1` port 0 (OS-chosen ephemeral) with `ExclusiveAddressUse` on Windows (RFC 8252 App. B.3). On Unix, RFC 8252 App. B.5 says not to set `SO_REUSEADDR`/`SO_REUSEPORT`, but the .NET runtime sets `SO_REUSEADDR` inside every TCP `Bind` (`SystemNative_Bind`, https://github.com/dotnet/runtime/blob/main/src/native/libs/System.Native/pal_networking.c). We never set `SO_REUSEPORT`, clear `SO_REUSEADDR` after bind where possible, and verify the raw socket state (checklist R4). PKCE S256 means a stolen code is useless without the in-memory verifier. One-time state. The listener closes immediately after the callback. MSAL notes the same PKCE rationale. | A same-user process could read the verifier from memory (AT-5, out of scope). On Unix, if `SO_REUSEADDR` cannot be cleared after bind, this is an accepted deviation from RFC 8252 App. B.5 (checklist R4). | Checklist R3, R4, R8 tests. |
| T-LOCAL-5 | S/D | AS-3 | Malicious web page in the user's browser sends forged requests to the loopback callback (CSRF, or DoS by consuming the pending flow). | State must match a pending request. Invalid requests do not consume it. Strict request parsing with size and time limits. No CORS headers. A static response with `Content-Security-Policy: default-src 'none'`. | Minimal. | Checklist R5, R8. |

### 2.2 Malicious email content (AT-3)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-MAIL-1 | E | AS-7 | HTML/JS/ActiveX/macros in a message execute in the preview. | Default preview is **plain text** (Instructions.MD §8.6). HTML is converted to text with an established parser (library choice owned by the preview doc). The optional formatted view shows only a rebuilt page in an isolated component (T-MAIL-8). Attachments are never executed or auto-opened. | Parser bugs (memory-safe managed code reduces impact). | TEST: corpus of malicious HTML (script, `javascript:`, `<object>`, `<meta refresh>`, CSS expressions) → output is text only, with no network and no process spawn. |
| T-MAIL-2 | I | AS-8 | Tracking pixels, remote images, fonts or CSS leak open-time and IP. | No remote fetch from message content, including in background processing, except pictures the user asked for (T-MAIL-9). The HTML-to-text converter must not resolve URLs. A network guard in tests asserts zero outbound connections during preview. | None in plain-text mode. Formatted view: T-MAIL-8. | TEST: preview with remote image/CSS/font references → 0 outbound requests (mock HTTP handler). |
| T-MAIL-3 | S | AS-7, AS-1 | Misleading links: display text differs from the href. **IDN homographs** (e.g. Cyrillic "а" in `pаypal.com`). **Bidi overrides** (U+202E RLO, U+202D LRO, U+2066–U+2069 isolates, U+200E/F marks) that reverse displayed text or filename extensions (`invoice[RLO]fdp.exe` shows as `invoiceexe.pdf`). Dangerous schemes (`file:`, `javascript:`, `data:`, `ms-*:`, `search-ms:`, custom protocol handlers). | Links are never auto-opened. Clicking shows a confirmation with the **actual URL**: host shown as punycode (A-label, via `System.Globalization.IdnMapping.GetAscii`) whenever it contains non-ASCII characters, mixed-script warning, bidi and control characters replaced with visible escapes (`\u202E`). The user can turn the question off for links **without** a warning (`confirmOpenLinks`; the link list still shows the real host); links with a warning always ask. Scheme allowlist is `http` and `https` only, everything else blocked (Instructions.MD §8.6). Open via the OS default browser only. Apply the same bidi/control-character neutralization to subjects, sender display names and attachment names in all lists. | Confusables within one script (e.g. `rn` vs `m`) are not detected. The user decides. | TEST: fixtures with RLO in subject/filename, IDN homograph hosts, `javascript:`/`file:` links → escaped display, blocked schemes, punycode shown. |
| T-MAIL-4 | D | AS-7 | **MIME bombs**: deep nesting, huge part counts, giant headers, base64 decompression amplification, pathological encodings, oversized messages. | Hard limits applied **before and during** parsing: max fetched size for preview (default 2 MiB, configurable), max MIME depth (default 32), max parts (default 1000), max header block size (default 256 KiB), max decoded text length for preview, and a per-message processing timeout with cancellation. Prefer fetching only `BODYSTRUCTURE` and headers (`TOP` for POP3), which matches the monitor-not-download design. MimeKit parser limit options: UNVERIFIED which limits `MimeKit.ParserOptions` exposes in 5.x (verify in the protocol doc), so we enforce limits in our own wrapper as well. | Parser CPU spikes inside limits. | TEST: synthetic nested-multipart (depth 10k), 100k parts, 50 MB header, base64 bomb → bounded memory/time, error shown, app responsive. |
| T-MAIL-5 | T/E | AS-7 | **Malformed attachments**, or path traversal in filenames (`../../`, absolute paths, `C:\`, UNC `\\server\`, `:` alternate data streams, reserved device names `CON`, `NUL`, `COM1`, trailing dots/spaces, overlong names, RFC 2231/2047-encoded traversal). | Save-attachment, if implemented, always goes through a user-chosen folder dialog. The filename is sanitized: decode, take `Path.GetFileName`, strip control/bidi characters, replace `<>:"/\|?*`, reject reserved names, trim trailing dots and spaces, cap at 200 chars, and never overwrite silently. Then confirm the final path is inside the chosen directory (`Path.GetFullPath` prefix check). Never open attachments automatically. Mark saved files with OS quarantine/Mark-of-the-Web (Windows `Zone.Identifier` ADS, macOS `com.apple.quarantine`). Implementation detail is UNVERIFIED for cross-platform APIs, so it is a decision for the attachment feature. | Users can still open a malicious file themselves. | TEST: filename corpus (`..\..\x.exe`, `/etc/passwd`, `CON.txt`, `a:b`, RLO names, 2231-encoded `..%2F`) → sanitized names that stay inside the target dir. |
| T-MAIL-6 | S | AS-4 | Spoofed sender headers trick the user or rules (e.g. a "From: bank" message whitelisted by a rule). | Display the raw address next to the display name. Rules that match sender are documented as matching **unauthenticated** header data. Optionally surface `Authentication-Results` from the user's own provider (feature decision). | Header spoofing is inherent to email. | Unit: display shows the address part. |
| T-MAIL-7 | D | AS-5 | Header injection into our SQLite or UI (NUL bytes, huge subjects, invalid UTF-8). | Normalize/replace invalid sequences, truncate stored fields (subject 1 KiB, address lists 4 KiB), use parameterized SQL (T-DB-1). | None significant. | Unit: invalid UTF-8 or NUL in headers stored safely. |
| T-MAIL-8 | E/I/S/D | AS-7, AS-8 | The optional **formatted view** runs scripts, reaches the network, hides the target of a link or stalls the preview. | [ADR 0017](../adr/0017-formatted-message-view.md): off by default; page rebuilt from an allowlist with a content security policy; WebView2 in its own processes with scripts off, no reachable network address, private mode and every navigation cancelled; links hold only a random index and pass the T-MAIL-3 check; size and time limits; falls back to text when anything fails. | Browser engine vulnerabilities; styles can place a link over unrelated text (tooltip and question show the real address); crash dumps of the component. | `FormattedMessageTests`; manual check with a local server (ADR 0017). |
| T-MAIL-9 | I/S/D | AS-7, AS-8 | Loading **pictures from the internet** tells the sender that a message was opened, or is misused to reach devices in the local network or to exhaust memory. | [ADR 0018](../adr/0018-remote-pictures.md): off by default, per message or by a setting with a warning, never automatic in junk folders; downloaded by the application over https, public addresses only (checked at connection time), redirects checked, no cookies or referrer, limits on size, time and number; the view stays offline. | The sender learns the time and IP address once the user allows it; tracking pictures without a declared size are not recognized. | `RemotePictureLoaderTests`, `FormattedPreviewTests`. |

### 2.3 Network / malicious server (AT-1, AT-2)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-NET-1 | I/T | AS-1, AS-3 | **STARTTLS stripping** (MITM removes the `STARTTLS` capability) or **TLS downgrade** to cleartext. | Implicit TLS by default (993/995, RFC 8314 §3). STARTTLS is mandatory when configured. No credentials before TLS (RFC 8314 §5.2). Never fall back silently (Instructions.MD §10). Missing capability → hard error. | User explicitly configures "no TLS" (allowed only with warning, RFC 8314 §5.2 MAY plus MUST warn). | TEST: proxy that strips STARTTLS / forces plaintext → abort, no `LOGIN`/`AUTH` bytes on the wire. Checklist S4. |
| T-NET-2 | S | AS-1, AS-2 | Invalid certificate (self-signed, expired, wrong host, untrusted root) accepted. | Default `SslStream` validation. No global bypass. No click-through for existing accounts. Enterprise CAs via the OS trust store. Pinning only at setup, per account (RFC 8314 §5.4). | Compromised public CA (mitigated by OS revocation, otherwise accepted). | TEST: invalid certs, hostname mismatch → rejected. Checklist S3, S5, S6. |
| T-NET-3 | T | AS-1 | TLS < 1.2 or weak ciphers. | Minimum TLS 1.2 (RFC 8314 §5, RFC 8996). Ciphers come from the OS. | Old OS crypto stacks. | TEST: TLS 1.0/1.1-only server refused. |
| T-NET-4 | T | AS-3, AS-4 | STARTTLS command/response injection (plaintext buffered before the handshake and processed after). | Library behavior (MailKit) plus regression test. Discard pre-handshake buffer. | Library regressions. | Checklist S10. |
| T-NET-5 | I | AS-1 | A malicious server harvests passwords via `LOGIN`/`USER/PASS`, or downgrades auth mechanisms. | For OAuth accounts, never send a password. The token-to-host binding (checklist T1/T3) stops a token being sent to a non-provider host. For password accounts, the password goes only to the user-configured host after TLS validation. Do not auto-select `PLAIN`/`LOGIN` if the user picked a stronger mechanism. A stored password stays bound to the host it was entered for: editing the host requires a newly typed password before testing or saving (`AccountConnectionPolicy`). | A server the user configured can always see the password it is given. | Unit: OAuth account never emits `LOGIN`. |
| T-NET-6 | D | AS-7 | A malicious server sends endless literals, huge responses, slow-loris behavior, or a giant `LIST`/UIDL. | Per-operation timeouts, read size caps, max message count per sync, cancellation, and backoff with caps (no unbounded retries). | Resource use within limits. | Integration: hostile mock server → bounded resources, account marked in error. |
| T-NET-7 | I | AS-3 | Token sent to the wrong resource (counterfeit RS, misconfigured host). | Checklist T1/T3. A grant's `resourceHosts` is fixed by the registry for standard providers. | Advanced mode: a user who configures a malicious AS and host deliberately. | Checklist T1 test. |

### 2.4 Autoconfig / discovery (AT-10)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-AUTOCONF-1 | S/I | AS-1, AS-2 | A malicious autoconfig (Thunderbird-style ISPDB/`autoconfig.<domain>`, Autodiscover, SRV) response points the account at an attacker host, offers plaintext, or offers a custom OAuth AS. | Autoconfig runs only at setup, over HTTPS only (no HTTP autoconfig fetch). Results are **proposals** shown to the user, with hosts outside the email's domain highlighted (RFC 8314 §5.1, SRV target check). Non-TLS options are dropped. **Autoconfig can never introduce an OAuth provider or client ID**: OAuth providers come only from the signed built-in registry or explicit advanced-mode entry. Cap response size (64 KiB) and parse XML with DTD processing disabled (`DtdProcessing.Prohibit`, `XmlResolver = null`) to prevent XXE and billion-laughs. | A user accepting a cross-domain host for a domain they do not recognize. | TEST: fixtures with external entities, 10 MB body, http-only URLs, cross-domain hosts, OAuth hints → XXE blocked, size rejected, http dropped, cross-domain flagged, OAuth ignored. |
| T-AUTOCONF-2 | T | AS-6 | Ongoing SRV/autoconfig consultation silently changes servers later. | Persist settings at setup. Never re-resolve per connection (RFC 8314 §5.1 MUST NOT for unsigned SRV). Re-checks only notify. | None. | Unit: connection path never calls discovery. |

### 2.5 OAuth-specific (AT-9, AT-1, AT-5)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-OAUTH-1 | S | AS-3 | Mix-up attack across Microsoft/Google/custom ASes. | Checklist M1–M4 (stored issuer tuple, RFC 9207 `iss` for Google, distinct redirect path per provider, MSAL per-authority instances). | Custom ASes without `iss` rely on distinct redirect URIs (weaker per RFC 9700 §4.4.2.2). | Checklist M tests. |
| T-OAUTH-2 | S/E | AS-3 | Code injection or CSRF on the callback. | PKCE S256 plus one-time state (A5–A10). | None known. | Checklist A10. |
| T-OAUTH-3 | S | AS-2 | Wrong-account binding: the browser is signed into a different account, so tokens land on the wrong MailMonitor account. | `login_hint`. Post-flow identity check: mismatch → discard (checklist B3). MSAL calls always pass the bound `IAccount`. | User consents with the wrong identity and accepts the mismatch prompt. | Checklist B3 test. |
| T-OAUTH-4 | I | AS-2, AS-3 | Token leakage via logs, crash dumps, exceptions, diagnostics export, settings export, clipboard. | Redaction at source (checklist L1/L2). No token or password display or copy UI. Settings export excludes secrets by default (Instructions.MD §13). An optional "export with credentials" is out of scope for phase 1, and if added later must be encrypted with the vault format. Diagnostics export contains no dumps. | Full memory dumps collected by OS crash reporting (AT-6-like). | TEST: canary secrets absent from logs, export bundles and exception messages. |
| T-OAUTH-5 | I | AS-3 | Stolen bearer access/refresh tokens replayed from another machine. | Tokens only in OS stores. **Google refresh tokens are DPoP-bound** to a non-exportable ES256 key (checklist §0, T8; https://developers.google.com/identity/protocols/oauth2/native-app), so a copied Google RT is useless without the key. Microsoft on Windows: optional WAM broker gives device-bound RTs (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam). Short AT lifetime (provider-controlled). User-facing "sign out / revoke" guidance. | **Accepted**: Google access tokens stay bearer tokens even with DPoP. Microsoft tokens are bearer tokens outside WAM (no DPoP in Entra discovery, 2026-12-09). Microsoft does not revoke used RTs (MS-RT). Where the DPoP key falls back to a software key, the Google RT binding is only as strong as the OS secret store. | Registry review item. |
| T-OAUTH-6 | E | AS-4 | Scope creep: management scopes requested when only monitoring is needed. | Separate read-only and manage scopes where the API distinguishes them (Graph `Mail.Read` vs `Mail.ReadWrite`, Gmail API scopes per registry). Escalation is explicit (Instructions.MD §10). IMAP/POP scopes are full-mailbox, so read-only is enforced locally (T-RULE-3). | IMAP/POP tokens are powerful if stolen. | Registry snapshot test. |
| T-OAUTH-7 | S | AS-2 | Advanced mode: a user is socially engineered into pasting a malicious client ID or endpoints. | Advanced mode is hidden behind an explicit toggle with a warning. Endpoints must be HTTPS. Issuer/discovery consistency is checked. A summary screen shows the AS host and the exact resource hosts that will receive tokens. Standard-provider resource hosts (`*.office365.com`, `*.gmail.com`, `graph.microsoft.com`, `gmail.googleapis.com`) are rejected for custom-AS grants, so tokens from a custom AS cannot reach them. | A determined user can still configure an attacker AS for a generic server. | Unit: advanced profile with a custom AS plus `imap.gmail.com` host → rejected. |
| T-OAUTH-8 | R | AS-4 | Repudiation and auditing: user disputes that a rule deleted mail. | Local, non-secret audit log of destructive operations: account, message ID hash, rule ID, timestamp. Retention is configurable. | Local log is editable by the same user. | Unit: delete action writes an audit record. |

### 2.6 Imports, rules, presets (AT-7, AT-8)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-IMPORT-1 | T/D/E | AS-6, AS-7 | **Malicious PopMan.ini**: huge file, odd encodings, injected hostnames, ports out of range, values with control characters or bidi, paths pointing elsewhere, entries crafted to overwrite existing accounts. | Parse as **data only**. Size cap (e.g. 4 MiB). Encoding detection limited to verified legacy encodings. Strict per-field validation (host = IDN-normalized hostname or IP, port 1–65535, enums whitelisted). Unknown keys go to the compatibility report. No path dereferencing besides user-selected rule files. Import preview plus explicit confirm. Duplicates offer merge/skip/replace with replace requiring confirmation (Instructions.MD §12). The source is opened read-only and never modified. | User approves a bad but valid server. | TEST: fuzzed and synthetic INI fixtures (no real user files committed) → no crash, invalid values reported, nothing written before confirm. |
| T-IMPORT-2 | I | AS-1 | Credential handling during import: legacy password decoding becomes a credential-dumping tool, or plaintext gets staged on disk. | Default settings-only import. Password migration only if the PopMan format is verified, lawful and user-approved per account. The decoded value goes directly to `ISecretStore`, never to temp files, logs or the report. No general recovery utility (Instructions.MD §12). | Plaintext transiently in memory (credential-storage §9). | TEST: migration report and logs contain no canary password. |
| T-RULE-1 | D | AS-7 | **ReDoS** in imported or user-authored regex rules. | Use `RegexOptions.NonBacktracking` where the pattern is compatible (available since .NET 7), otherwise a mandatory `matchTimeout` (e.g. 100 ms per evaluation) via the `Regex` constructor. Cap pattern length (1 KiB) and input length per match (subject and headers truncated). A timed-out rule is disabled and the user notified. Precompile and cache. | Patterns that need backtracking features still cost up to the timeout. | TEST: `(a+)+$` against 50k `a`s → completes within the timeout, rule disabled. |
| T-RULE-2 | T | AS-4 | **Destructive imported rules** (delete-all, wrong condition interpretation) wipe a mailbox. | Imported destructive rules are **disabled until reviewed** (Instructions.MD §12). Unsupported conditions are never reinterpreted silently. A dry-run preview shows matched messages before enabling. Delete prefers move-to-trash where the protocol supports it (POP3 has no trash, so a warning is shown). A rate guard pauses a rule that matches more than N% of a mailbox in one run and asks for confirmation. | User enables a harmful rule after review. | TEST: imported `delete if subject contains ""` → disabled. Dry-run shows count. Mass-delete guard trips. |
| T-RULE-3 | E | AS-4 | Read-only mode bypass: an IMAP/POP token or password grants full mailbox rights. | Read-only mode is enforced in the local command layer. The protocol adapter refuses `STORE \Deleted`, `EXPUNGE`, `MOVE`, `DELE`, and Graph/Gmail mutating calls when the account is read-only. One central gate, unit-tested per adapter. | Bugs in the gate. | Unit: each adapter in read-only mode throws on every mutating call. |
| T-PRESET-1 | T/S | AS-1, AS-2 | **Malicious preset or provider-registry update** (changed hosts, disabled TLS, swapped OAuth endpoints or client IDs). | Phase 1: presets and the OAuth registry are compiled into the signed app and change only via app update. If remote preset updates are added later, they need detached signatures (e.g. Ed25519/ECDSA) with a key pinned in the app, a monotonic version (anti-rollback), schema validation, and the rule that presets may never lower TLS requirements or modify the OAuth registry. Existing accounts never change automatically, only by user-acknowledged updates. | Compromise of the signing key. | TEST: tampered or unsigned preset rejected. An older-version preset rejected. A preset with `tls: none` rejected. |

### 2.7 Data layer and cross-account (internal)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-DB-1 | T/I | AS-5 | **SQLite injection** through message fields, folder names, rule text, or imported values. | Parameterized commands only (`SqliteCommand.Parameters`). No string-concatenated SQL. Analyzers flag string interpolation into `CommandText` (CA2100). Identifiers (table/column names) are never user-derived. | None if the rule is followed. | TEST: subjects/folders like `'); DROP TABLE messages;--` stored and read back verbatim. CA2100 enabled as an error. |
| T-DB-2 | D | AS-5 | Corrupted or maliciously crafted DB file (local attacker or disk fault). | `PRAGMA integrity_check` on startup failure. The cache is rebuildable from the server (Instructions.MD §13). Schema versioning. | Same-user tampering (out of scope). | TEST: corrupted DB → rebuild path, no crash. |
| T-XACCT-1 | T/E | AS-4, AS-2 | **Cross-account operation mixup**: a delete or move issued with account A's connection for message IDs from account B (UID reuse across accounts or folders, stale UIDVALIDITY), or a token or password of A used for B. | Every operation carries a typed `(AccountId, FolderId, UidValidity, Uid)` or a provider message ID with account scope. The adapter asserts that the connection's AccountId equals the operation's AccountId. IMAP checks UIDVALIDITY before destructive commands and aborts on mismatch. POP3 deletes by UIDL, re-verified in the same session (never by message number from an earlier session). Secrets are read with an owner check (credential-storage §4). Tokens are bound to account, protocol and host (checklist T1). | Bugs in mapping layers. | TEST: issue a delete with A's operation on B's session → throws before the network write. UIDVALIDITY change → abort. POP3 renumbering → delete skipped. |
| T-XACCT-2 | I | AS-5 | UI shows account A's message preview under account B (cache key collision). | Cache keys include AccountId. Preview cache is in-memory and per account. | Low. | Unit: identical UIDs in two accounts are isolated. |

### 2.8 Update supply chain (AT-8)

| ID | STRIDE | Asset | Threat | Mitigation | Residual risk | Test |
|---|---|---|---|---|---|---|
| T-UPD-1 | T/E | AS-7 | Malicious update package, MITM on the update feed, **downgrade** to a vulnerable version, or a compromised build pipeline. | No auto-updater (Instructions.MD §16 defers it); the update check only reads version numbers and notes over HTTPS, never offers an older version, and opens a page address built from the compiled-in project URL. Release pipeline: built only on GitHub-hosted runners from a tag on `main`, actions pinned to commit hashes, only the publishing job can write; there is no code signing yet, so only marked unsigned previews are published, with SHA-256 checksums ([releasing.md](../deployment/releasing.md)). Later updater: an established framework only, HTTPS, **signed metadata and artifacts** verified against pinned keys, monotonic version (anti-downgrade), never executing an unverified download. Windows Authenticode plus macOS notarization of releases. Reproducible-ish CI with locked dependencies (`packages.lock.json`), NuGet source mapping, signed-package verification where available, SBOM. | Compromise of the signing key or CI. | TEST (when implemented): tampered artifact, invalid signature, older version → all rejected. |
| T-UPD-2 | T | AS-7 | Dependency confusion or typosquatting in NuGet. | NuGet `packageSourceMapping`, lock files, Dependabot-style review, and a minimal dependency set (the Instructions.MD dependency rules). | Upstream package compromise. | CI: restore with `--locked-mode`. |

## 3. Residual risk register (accepted)

| ID | Risk | Rationale |
|---|---|---|
| RR-1 | Same-user malware can obtain secrets while the user is logged in. | No OS store on any platform prevents this. Industry-standard boundary. |
| RR-2 | Access tokens (Google and Microsoft) and Microsoft refresh tokens outside WAM are not sender-constrained. | Google binds only refresh tokens with DPoP; access tokens stay `Bearer`. Entra advertises no DPoP (2026-12-09). Google RTs are DPoP-bound (not a residual risk unless the key falls back to software). |
| RR-3 | IMAP/POP OAuth scopes grant full mailbox access. Read-only is local only. | Provider scope design (MS-XOAUTH, GOOG-XOAUTH). |
| RR-4 | Managed strings with secrets cannot be zeroed. | .NET runtime limitation. Minimized, not eliminated. |
| RR-5 | SQLite metadata is unencrypted. | Instructions.MD §13 (evaluate optional DB encryption later). Users are told. |
| RR-6 | MSAL on macOS uses the deprecated file-based keychain API. | Mandated MSAL cache usage. Track upstream. |
| RR-7 | Portable vault is exposed to offline guessing if copied. | Argon2id cost plus a user-chosen password. Documented. |

## 4. What end users cannot avoid (document in user docs)

- **Google**: unverified-app warnings until the OAuth app passes Google verification. Restricted scopes (`https://mail.google.com/`, Gmail API mail scopes) may require a security assessment. Workspace admins can block third-party apps. (Details owned by the Google auth doc. Requirements there must be verified separately.)
- **Microsoft**: work/school tenants may require **admin consent**. Conditional Access, MFA, compliant-device policies, and disabled IMAP/POP at tenant or mailbox level all apply. Personal accounts may need the user to enable IMAP/POP. (Details owned by the Microsoft auth doc.)
- **Linux**: a Secret Service provider must be installed and unlocked. On KDE Plasma 6 the user may have to enable the Secret Service interface for KWallet (`ksecretd`) first (credential-storage.md §6.3). Otherwise the user must choose session-only or the portable vault.
- **macOS**: keychain access prompts on unsigned or dev builds.
- **Portable mode**: background monitoring needs the vault to stay unlocked.

## 5. Test traceability (Instructions.MD §18 Security tests)

| §18 item | Threat IDs | Checklist IDs |
|---|---|---|
| Invalid TLS certificates / hostname mismatches | T-NET-2 | S3, S5 |
| Unauthorized protocol downgrades | T-NET-1, T-NET-3 | S1, S2, S4 |
| OAuth state mismatch / callback replay | T-OAUTH-2, T-LOCAL-5 | A10, R5, R8 |
| Unsafe URL schemes | T-MAIL-3 | B1 |
| Malicious HTML emails / remote tracking pixels | T-MAIL-1, T-MAIL-2, T-MAIL-8, T-MAIL-9 | — |
| Oversized MIME / malformed attachments / path traversal | T-MAIL-4, T-MAIL-5 | — |
| Database injection | T-DB-1 | — |
| ReDoS | T-RULE-1 | — |
| Secret exposure in logs | T-OAUTH-4 | L1, L2 |
| Credential-vault failures / tampered vaults | credential-storage §7, §8 | — |
| Malicious configuration import | T-IMPORT-1, T-AUTOCONF-1, T-PRESET-1 | — |
| Unauthorized cross-account operations | T-XACCT-1, T-XACCT-2 | T1, T3 |

## 6. Sources

RFC 9700, RFC 8252, RFC 7636, RFC 9207, RFC 8314, RFC 8996, RFC 9106 (rfc-editor.org, fetched 2026-12-09). Google and Microsoft OIDC discovery documents (fetched 2026-12-09). Microsoft Learn: MSAL.NET web browsers, redirect URI limitations, refresh tokens, Exchange OAuth for IMAP/POP, cross-platform cryptography, ProtectedData, CREDENTIALW, CryptProtectData. Apple TN3137. freedesktop Secret Service spec. Google native-app OAuth and XOAUTH2 docs. Full URLs are in [oauth-security-checklist.md §0](oauth-security-checklist.md) and [credential-storage.md §2](credential-storage.md).

Items marked UNVERIFIED in this document: MimeKit 5.x parser limit options. Cross-platform Mark-of-the-Web APIs. Exact Google/Microsoft verification and consent requirements (owned by the provider docs). Effect of clearing `SO_REUSEADDR` after bind on Linux/macOS bind-conflict checks (checklist R4). PoP access-token acceptance by Exchange IMAP/POP via WAM.
