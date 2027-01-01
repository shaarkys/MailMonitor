# Implementation backlog

Status date: 2026-12-13. Phases follow [Instructions.MD](../Instructions.MD) §21. This backlog lists **planned work**. What is actually implemented and tested is recorded in [implementation-status.md](implementation-status.md); when the two disagree, the status document wins and this backlog must be corrected.

**Since 2026-12-29 the program is written in Rust** ([ADR 0019](adr/0019-rust-version.md)). The phases below were written for the .NET version; finished items
are kept as history and name its libraries. What works now, and what has to be tested, is in the status document.

Legend:

- **Priority:** P0 = needed before the phase can close; P1 = needed for the first production release; P2 = valuable, can follow.
- **State:** Done, In progress, Planned, Blocked, Deferred.
- **AC** = acceptance criteria. Every item also implies the general definition of done in [AGENTS.md](../AGENTS.md) §10 (zero warnings, tests including failure paths, docs updated).

## Phase overview

| Phase | Goal | State |
| --- | --- | --- |
| 0 | Research and architecture | **Done** (ADRs for the open decisions still to be written) |
| 1 | Application foundation with mock provider | **Done** (accepted 2026-12-10, commit 41c1d5e) |
| 2 | Generic IMAP and POP3 providers | **Done** (2.1 to 2.8; in daily use by the owner with IMAP, POP3 and Gmail over IMAP; systematic tests against real servers open, B5) |
| 3 | Microsoft integration (MSAL, Graph) | **In progress** (OAuth sign-in work started 2026-12-13; release blocked by B1 and B6) |
| 4 | Google integration (Gmail API) | **In progress** (OAuth sign-in work started 2026-12-13; release blocked by B2 and B7) |
| 5 | Settings import | **Done** for PopMan and Thunderbird |
| 6 | Background operation and rules | **In progress** (rules 6.3 to 6.5 implemented 2026-12-14, tested with the mock provider and fakes only. Native OS notifications 6.2 and 6.7 open) |
| 7 | Production hardening and Windows packaging | **In progress** (installer, portable ZIP and release workflow 2026-12-24, first preview v0.1.0-beta.1 published; signing blocked by B3) |
| 8 | Linux and macOS | Planned |
| 9 | Optional enhancements | Deferred |

## External blockers and prerequisites

