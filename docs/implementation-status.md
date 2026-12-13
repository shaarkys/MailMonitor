# Implementation status

Status date: 2026-12-13. This document records what is actually implemented and tested. It is authoritative over
[backlog.md](backlog.md), which lists planned work. Update it after every change that alters what works.

Legend: **Implemented** = code complete for the listed scope and covered by automated tests. **Partial** = works for the
listed scope, with the listed gaps. **Not started** = only contracts or design documents exist.
"Tested" always means automated unit or headless UI tests on Windows; nothing here has been tested against a real mail
server, on Linux or on macOS.

## Phase 3 to 5 integration (2026-12-13, uncommitted)

| Area | Status | Notes |
| --- | --- | --- |
| Microsoft sign-in (MSAL, WAM or system browser) | Implemented (runtime-unverified) | `MailMonitor.Authentication`: `OAuthTokenService` as `IAccessTokenProvider`, MSAL client per registration, protected token cache (fails closed), XOAUTH2 for `outlook.office365.com` IMAP/POP3. Desktop: parent window handle from the active Avalonia window, wizard page "Sign in" (IMAP recommended, POP3 alternative, Graph hidden), connection test and folders with the token, identity binding (`ProviderAccountId`; an identity already used by another account is refused). **Never run against a real Microsoft account.** The build ships no client ID, so sign-in needs a registration ([authentication/developer-setup.md](authentication/developer-setup.md)); without one the wizard explains this and links to the Advanced settings. |
| Google sign-in (RFC 8252 loopback + PKCE) | Implemented (runtime-unverified) | `MailMonitor.Authentication.Google`. The Gmail API provider does not exist yet, so Gmail OAuth is offered only for IMAP/POP in Advanced mode (own registration) after an explicit full-mailbox (`https://mail.google.com/`) confirmation; standard Gmail uses app-password IMAP. The authorization URL is opened only after its host is checked against the registration. **Never run against a real Google account.** |
| Settings > Advanced: OAuth registrations | Implemented | Lists built-in, release-file, developer-file and user registrations with their source, whether a client ID is set (8-character prefix only) and the sign-in host. Add, edit and remove user registrations (Microsoft, Google, generic https endpoints) with localized validation; the registry reloads without restart. A Google desktop client secret goes to the secret store, never to `settings.json`. Removing a registration in use asks for confirmation. Generic providers can be saved but this build cannot sign in with them. |
| Accounts window sign-in state | Implemented | Badges "Sign-in needed" / "Password missing"; Connection card with Sign in / Sign in again, Sign out (revocation explained per provider, warning when another account shares the identity), registration in use and sign-in host. Sign-out disables the account. |
| PopMan and Thunderbird import | Implemented (synthetic fixtures only) | Infrastructure import service plus the desktop import window: discovery list and Browse, preview with per-item warnings (no passwords imported, plaintext upgraded to TLS, rules in simulation, sign-in needed, duplicates), apply through the shared configuration write gate, result summary and "Open Accounts". Not verified with files from a genuine PopMan 1.3.18 or a real Thunderbird profile (B4). |
| MailKit 5.1.0, bounded POP3 `TOP`, POP3 deletion re-verification, Microsoft host detection | Implemented | Fake-server and unit tests only. |
| Message window, per-account view settings, monitor all folders | Implemented (runtime-unverified) | Headless tests and screenshots only. |

Screenshots: `tests/MailMonitor.Desktop.Tests/Headless/IntegrationScreenshotTests.cs` (wizard OAuth pages, OAuth
registrations, import pages, Accounts window badges) render with `MAILMONITOR_SCREENSHOTS=1`.

Review fixes (2026-12-13): folders that leave the monitored set (settings changed, "all folders" turned off, folder
deleted on the server) are retired from the cache on the next synchronization (`IMailboxCache.RetainScopesAsync`), so
their messages leave the account, Flat and All-accounts views and the unread counts; message windows of a removed account
close; a queued interactive sign-in resumes on the caller's (UI) thread; `RulesFileName` values with trailing dots or
spaces, empty segments or `~` (8.3 names) are refused and the deny-list is also applied to the normalized path; a
re-import recognizes identical existing rules even when the import ledger could not be written; the link Open button
in the message side panel no longer clips; sizes keep number and unit together; OAuth editor errors are shown next to
Save; the Accounts window labels read "Sign-in method" and "Sign-in status".

