# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project intends to use [Semantic Versioning](https://semver.org/spec/v2.0.0.html) once it has releases. No version has been released yet.

## [Unreleased]

### Added

#### Phase 0: research and architecture

- PopMan functional analysis, licensing assessment and research limitations ([docs/research/popman-analysis.md](docs/research/popman-analysis.md)).
- Feature parity matrix, PopMan 1.3.18 to MailMonitor ([docs/research/feature-parity-matrix.md](docs/research/feature-parity-matrix.md)).
- PopMan migration design and compatibility matrix ([docs/migration/](docs/migration/)).
- Provider research: IMAP/POP3 with MailKit, Microsoft Graph, Gmail, provider presets and account autoconfiguration ([docs/providers/](docs/providers/)).
- Authentication design for Microsoft (MSAL.NET, WAM, Entra registration) and Google (desktop OAuth, verification requirements) ([docs/authentication/](docs/authentication/)).
- Threat model, OAuth and transport security checklist, and credential storage design ([docs/security/](docs/security/)).
- Technology and dependency assessment with versions, licenses, advisories and open decisions ([docs/architecture/dependencies.md](docs/architecture/dependencies.md)).

#### Phase 1: application foundation (in progress)

- .NET 10 solution `MailMonitor.slnx` with `global.json` (SDK 10.0.405), shared build settings (nullable, warnings as errors, NuGet audit) and central package management.
- Configurable product name through the MSBuild property `ProductName` (default `MailMonitor`).
- Core domain model and contracts: accounts, messages, providers and capabilities, synchronization, message operations, OAuth registry and access tokens, secret store, rules, configuration and the local cache.
- Application service contracts: account service, sync coordinator, message operation service and provider registry.
- Projects for security services, infrastructure (configuration, SQLite cache, logging), a synthetic mock provider and the Avalonia desktop shell, with matching xUnit v3 test projects.
- Versioned JSON configuration store with atomic writes, backup restore and a shared write gate.
- SQLite metadata cache with migrations, notification ledger, retention cleanup and cache-backed sorting.
- Serilog file logging with redaction of credentials, cookies, session parameters and e-mail addresses (including internationalized addresses).
- Windows DPAPI secret store (macOS and Linux back ends untested); portable mode with owner-only directories.
- Synthetic mock mail provider with simulated failures.
- Application services: account service with localized validation and cleanup codes, provider registry, sync coordinator (backoff, clamped Retry-After, persisted backoff, per-scope initial-sync tracking), message operation service with truthful Failed/Ambiguous outcomes, notification coordinator.
- Avalonia desktop app: main window (navigation, message grid, preview, search, column chooser, layout persistence), accounts, settings and diagnostics windows, tray icon, in-app notifications, English and Czech localization, light/dark/system themes.
- [docs/implementation-status.md](docs/implementation-status.md) with the verified Phase 1 status.
- Repository documentation: README, AGENTS.md, CLAUDE.md, SECURITY.md, CONTRIBUTING.md, this changelog, backlog, privacy, data retention, development guide and deployment notes for Windows, Linux and macOS.

#### Phase 2: IMAP and POP3 (in progress)

- Desktop composition registers the MailKit IMAP/POP3 providers and account discovery; the mock provider stays for demo mode.
- Account wizard (File > Add account, Ctrl+N; the empty state; the Accounts window): e-mail address with a privacy note and an opt-in for the Thunderbird ISPDB, discovery with progress and cancel, recognized provider and alternative proposals (recommended and unverified badges), Microsoft and Google sign-in shown disabled with the Phase 3/4 explanation, app-password route with a confirmed link to the provider's help, manual settings, an in-memory connection test with a capability summary, IMAP folder selection, and a finish step that saves the account, stores the password and rolls back on failure. A prominent warning explains that POP3 deletion is permanent and that POP3 has no folders or read state.
- Accounts window: real connection summary, Test connection, Change password, monitored-folder editing for IMAP, and a confirmation when switching an account from Read-only to Manage.
- "Delete permanently" (Shift+Delete) for providers that support it and accounts in Manage mode, with a confirmation that names the accounts and says it cannot be undone.
- Capability-specific reasons for unavailable commands (POP3 read state, flags and Trash; IMAP without MOVE/UIDPLUS) and status tooltips that explain Ambiguous and Rejected outcomes.
- Diagnostics shows the rejected certificate of the last TLS failure; POP3 previews say that the whole message (up to 10 MB) is downloaded.
- Headless end-to-end test of the wizard against the in-process fake IMAP server, and opt-in screenshot renders of every wizard page.

#### Phases 3 to 5: sign-in and import (in progress, 2026-12-13)

