# Implementation status

Status date: 2026-12-10. This document records what is actually implemented and tested. It is authoritative over
[backlog.md](backlog.md), which lists planned work. Update it after every change that alters what works.

Legend: **Implemented** = code complete for the Phase 1 scope and covered by automated tests. **Partial** = works for the
listed scope, with the listed gaps. **Not started** = only contracts or design documents exist.
"Tested" always means automated unit or headless UI tests on Windows; nothing here has been tested against a real mail
server, on Linux or on macOS.

## Verification baseline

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

## Features beyond the Phase 1 list that already exist

| Feature | Status | Notes |
| --- | --- | --- |
| System tray | Partial | Tray icon with Open, Refresh all, Pause/Resume and Exit; close-to-tray, minimize-to-tray and start minimized. Windows only verified through code review and headless tests, not by manual testing. |
| Notifications | Partial | In-app notifications through `NotificationCoordinator` (de-duplication ledger, do-not-disturb, initial-sync suppression, detail hiding). **No OS toast notifications** yet. |
| Rules engine | Partial | `RuleEvaluator` and `RuleValidator` in Core with tests. Not yet wired into the sync pipeline or the UI. |
| Diagnostics window | Implemented | Account status with localized error category and sanitized detail; copied report is redacted and replaces user-profile paths with `%APPDATA%`-style placeholders. |

## Not started

- Real providers (IMAP, POP3, Microsoft Graph, Gmail API) and OAuth sign-in.
- Auto-start (`IAutoStartService` has no implementation).
- OS-level notifications (Windows toast).
- PopMan settings import.
- Installer, portable ZIP, signing, auto-update.
- Runtime verification on Linux and macOS.

## Known limitations and risks

- A full resynchronization after `CursorInvalid` is treated as a new initial listing, so re-keyed messages are not
  announced. A message arriving exactly during such a reset is usually not announced either
  ([provider-contract.md §4.4](architecture/provider-contract.md#44-initial-sync-and-notifications)).
- A UI path holding a stale account snapshot can still make the provider registry build a short-lived instance for the
  old connection settings until the snapshot is refreshed; no instance is disposed while a lease on it is open.
- Account error actions (sign in again, check certificate) are not offered yet; only the localized category is shown.
- Diagnostics shows a "next scheduled" time for a disabled account that failed before it was disabled (it is the kept
  retry-not-before time, not an actual schedule). Cosmetic; to be clarified in the UI.
- Cookie/Set-Cookie redaction removes everything to the end of the line, so unrelated fields after a cookie on the same
  log line are also hidden. Deliberate over-redaction; logs never contain raw HTTP headers today.
- Final Phase 1 acceptance (2026-12-10): fresh independent review verdict **ship**; lead re-verification: build 0
  warnings, 922/922 tests, `SyncCoordinatorTests` 10/10 repeated runs, demo-mode launch with no warnings/errors and no
  e-mail addresses in the log, single-instance activation, portable data folders owner-only (protected DACL).