Verification (2026-12-13, Windows 11, .NET SDK 10.0.405, own `--artifacts-path`):

- `dotnet build MailMonitor.slnx --no-incremental`: succeeded, 0 warnings, 0 errors.
- `dotnet test --solution MailMonitor.slnx`: 1827 tests, 1777 passed, 0 failed, 50 skipped. Per project: Core 429,
  Security 323, Infrastructure 417, Provider 106, Authentication 92, Authentication.Google 90, Desktop 370 (320 passed,
  50 skipped: opt-in screenshot renders and the icon generator). With `MAILMONITOR_SCREENSHOTS=1` the desktop project ran
  369 passed, 1 skipped (icon generator), and the renders were inspected.
- Orchestrator re-run after the final fixes (Czech "Velikost" column header widened to 100, D3 recorded as decided):
  `dotnet build MailMonitor.slnx` 0 warnings, 0 errors; `dotnet test --solution MailMonitor.slnx` with
  `MAILMONITOR_SCREENSHOTS=1`: 1827 tests, 1826 passed, 0 failed, 1 skipped (icon generator). Portable `--demo` launch
  stayed up for 15 s and wrote settings and cache with no secrets in `settings.json`; the log was still empty when the
  process was stopped, so log cleanliness was not confirmed in that run.
- Not run: real mail servers, real Microsoft or Google accounts, Linux, macOS, clicking through the running app.

## Verification after the Phase 2 review fixes (2026-12-10)

Fixes for the Phase 2 + UI review findings (certificate-detail spoofing, POP3 poison header and unconfirmed listing
state, IMAP QRESYNC resync pruning, IDLE watchdog per refresh round, POP3 `RETR` byte limit, Microsoft-host password
refusal, Enter in the password box, message-list column fitting, toolbar labels at the default width, empty state,
Diagnostics localization and layout, wizard host/protocol switching and label alignment, docs). Run on Windows 11
with .NET SDK 10.0.405 and its own `--artifacts-path`:

- `dotnet build MailMonitor.slnx --no-incremental`: succeeded, 0 warnings, 0 errors.
- `dotnet test --solution MailMonitor.slnx`: 1336 tests, 1304 passed, 0 failed, 32 skipped (opt-in screenshots and
  icon generator). Per project: Core 375, Security 323, Infrastructure 281, Provider 97, Desktop 260 (228 passed,
  32 skipped). With `MAILMONITOR_SCREENSHOTS=1` the desktop project ran 259 passed, 1 skipped (icon generator), and
  the renders were inspected.
- Not run: real mail servers, Linux, macOS, a manual launch of the app.

## Verification baseline (Phase 2 integration, 2026-12-10)

Run on Windows 11 with .NET SDK 10.0.405, each command with its own `--artifacts-path`:

- `dotnet build MailMonitor.slnx --no-incremental`: succeeded, 0 warnings, 0 errors.
- `dotnet test --solution MailMonitor.slnx`: 1276 tests, 1244 passed, 0 failed, 32 skipped. Per project:
  `MailMonitor.Core.Tests` 375, `MailMonitor.Security.Tests` 307, `MailMonitor.Infrastructure.Tests` 279,
  `MailMonitor.Provider.Tests` 75, `MailMonitor.Desktop.Tests` 240 (208 passed, 32 skipped). The skipped tests are the
  opt-in screenshot renders (`MAILMONITOR_SCREENSHOTS=1`) and the icon generator (`MAILMONITOR_GENERATE_ICON=1`); with
  `MAILMONITOR_SCREENSHOTS=1` all screenshot tests also passed.
- Portable demo launch (`MailMonitor.exe --demo` with `portable.flag` next to the executable, stopped after about 12 s):
  the log shows start-up, demo seeding and three successful synchronizations, with no warnings or errors.

**No Phase 2 code has been run against a real mail server.** IMAP/POP3 behaviour is tested only against the in-process
fake servers in `tests/MailMonitor.Provider.Tests/FakeServers` (also linked into the desktop tests); account discovery is
tested only with fake HTTP and DNS answers.

## Verification baseline (Phase 1)