| ID | Blocker | Needed for | Owner | Notes |
| --- | --- | --- | --- | --- |
| B1 | Microsoft Entra app registration (project-owned, multitenant + personal accounts) | Phase 3 standard mode | Project owner | Done 2026-12-25: the owner's registration is the repository variable `OAUTH_MICROSOFT_CLIENT_ID`, used from the next preview on. Builds from source still need their own ([authentication/microsoft.md](authentication/microsoft.md) §3). |
| B2 | Google Cloud project and Desktop OAuth client | Phase 4 standard mode | Project owner | Developers use a Testing or Personal-audience project ([authentication/google.md](authentication/google.md) §5.2). Test-user grants expire after 7 days. |
| B3 | Code signing | Stable releases, SmartScreen, updates installed from inside the app | Project owner | SignPath Foundation declined on 2026-12-24 (too little public visibility yet); the owner does not pursue it. Other ways: Microsoft Store (MSIX) or a purchased certificate ([ADR 0013](adr/0013-packaging-and-updates.md)). macOS signing and notarization (Apple Developer ID) in Phase 8. |
| B5 | Dedicated test mail accounts (IMAP/POP3 servers, Outlook.com, Microsoft 365 test tenant, Gmail/Workspace test accounts) | Phases 2 to 4 validation | Project owner | Never use production mailboxes for unattended destructive tests. Local servers (GreenMail via Testcontainers) cover most of Phase 2. |
| B6 | Microsoft publisher verification (legal entity, AI Cloud Partner Program account, verified domain) | "Verified" label; sign-in to many work and school accounts without administrator approval | Project owner | Previews ship unverified (owner's decision, 2026-12-25). Not possible with a personal tenant. [authentication/microsoft.md](authentication/microsoft.md) §6.1. |
| B7 | Google brand and restricted-scope verification, privacy policy on a verified domain, likely CASA security assessment (annual) | Public release of Gmail standard mode | Project owner | [authentication/google.md](authentication/google.md) §5.3. CASA applicability for a backend-less client is UNVERIFIED. |
| B8 | Final product name, homepage domain, support and security contact | Registrations (B1, B2, B6, B7), SECURITY.md, packaging identity | Project owner | Name and repository decided 2026-12-24 (MailMonitor, github.com/shaarkys/MailMonitor); a support contact is open. |
| B9 | ~~Final application license and contribution terms~~ | Any public distribution | Project owner | **Decided 2026-12-23: MIT**, contributions under the same license. A DCO or CLA was not requested; still possible later. |
| B10 | Real Linux and macOS test machines (or CI runners) | Phase 8 | Project owner | No platform may be claimed supported without native testing. |

## Open decisions

Decisions recommended in the research but not yet confirmed by the owner. Each accepted decision becomes an ADR in `docs/adr/`.

| ID | Decision | Recommendation (source) | Blocks |
| --- | --- | --- | --- |
| D1 | Microsoft.Extensions / Data.Sqlite / ProtectedData line | 10.0.x LTS train ([dependencies.md](architecture/dependencies.md) §5). Applied in `Directory.Packages.props`; record the ADR. | Phase 1 (applied) |
| D2 | Message list control | Deprecated MIT `Avalonia.Controls.DataGrid` behind an abstraction; track the FOSS Avalonia Table control | Phase 1 main window |
| D3 | Google OAuth implementation | Own small RFC 8252 client shared by Google and advanced/custom providers (preferred by [authentication/google.md](authentication/google.md) §6), or Google.Apis.Auth with a custom `IDataStore` | Phase 4 |
| D4 | Portable vault Argon2id library | Geralt (libsodium); NSec is an equal-risk fallback. [credential-storage.md](security/credential-storage.md) §13 still names NSec: reconcile in the ADR. | Portable vault |
| D5 | Native Windows notifications (an own popup window is used for now, ADR 0014) | Prototype Windows App SDK vs raw WinRT with installer-created AUMID; prefer raw WinRT | Phase 6 |
| D6 | xunit.v3 major for headless UI tests | Research recommends `xunit.v3.mtp-v2` 3.2.2 for the headless project only. The repository currently uses `xunit.v3` 4.0.4 with `Avalonia.Headless.XUnit` 12.2.1: verify that combination with a smoke test and record the result. | Phase 1 UI tests |
| D7 | Windows installer and updater | **Decided 2026-12-23** ([ADR 0013](adr/0013-packaging-and-updates.md)): Velopack per-user Setup.exe and portable ZIP. Updater deferred (9.1). | Phase 7 |
| D8 | Gmail data API client | Typed `HttpClient` | Phase 4 |
| D9 | Windows default secret backend | Credential Manager for small items, DPAPI files for overflow and the MSAL cache ([credential-storage.md](security/credential-storage.md) §6.1, §13) | Phase 2 |
| D10 | Linux secret transport | libsecret non-variadic `*v_sync` P/Invoke vs managed `Tmds.DBus.Protocol` (credential-storage §6.3) | Phase 8 |
| D11 | Default Argon2id memory cost (256 MiB vs 64 MiB) and DPoP software-key fallback | credential-storage §13 | Portable vault, Phase 4 |
| D12 | `https://mail.google.com/` (Gmail IMAP/POP + OAuth) | Only in advanced mode with a user-supplied client; never in standard mode ([authentication/google.md](authentication/google.md) §9). Needs owner approval because spec §7.2 restricts the scope. | Phase 4 |
| D13 | WAM broker enabled by default on Windows | Owned by [authentication/microsoft.md](authentication/microsoft.md) | Phase 3 |
| D14 | Autoconfiguration: ISPDB lookup, `emailaddress=` parameter, server probing | ISPDB opt-in (default off), no address parameter by default, TLS-only probing on ([providers/autoconfig.md](providers/autoconfig.md) §7) | Phase 2 wizard |
| D15 | Provider OAuth programs (Yahoo commercial access, Apple iCloud pilot, Fastmail scope) | App passwords only until decided ([providers/presets.md](providers/presets.md) §5) | Phase 2 presets |
| D17 | Optional encrypted metadata database | Evaluate in Phase 9; standard SQLite is not encrypted and is documented as such | Phase 9 |

## Phase 0: research and architecture (Done)

| # | Item | State | AC / output |
| --- | --- | --- | --- |
| 0.3 | Settings import design | Done | [migration/](migration/) |
| 0.4 | Provider capability research | Done | [providers/](providers/) |
| 0.5 | Authentication design | Done | [authentication/](authentication/) |
| 0.6 | Threat model, OAuth checklist, credential storage | Done | [security/](security/) |
| 0.7 | Technology and dependency assessment | Done | [architecture/dependencies.md](architecture/dependencies.md) |
| 0.8 | ADRs for decisions D1 to D17 | Planned (P1) | One ADR per accepted decision in `docs/adr/` |
| 0.9 | Prioritized backlog | Done | This document |

## Phase 1: application foundation (Done: accepted 2026-12-10)

Accepted on 2026-12-10 (fresh independent review verdict ship, see [implementation-status.md](implementation-status.md)). Items 1.6 and 1.10 remain partial; their open parts are tracked there.

Goal: a functional desktop application that shows synthetic accounts and messages (spec §21).

| # | Item | Pri | State | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- | --- |
| 1.1 | Solution, `global.json`, `Directory.Build.props`, central packages | P0 | Done | `MailMonitor.slnx` restores and builds with zero warnings on SDK 10.0.405 | none |
| 1.2 | Core domain model and contracts | P0 | Done | Contracts in `src/MailMonitor.Core` and `src/MailMonitor.Application/Abstractions` compile; Core references only abstraction packages | 1.1 |
| 1.3 | Versioned JSON configuration store | P0 | Done | Atomic write with backup; defaults when missing; forward migration; refuses newer schema (`UnsupportedConfigurationVersionException`) without overwriting; no secrets serialized; tests for corrupt, missing and future-version files | 1.2 |
| 1.4 | SQLite metadata cache (`IMailboxCache`) | P0 | Done | Schema versioning and migrations in transactions; parameterized SQL; cursor and changes applied in one transaction; `Partial` never removes; persisted notification ledger; cleanup by retention; recovery from a corrupt database by rebuild; tests for each | 1.2 |
| 1.5 | Logging (Microsoft.Extensions.Logging + Serilog file sink) | P0 | Done | Rolling files (14 files, 10 MB each); configurable level; redaction of secrets at the source; tests prove canary secrets never reach the log | 1.2 |
| 1.6 | Secret store abstraction and Windows implementation, fail-closed status | P0 | Partial | `ISecretStore` status probe; `Unavailable` and `Locked` reported, never plaintext fallback; tests with an unavailable backend | 1.2 |
| 1.7 | Mock mail provider | P0 | Done | Deterministic synthetic accounts, folders and messages; honours capabilities, read-only rejection, cancellation and simulated failures (network, auth, throttling, ambiguous) | 1.2 |
| 1.8 | Application services (account service, sync coordinator, operation service, provider registry) | P0 | Done | Per-account workers with bounded concurrency; no overlapping sync per account; backoff with jitter via `TimeProvider`; operations validated per account and capability; tests with `FakeTimeProvider` | 1.2, 1.4, 1.7 |
| 1.9 | Avalonia shell, MVVM, DI composition root | P0 | Done | App starts, builds the host, loads configuration and shows the main window; no I/O on the UI thread | 1.3 to 1.8 |
| 1.10 | Main window: account/folder navigation, message table, preview pane, toolbar, status bar, search | P0 | Partial | Shows synthetic data from the mock provider; sorting and filtering; virtualized list; layout persisted | 1.9, D2 |
| 1.11 | Localization (English, Czech) and themes (light, dark, system) | P0 | Done | No hard-coded user-facing strings in logic; OS locale for formatting | 1.9 |
| 1.12 | Safe plain-text extraction and safe link handling | P1 | Done | HTML reduced to text without remote content; dangerous URI schemes blocked; size and time limits; tests with malicious samples | 1.2 |
| 1.13 | Portable mode (`portable.flag`) and per-user data paths | P1 | Done | Paths resolved once at startup; portable data in the app folder; directories created with user-only permissions where supported | 1.3 |
| 1.14 | Initial unit tests for all of the above | P0 | Done | All four test projects pass | all |
| 1.15 | Repository documentation | P0 | Done | README, AGENTS.md, CLAUDE.md, SECURITY.md, CONTRIBUTING.md, CHANGELOG.md, privacy, retention, development and deployment docs | none |
| 1.16 | `docs/implementation-status.md` reflecting real Phase 1 results | P0 | Done | Every item above marked implemented, tested, partial or not started, based on actual build and test runs | 1.1 to 1.14 |
| 1.17 | Initialize Git repository | P1 | Done (2026-12-24) | Repository created by the owner; first commit contains no secrets or real data | B8 |

## Phase 2: generic IMAP and POP3

State (2026-12-10): 2.1 to 2.8 are implemented and covered by unit, fake-server and headless UI tests; see
[implementation-status.md](implementation-status.md#phase-2-items-backlog-numbering). Open before the phase can close:

- Validate IMAP and POP3 against real servers and test accounts (B5): Gmail and Outlook.com with app passwords where
  allowed, a Dovecot/Cyrus server, Seznam POP3 LOGIN-DELAY, real `[ALERT]` policy texts.
- Validate account discovery against real autoconfig hosts and DNS (MX); decide D14 formally (ADR 0015 is still Proposed).
- ~~Re-verify POP3 deletions that ended `Pending` (LOGIN-DELAY) in the Application layer.~~ Done 2026-12-13:
  `MessageOperationService` resolves them from the next successful synchronizations (gone → Confirmed, still present
  after 2 cycles → Failed; persisted through the cache), [providers/imap-pop3.md](providers/imap-pop3.md) §10.
- 2.9 with GreenMail/Testcontainers on a machine with Docker (optional; the in-process fake servers cover the same cases).
- Main-window account error actions (sign in again, check certificate) instead of only the localized category.
- ~~Move to MailKit 5.1.0~~ Done 2026-12-13 (advisories, dependencies and release notes re-verified; provider suite
  passed 5 of 5 runs; [providers/imap-pop3.md](providers/imap-pop3.md) §1). Still open: the dotnet/extensions pins
  (`Http.Resilience`, `TimeProvider.Testing` 10.11.1 → 11.1.0, [dependencies.md](architecture/dependencies.md) §2.5)
  under an authorized dependency task.

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 2.1 | IMAP provider (MailKit) | P0 | Implicit TLS or mandatory STARTTLS only; UID + UIDVALIDITY identity; EXAMINE for scanning; CONDSTORE/QRESYNC where available; IDLE with polling fallback; special-use discovery; deletion per the decision table in [providers/imap-pop3.md](providers/imap-pop3.md) §5.6 (never expunge unrelated messages) | 1.x, D9 |
| 2.2 | POP3 provider (MailKit) | P0 | UIDL identity; TOP for headers or configured download limit; deletion confirmed only after successful QUIT; correct target after reconnect; UI states that POP3 deletion is irreversible | 1.x |
| 2.3 | Password and app-password authentication through `ISecretStore` | P0 | Credentials sent only after TLS and only to the confirmed host; secret-store failures surface as `CredentialStoreUnavailable` | 1.6 |
| 2.4 | Account wizard with presets and autoconfiguration | P0 | Verified presets only; autoconfig pipeline per [providers/autoconfig.md](providers/autoconfig.md); no insecure downgrade; host confirmation before storing a password | D14, D15 |
| 2.5 | Connection test and account diagnostics view | P0 | Shows capabilities, TLS details, sanitized errors | 2.1, 2.2 |
| 2.6 | Background polling per account | P0 | Intervals, backoff, Retry-After, reconnection, no overlapping jobs | 1.8 |
| 2.7 | Safe text preview and `.eml` download on demand | P0 | Bounded download; preview never loads remote content; downloaded file name sanitized | 1.12 |
| 2.8 | Message management (read/unread, flag, Trash, restore, move) with truthful operation states | P0 | Pending, confirmed, failed and ambiguous shown distinctly; failed operations never hide messages | 1.8 |
| 2.9 | Integration tests against local test servers (GreenMail via Testcontainers) | P1 | UIDVALIDITY change, POP3 renumbering, QUIT failure, TLS failures, throttling simulated | B5 (optional for real servers) |

## Phase 3: Microsoft integration

State 2026-12-13: 3.1, 3.2 and 3.6 are implemented in `MailMonitor.Authentication` and wired into the desktop app (wizard sign-in, Accounts window sign in again / sign out, Settings > Advanced: OAuth registrations). Unit and headless tests only; no sign-in against a real Microsoft account has been run, and the build ships no client ID (B1), so developers add their own registration ([authentication/developer-setup.md](authentication/developer-setup.md)). 3.3 Graph and 3.4 profiles are not started; the wizard hides Graph.

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 3.1 | MSAL.NET public client per auth profile, persistent cache via MSAL.Extensions with `VerifyPersistence` (fail closed) | P0 | No unprotected cache file under any failure | B1 (dev registration suffices), 1.6 |
| 3.2 | WAM broker on Windows, system browser elsewhere | P0 | Parent window handle supplied; fallback works; ARM64 verified | D13 |
| 3.3 | Graph provider (typed `HttpClient`, v1.0) | P0 | Immutable IDs; delta per folder with pagination, 410 resync, throttling; Deleted Items for deletion; token audience guard | 3.1 |
| 3.4 | Read-only and management profiles, explicit upgrade | P0 | `Mail.Read` vs `Mail.ReadWrite`; no `Mail.Send`; upgrade is user-initiated | 3.1 |
| 3.5 | Conditional Access, claims challenges and consent errors with actionable messages | P0 | Error matrix in [authentication/microsoft.md](authentication/microsoft.md) §8 covered by tests | 3.1 |
| 3.6 | Optional Outlook IMAP/POP with XOAUTH2 | P2 | Separate resource and scopes; token sent only to `outlook.office365.com` | 2.1, 3.1 |
| 3.7 | Entra registration guide for end users and admins | P0 | Steps, admin-consent URL, known blockers | B1 |
| 3.8 | Publisher verification | P1 | Done before public release | B6 |

## Phase 4: Google integration

State 2026-12-13: 4.1 is implemented in `MailMonitor.Authentication.Google` and wired into the desktop app. Because the Gmail API provider (4.2) does not exist yet, Gmail OAuth is offered only for IMAP/POP in Advanced mode with the user's own registration and the full-mailbox warning (D12, still awaiting owner approval); standard Gmail stays on app passwords. No real Google sign-in has been run.

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 4.1 | Desktop OAuth flow (PKCE S256, loopback 127.0.0.1, `state`, `nonce`, `sub` binding, granted-scope check) | P0 | Tokens stored only through `ISecretStore`; no `FileDataStore`; re-auth with a different account fails closed | D3, B2 |
| 4.2 | Gmail API provider (typed `HttpClient`) | P0 | Metadata-only listing; History API incremental sync; expired history triggers controlled resync; labels modelled as labels; no duplicates across labels; Trash for deletion | D8 |
| 4.3 | Profiles `gmail.readonly` / `gmail.modify`; new full authorization when switching | P0 | No incremental authorization; no `mail.google.com` in standard mode | D12 |
| 4.4 | Authentication and authorization diagnostics | P0 | Error matrix in [authentication/google.md](authentication/google.md) §10 | 4.1 |
| 4.5 | Google Cloud registration guide (Testing, Personal, Internal, public) | P0 | Covers 7-day test expiry and verification requirements | B2 |
| 4.6 | Google verification and Limited Use compliance | P1 | Privacy policy published; verification passed | B7, B8 |

## Phase 5: settings import

State 2026-12-13: 5.1 to 5.3 and 5.5 are implemented in Infrastructure; 5.4 is implemented as the desktop import window (File > Import from PopMan / Thunderbird, also in the empty state) with preview, per-item warnings, apply and a result summary. Duplicates support skip and add-as-new only (no merge or replace). Tested with synthetic fixtures only (5.6 open).

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 5.1 | Verified discovery (manual selection, standard and portable locations, registry) | P0 | No broad file-system scans; source opened read-only | 1.x |
| 5.2 | INI and registry parser with encoding detection | P0 | All synthetic fixtures pass; malformed input never crashes | none |
| 5.3 | Rules and black/white list import | P0 | Unsupported constructs reported, not reinterpreted; imported destructive rules disabled or in simulation | 6.3 |
| 5.4 | Import wizard (preview, selection, warnings, confirmation, summary) | P0 | Settings-only; duplicate detection with skip, merge or confirmed replace; transactional; report without secrets | 5.1 to 5.3 |
| 5.5 | Fresh OAuth required for Microsoft and Google accounts | P0 | Legacy `OAUTH2:GMAIL:` values never decoded or used | Phases 3, 4 |
| 5.6 | Runtime-verified compatibility | P1 | Checked with files from a genuine PopMan 1.3 installation | none |

## Phase 6: background operation and rules

Done 2026-12-14 (see [implementation-status.md](implementation-status.md)): persistent main-window view state,
deletion settings (mark for deletion, "Delete marked", confirmations, Shift = delete permanently) and the rule action
"Mark for deletion". Open follow-up: "Delete marked" for accounts without a Trash (POP3,
IMAP without MOVE) only via Shift+Delete today (the dialog says so); a per-account "Delete marked permanently" variant
through the same pipeline and one confirmation is a possible later design decision.

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 6.1 | System tray (counter, status, menu, pause and resume) | P0 | Graceful degradation where unsupported | 1.9 |
| 6.2 | Native notifications with de-duplication, aggregation, DND, lock-screen privacy, initial-sync suppression | P0 | No duplicates after restart (persisted ledger). Status: desktop popup window implemented 2026-12-23 (ADR 0014); sound added 2026-12-24; native OS notifications open | D5, 1.4 |
| 6.3 | Rule engine (conditions, boolean groups, regex timeouts, priorities, stop processing, protect) | P0 | Unknown values evaluate as unknown, never as match; ReDoS tests. Status: implemented 2026-12-14, tested with the mock provider and fakes only, runtime-unverified against real servers | 1.2 |
| 6.4 | Rule editor, simulation and execution history | P0 | Dry-run shows effects without server writes. Status: implemented 2026-12-14, headless-tested, runtime-unverified | 6.3 |
| 6.5 | Destructive-action safeguards | P0 | Explicit authorization; per-run cap (`MaxDestructiveRuleActionsPerRun`); loop protection; never irreversible by default. Status: implemented 2026-12-14 (including content-identity loop protection), tested with fakes only, runtime-unverified | 6.3 |
| 6.9 | Rules for messages already listed, action "Delete permanently", rules applied to a selection, search in the rules | P1 | Separate authorization and confirmation; the cap holds; nothing repeats on an unknown outcome. Status: implemented 2027-01-01, tested with fakes and demo mail, runtime-unverified with real accounts | 6.5 |
| 6.6 | Start minimized, minimize/close to tray, single instance, auto-start (per user) | P0 | No administrator rights needed. Status: implemented for Windows (auto-start 2026-12-23) | 1.9 |
| 6.7 | Recovery after sleep and network changes | P0 | Tested with simulated suspend and network loss | 1.8 |
| 6.8 | Handing selected new messages over to agents ([ADR 0023](adr/0023-handing-messages-to-agents.md)) | P1 | Off by default, two permissions, at most once. Status: shared base and ChatGPT Dots with an automatic tunnel ([ADR 0024](adr/0024-chatgpt-dots.md)) implemented 2026-12-30, tried with a real Dot and demo mail; text and attachments per rule implemented 2026-12-31. Open: trial of text and attachments with a real Dot, Claude cloud routine, own webhook address; each needs a security review | 6.3 |

## Phase 7: production hardening (Windows)

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 7.1 | Security test suite (threat-model traceability, [security/threat-model.md](security/threat-model.md) §5) | P0 | Every §18 security test category covered | Phases 2 to 6 |
| 7.2 | Performance measurement against spec §9 targets | P0 | Hardware, OS, build and workload documented; no unmeasured claims | Phases 2 to 6 |
| 7.3 | Dependency vulnerability and license review, third-party notices, SBOM | P0 | Re-verification procedure in [dependencies.md](architecture/dependencies.md) §8 run. Status: done 2026-12-29: licence texts and an SBOM are made with every build | none |
| 7.4 | Accessibility and localization review | P0 | Keyboard, screen reader, high DPI, Czech translation complete | 1.11 |
| 7.5 | Windows x64 and ARM64 self-contained builds, per-user installer, portable ZIP | P0 | Installs without admin; uninstall leaves user data unless asked. Status: scripts implemented 2026-12-24, published as beta 1 and 2; both installers are tested in the release workflow | D7, B3 |
| 7.6 | CI/CD workflows (GitHub Actions): build, test, audit, package | P0 | Runs on every change once the repository exists. Status: running since 2026-12-24 | 1.17 |
| 7.7 | Release artifact validation (signatures, checksums, smoke install) | P0 | Automated in the release workflow and used for beta 1 and 2; signatures wait for a certificate | 7.5 |

## Phase 8: cross-platform expansion

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 8.1 | Linux: Secret Service backend, tray (StatusNotifierItem/AppIndicator), notifications (D-Bus), autostart (XDG) | P1 | Tested natively on at least two current distributions | D10, B10 |
| 8.2 | macOS: Keychain backend, menu-bar icon, notifications, login item | P1 | Signed and notarized build tested natively | B3 (Apple Developer ID), B10 |
| 8.3 | Native packaging (AppImage or distro packages, macOS app bundle and DMG) | P1 | See [deployment/linux.md](deployment/linux.md), [deployment/macos.md](deployment/macos.md) | 8.1, 8.2 |

## Phase 9: optional enhancements (Deferred)

| # | Item | Pri | Acceptance criteria | Depends on |
| --- | --- | --- | --- | --- |
| 9.1 | Update support from GitHub releases (Velopack) | P2 | Status: check and notification implemented 2026-12-24; installing from inside the app waits for code signing. Implements [ADR 0013](adr/0013-packaging-and-updates.md) §4: signed Velopack packages published as GitHub releases, HTTPS only, signature and downgrade checks, recovery from a failed update, no download-and-execute. Honours the stored `updates.checkAutomatically` / `updates.includePrereleases` ([configuration.md](architecture/configuration.md) §3.5.1). Until then Settings > Updates and Help > Check for updates only state that updates are not available (option stored, no network access). | D7, 7.5, 7.7 |

Signed automatic updates (Velopack, signature and downgrade protection), shared Microsoft 365 mailboxes, additional providers, advanced rule management, optional encrypted metadata database (D17), headless monitor or CLI, integration with external automation. None of these may delay the first working release.