- Microsoft sign-in (MSAL with the Windows broker or the system browser) and Google sign-in (loopback redirect with PKCE) for IMAP/POP3, with a fail-closed protected token store. Not yet tried against real Microsoft or Google accounts; a client ID is required ([docs/authentication/developer-setup.md](docs/authentication/developer-setup.md)).
- Account wizard: working "Sign in with Microsoft / Google" when a registration has a client ID, a clear message and a link to the Advanced settings when it has none, the sign-in host shown before signing in, protocol choice, connection test and folders with the token, refusal of an identity already used by another account. Gmail over IMAP/POP with OAuth only in Advanced mode after an explicit full-mailbox confirmation.
- Settings > Advanced: OAuth registrations: list built-in and file registrations, add, edit and remove your own (Microsoft, Google, generic) with validation; changes apply without restart.
- Accounts window: "Sign-in needed" and "Password missing" badges, Sign in again, Sign out (with revocation explained), registration and sign-in host.
- Import from PopMan and Thunderbird (File menu and the empty main window): discovery and Browse, preview with per-item warnings, apply and a result summary. Passwords are never imported; plaintext connections are upgraded to TLS; rules start in simulation.
- MailKit 5.1.0; POP3 `TOP` responses are size-limited; POP3 deletions delayed by LOGIN-DELAY are re-checked on later syncs; Microsoft-hosted mail servers are detected more broadly and never offered a password login.
- Message window, per-account view settings and monitoring of all IMAP folders.

#### Phase 6: rules (in progress, 2026-12-14)

- Rules run after every synchronization and before notifications: highlight colour, categories, "don't notify" (PopMan NotNew) and a notification sound name are stored per message; flag, mark as read, move to Trash or to a folder run on the server only in Active mode, for accounts with manage access, and (for moves) only after an explicit per-rule authorization, capped per account and run. Protect keeps a message from being moved by later rules. Every action is recorded once in a rule history.
- Rules window (Tools > Rules, Ctrl+R; Settings; "Create rule from message…" in the message context menu): ordered list with enable switches and Simulation/Active/Moves mail badges, an editor with account scope, all/any/none condition groups with one nested level, field-specific operators (text, numbers, yes/no, regular expressions with a time limit), local and server actions, a colour picker, localized validation and the same unsaved-changes prompt as the Accounts window.
- "Test" tab: a dry run of the rule as edited (also unsaved) against up to 2,000 of the newest cached messages, listing each match and what would happen. "History" tab: what rules did or would have done, filterable by rule, with Clear history.
- Export and import rules as JSON (imported rules start in simulation without authorization) and "Paste PopMan rules…": paste the text of a PopMan `Rules.txt` and add the converted rules after a preview with per-line notices.
- Message list, preview and message window show rule colours (over the account colour in every account-colour style), categories (optional Categories and Rules columns) and the names of the matched rules.
- `--demo` on an empty configuration adds three example rules (phishing demo in simulation, newsletters, invoices).
- Cache schema v2 (additive migration) and the `ruleExecution` settings section ([docs/architecture/rules.md](docs/architecture/rules.md)).

#### Read state, new mail and the tray count (2026-12-14)