Run on Windows 11 with .NET SDK 10.0.405:

- `dotnet build MailMonitor.slnx` (run 2026-12-10): succeeded, 0 warnings, 0 errors (warnings are errors).
- `dotnet test --solution MailMonitor.slnx` (run 2026-12-10): 922 tests, 922 passed, 0 failed, 0 skipped.
  Per project: `MailMonitor.Core.Tests` 370, `MailMonitor.Security.Tests` 307, `MailMonitor.Infrastructure.Tests` 127,
  `MailMonitor.Desktop.Tests` 118 (including Avalonia headless window tests).
- `SyncCoordinatorTests` (55 tests) was additionally run 20 times in a row: 20 of 20 runs passed. Its background-loop
  tests advance the fake clock only after the worker's timer is registered.

The desktop app has not been exercised by a manual, scripted end-to-end test in this baseline; the headless tests cover
window construction, layout persistence and view-model behaviour.

## Phase 1 items (backlog numbering)

| # | Item | Status | Notes |
| --- | --- | --- | --- |
| 1.1 | Solution, build settings, central packages | Implemented | `MailMonitor.slnx`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`. |
| 1.2 | Core domain model and contracts | Implemented | `src/MailMonitor.Core`, `src/MailMonitor.Application/Abstractions`. Contract notes in [architecture/provider-contract.md](architecture/provider-contract.md). |
| 1.3 | Versioned JSON configuration store | Implemented | Atomic write with `.bak`; corrupt file is quarantined and the backup is **written back** so later loads and saves keep the accounts; refuses newer schema; drops client secrets. All load-modify-save sequences share one process-wide `ConfigurationWriteGate`. |
| 1.4 | SQLite metadata cache | Implemented | Schema migrations, parameterized SQL, cursor and changes in one transaction, `Partial` never removes, notification ledger, retention cleanup, rebuild on corruption. Sorting in SQL by received time, subject, sender address and size. |
| 1.5 | Logging | Implemented | Serilog rolling file sink with `RedactingTextFormatter`. Redaction covers authorization headers, cookies, token/key/password/session parameters and e-mail addresses including internationalized ones. Quoted cookie values and several cookies on one line are redacted to the end of the line; JSON cookie properties and camelCase names (`accessToken`, `sessionId`, `apiKey`, ...) are covered in `key=value`, `key: value` and JSON form. No unredacted Debug provider and no Avalonia `LogToTrace`; Avalonia warnings go through `AvaloniaLogSink` to the redacting file log without property values. |
| 1.6 | Secret store | Partial | `OsSecretStore`: Windows DPAPI (current user) implemented and tested; macOS Keychain and Linux Secret Service code paths exist but are untested. Fails closed, never falls back to plaintext. |
| 1.7 | Mock mail provider | Implemented | Deterministic synthetic accounts, folders and messages; simulated network, authentication, throttling and ambiguous failures. |
| 1.8 | Application services | Implemented | Account service (validation codes, cleanup steps), provider registry (instances keyed by connection settings, handed out as leases; a replaced or released instance is disposed only after its last lease ends), sync coordinator (per-account workers, bounded concurrency, backoff with jitter, `Retry-After` clamped to 6 h, persisted backoff across restarts and across disable/enable, per-scope initial-listing marker, cleanup of data written by a cycle running during account removal), message operation service (`Ambiguous` for destructive operations with unknown outcome), notification coordinator. |
| 1.9 | Avalonia shell, MVVM, DI | Implemented | Generic host composition root, single-instance guard, SQLite initialization off the UI thread. |
| 1.10 | Main window | Partial | Navigation tree, message grid, plain-text preview, toolbar, status bar, search, column chooser, layout persistence (kept unchanged when the window was never shown). Cache-backed sorting for Received, Subject, Sender address and Size; the other columns sort only the loaded rows (newest 5000). |
| 1.11 | Localization and themes | Implemented | English and Czech resources with key/placeholder parity tests; provider error categories, validation errors and cleanup steps are localized; light, dark and system themes. |
| 1.12 | Safe plain-text extraction and links | Implemented | `SafeMessageReader`, HTML reduced to text, blocked URI schemes, attachment name sanitizing and risk classification. |
| 1.13 | Portable mode and data paths | Implemented | Per-user paths on Windows/Linux/macOS (Linux/macOS untested at runtime). Portable directories get a protected owner-only DACL on Windows (read back after setting) and mode 0700 on Unix. Fail closed: if the DACL cannot be applied or verified (access denied, missing privilege, I/O error, FAT/FAT32/exFAT volume), the app shows a localized error window, writes no log file and exits with code 2 ([configuration.md §2.2](architecture/configuration.md#22-portable-mode)). Tested with an injected failing ACL step and on NTFS; a real FAT/exFAT drive, a network share and the error window itself are **not** tested. |
| 1.14 | Unit tests | Implemented | See verification baseline. |
| 1.15 | Repository documentation | Implemented | |
| 1.16 | This document | Implemented | |
| 1.17 | Git repository | Blocked | Owner action. |

## Phase 2 items (backlog numbering)

| # | Item | Status | Notes |
| --- | --- | --- | --- |
| 2.1 | IMAP provider (MailKit) | Partial | Implemented and tested against the fake IMAP server: implicit TLS or mandatory STARTTLS, UID + UIDVALIDITY keys, CONDSTORE/QRESYNC, IDLE on a separate connection with polling fallback, special-use folders, MOVE/UIDPLUS-based Trash and `UID EXPUNGE` only. Not validated against Gmail, Outlook/Exchange, Dovecot or other real servers. `PolicyBlocked` detection relies on known `[ALERT]` texts. |
| 2.2 | POP3 provider (MailKit) | Partial | UIDL keys (header-hash keys without UIDL), TOP for headers with a byte limit, deletion confirmed only after QUIT and a verifying session; `Pending` deletions after LOGIN-DELAY are re-verified on the next successful syncs. Fake-server tests only. |
| 2.3 | Password / app-password authentication via `ISecretStore` | Implemented | Credentials only after TLS is established. The wizard and the accounts window store passwords only through `IAccountService.SetPasswordAsync`, and both fail closed (nothing is saved) when the secret store is unavailable or locked. |
| 2.4 | Account wizard with presets and autoconfiguration | Implemented (runtime-unverified) | `AccountWizardWindow`: address and privacy note (ISPDB opt-in, off by default), discovery with progress and cancel, results with the recognized provider, alternatives, recommended/unverified badges, Microsoft/Google OAuth sign-in (see the Phase 3 to 5 section; disabled with an explanation when no client ID is configured), app-password route and confirmed help link, manual settings (TLS/STARTTLS only), in-memory connection test, IMAP folder choice, finish with rollback. Reachable from File > Add account (Ctrl+N), the empty state and the Accounts window. Discovery has not contacted real autoconfig servers or DNS; no SRV lookup and no TLS probing ([autoconfig.md §8](providers/autoconfig.md)). |
| 2.5 | Connection test and account diagnostics | Implemented (runtime-unverified) | `IConnectionTester` runs the test on a throw-away provider; a typed password lives only in a single-secret in-memory store for the duration of the test. Results show capabilities and derived limitations or a localized category; a TLS failure shows subject, issuer, validity and SHA-256 fingerprint and offers no override. The Accounts window offers Test connection, Change password and (IMAP) monitored-folder editing; switching Read-only to Manage needs a confirmation. Diagnostics shows live capabilities and the rejected certificate of the last TLS failure when the stored (length-limited) detail still contains it. |
| 2.6 | Background polling per account | Implemented | Sync coordinator from Phase 1; IMAP IDLE push is used while the account has no failures. Fake-server tests only. |
| 2.7 | Safe preview and `.eml` on demand | Implemented (runtime-unverified) | Same bounded (10 MB) download path for all providers; the end-to-end test syncs a real message from the fake IMAP server. POP3 previews say that the whole message is downloaded (up to 10 MB). |
| 2.8 | Message management with truthful states | Implemented | Commands follow provider capabilities: POP3 has no read state, flags or Trash (with protocol-specific reasons); IMAP without MOVE/UIDPLUS (or without a Trash folder) cannot move to Trash; "Delete permanently" (Shift+Delete) exists only for providers with `PermanentDelete` and accounts in Manage mode, with a confirmation that names the accounts and says it is irreversible. Status tooltips explain Ambiguous and Rejected outcomes. |
| 2.9 | Integration tests against local servers | Partial | In-process fake IMAP/POP3 servers with test-time certificates (no Docker on the development machine, so no GreenMail/Testcontainers). The desktop tests include a headless end-to-end run of the wizard against the fake IMAP server (manual settings, test, folders, finish, then a real synchronization of the saved account). |

Screenshots of every wizard page (English dark, Czech light and more), the TLS-error and POP3-warning pages, the
accounts window with a tested IMAP account and the new confirmations are rendered by
`tests/MailMonitor.Desktop.Tests/Headless/WizardScreenshotTests.cs` with headless Skia when `MAILMONITOR_SCREENSHOTS=1`.

## Features beyond the Phase 1 list that already exist

| Feature | Status | Notes |
| --- | --- | --- |
| System tray | Partial | Tray icon with Open, Refresh all, Pause/Resume and Exit; close-to-tray, minimize-to-tray and start minimized. Windows only verified through code review and headless tests, not by manual testing. |
| Notifications | Partial | In-app notifications through `NotificationCoordinator` (de-duplication ledger, do-not-disturb, initial-sync suppression, detail hiding). **No OS toast notifications** yet. |
| Rules engine | Partial | `RuleEvaluator` and `RuleValidator` in Core with tests. Not yet wired into the sync pipeline or the UI. |
| Diagnostics window | Implemented | Account status with localized error category and sanitized detail; copied report is redacted and replaces user-profile paths with `%APPDATA%`-style placeholders. |

## Not started

- Microsoft Graph and Gmail API providers (Phases 3 and 4). OAuth sign-in for IMAP/POP3 exists (see above); Graph is hidden in the wizard.
- Validation of the IMAP/POP3 providers and of account discovery against real servers, DNS and autoconfig hosts.
- Auto-start (`IAutoStartService` has no implementation).
- OS-level notifications (Windows toast).
- Installer, portable ZIP, signing, auto-update.
- Runtime verification on Linux and macOS.

## Known limitations and risks

- A full resynchronization after `CursorInvalid` is treated as a new initial listing, so re-keyed messages are not
  announced. A message arriving exactly during such a reset is usually not announced either
  ([provider-contract.md §4.4](architecture/provider-contract.md#44-initial-sync-and-notifications)).
- A UI path holding a stale account snapshot can still make the provider registry build a short-lived instance for the
  old connection settings until the snapshot is refreshed; no instance is disposed while a lease on it is open.
- Account error actions in the main window (sign in again, check certificate) are not offered yet; only the localized
  category is shown. The Accounts window's Test connection and Change password cover the same need manually.
- The wizard accepts IPv4 literals and single-label intranet host names in manual settings (the certificate must still
  match); IPv6 literals are rejected.
- Folder editing in the Accounts window needs a successful connection test first (the folder list comes from the server).
- The last-error text kept for Diagnostics is limited to 300 characters. The certificate detail starts with the
  fingerprint and validity, so truncation cuts only the issuer/subject names (tested); a very long policy-error reason
  could still push the fingerprint out.
- IMAP without CONDSTORE: if the cache fails to commit a snapshot, a read/flag change seen in that round is not
  re-reported until restart (accepted risk, [provider-contract.md §4.5](architecture/provider-contract.md#45-providers-without-server-side-change-tracking)).
- OAuth sign-in (Microsoft and Google) and the token refresh, sign-out and revocation paths are tested only with fakes;
  no real identity server has been contacted. Interactive sign-in from the Accounts window or wizard has not been tried
  on a real desktop.
- Diagnostics shows a "next scheduled" time for a disabled account that failed before it was disabled (it is the kept
  retry-not-before time, not an actual schedule). Cosmetic; to be clarified in the UI.
- Cookie/Set-Cookie redaction removes everything to the end of the line, so unrelated fields after a cookie on the same
  log line are also hidden. Deliberate over-redaction; logs never contain raw HTTP headers today.
- Final Phase 1 acceptance (2026-12-10): fresh independent review verdict **ship**; lead re-verification: build 0
  warnings, 922/922 tests, `SyncCoordinatorTests` 10/10 repeated runs, demo-mode launch with no warnings/errors and no
  e-mail addresses in the log, single-instance activation, portable data folders owner-only (protected DACL).