- The read state is kept in the local cache and survives a restart. Mark read and Mark unread work for every account: on the server where the account (Manage mode) and the provider support it, otherwise only in this app (POP3, read-only accounts), with a tooltip that says so. If the connection of a Manage IMAP account is unavailable, the command is refused with a reason rather than silently marked only locally. A POP3 message whose read state is unknown counts as unread. When another client changes a message's read state on the server, the server state wins.
- Viewing marks a message read in this app: after 1.5 s in the preview pane or when opened in a message window (Settings > Reading, `markReadOnView`). Viewing changes the server only when "Also mark as read on the server" (`markReadOnServerOnView`, off by default) is enabled.
- "New" messages (PopMan semantics): messages discovered after an account's initial synchronization stay new until they are read, a rule silences them ("don't notify"), marks them read or moves them, the main window has been active for 2 s, or "Mark all as seen" in the tray menu (also for new mail kept from the previous session when the window is active at startup). A message moved to another monitored folder keeps its local read state and is not new again. New messages have an accent envelope icon and a bold accent-coloured subject in the list.
- The tray icon shows a number badge (1–99, "99+"; 1–9, "9+" in the smallest 16 and 20 px images): new messages (red, default), unread messages (orange), new otherwise unread, or none (Settings > Notifications, `trayCountMode`). The tooltip lists the new and unread totals and up to five accounts (a zero count is left out of an account's line).
- A rule's "mark as read" on a POP3 account marks the message read in this app instead of failing, also in read-only mode (it never changes the server).
- Cache schema v3 (additive migration): `local_read` and `is_new` columns on `messages`.

#### Deleting and view state (2026-12-14)

- The main window remembers the selected account or folder, the "Unread only" toggle of All accounts and the sort across restarts (`ui.selectedNavigation`, `ui.unreadOnly`; saved 1 s after a change and at exit; the search text is not stored). A removed account falls back to All accounts, a folder that is gone to its account.
- Settings > Deleting: "Delete key" can mark messages for deletion instead of moving them to the Trash (`general.deleteMode`). Marked messages are struck through and dimmed, counted in the status bar, and survive a restart. "Delete marked (N)" in the toolbar, the Message menu, the context menu and the tray menu moves all of them to the Trash at once with one confirmation; "Unmark all" clears the marks. The message window's Delete key and button follow the same setting (and Shift deletes permanently there too). Accounts without a Trash (POP3) keep their marks; the dialog explains that Shift+Delete deletes them permanently.
- Settings > Deleting: the confirmations before moving to the Trash and before deleting permanently can be turned off (`general.confirmMoveToTrash`, `general.confirmPermanentDelete`).
- Shift+Delete, and Shift with a click on the Trash button or the delete menu item, delete permanently right away (bypassing the Trash and mark mode) where the account allows permanent deletion; otherwise the reason is shown.
- Rule action "Mark for deletion" (local, not destructive, no authorization needed). The PopMan importer and the PopMan rule text converter map `MarkForDelete`, and a black list that PopMan only marked, to it instead of Move to Trash.
- Cache schema v4 (additive migration): `marked_for_delete` column on `messages`.

#### Account tabs, Help menu and update option (2026-12-14)

- Account tabs: Settings > Appearance > Account navigation, or View > Account tabs, replaces the navigation tree with a row of tabs above the message list (All accounts, then every account with its colour, unread count and read-only lock). A folder of a folder-tree account is chosen in the list next to the tabs. The tabs scroll horizontally in a narrow window (mouse wheel, or the arrows shown at a clipped edge); Ctrl+Tab and Ctrl+Shift+Tab switch tabs. The tabs and the tree share the selection, so switching keeps the selected account or folder, and the saved selection is restored in both layouts (`general.navigationLayout`).
- Help menu: "About <product>" shows the version (with the commit the build was made from), the .NET runtime, the operating system, the data folder (portable or standard), the licence status and the third-party notices (now copied next to the executable). An optional project link appears when the build sets the MSBuild property `ProjectUrl`.
- Settings > Updates and Help > Check for updates: the preferences "Check for updates automatically" and "Include pre-release versions" are stored (`updates` section) but nothing checks yet; both places say that updates from GitHub releases are not available in this version. No network request is made.

### Security

- Transport security has no plaintext option: IMAP and POP3 accounts can only use implicit TLS or mandatory STARTTLS.
- A server certificate whose names contain "; Issuer: … SHA-256: …" can no longer fake the fingerprint, issuer or validity shown for a rejected certificate (wizard, Accounts window, Diagnostics): the rejection detail now puts the fingerprint and dates first in a fixed format and escapes separators in the server-chosen names.
- Expired and not-yet-valid server certificates are rejected even when issued by an extra trusted root (tests added).
- Discovery never recommends, and the wizard refuses, a password for Microsoft-hosted mailboxes (`outlook.office365.com`), which allow only modern sign-in.
- POP3 `RETR` is read with a byte limit, so a server that sends more than it announced cannot exhaust memory.
- Portable mode fails closed: if its data folder cannot be restricted to the current user (for example on a FAT32 or exFAT USB drive), the application shows a localized error and does not start.
- Log redaction covers quoted cookie values, several cookies on one line, JSON cookie properties, and camelCase secret names (`accessToken`, `refreshToken`, `idToken`, `clientSecret`, `sessionId`, `apiKey`, `codeVerifier`) in `key=value`, `key: value` and JSON form.
- Avalonia diagnostics go to the redacting log file instead of the unredacted `Trace`/`OutputDebugString` channel.
- The account wizard persists nothing before Finish: the connection test reads the typed password from a single-secret, read-only, in-memory store that is cleared afterwards. Password changes and the wizard fail closed when the system credential store is unavailable or locked. A rejected server certificate is shown for comparison only; there is no "accept anyway".

### Fixed

- Overlapping account reloads in the main window could insert duplicate account nodes and then fail on every later reload; reloads are now serialized and coalesced.
- Disabling and re-enabling an account no longer discards the backoff, `Retry-After` or non-retryable delay of its last failure.
- A mail provider instance is no longer disposed while a sync cycle, operation, preview or capability check still uses it (provider leases).
- Configuration stores only opaque secret references; secret storage is designed to fail closed instead of falling back to plaintext.
- POP3: a message with an oversized or malformed header no longer stops monitoring; it is listed without headers. New messages are reported again until the cache has stored them, so a failed listing or cache write loses none.
- IMAP with QRESYNC: after a UIDVALIDITY change on a folder larger than the initial limit, messages cached under the old UIDVALIDITY are removed.
- IMAP IDLE: a connection that silently stops responding is detected within one refresh interval instead of at the next poll, and a server that never answers DONE no longer blocks the wait.
- Accounts window: Enter in the "New password" box saves the password (Escape cancels) instead of saving the other settings and reporting success; the header caption wraps instead of cutting off the access mode.
- Main window: the message list keeps Received and Size readable at narrow widths by hiding Status, Account and Size (in that order) when space runs out; squeezed widths are no longer saved. The default window is 1280 px wide and every toolbar label fits at that width in English and Czech. Without accounts, Refresh, Refresh all and Pause are disabled and the status bar says "No accounts".
- Account wizard: switching between IMAP and POP3 also switches a discovered server name (or warns when a typed name does not fit); the recommended-connection line names only the method that can be used now; form labels line up with their controls; user texts no longer mention internal phase numbers; Czech uses "Kontrola pošty" for the monitoring section everywhere.
- Diagnostics: the secret-store line is localized (technical detail on its own line), and the accounts table shows state and last error first.
