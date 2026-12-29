# Implementation status

Status date: 2026-12-24. This document records what is actually implemented and tested. It is authoritative over
[backlog.md](backlog.md), which lists planned work. Update it after every change that alters what works.

Legend: **Implemented** = code complete for the listed scope and covered by automated tests. **Partial** = works for the
listed scope, with the listed gaps. **Not started** = only contracts or design documents exist.
"Tested" always means automated unit or headless UI tests on Windows. In addition, the owner uses the application daily with
real IMAP, POP3 and Gmail (IMAP, app password) accounts (reported 2026-12-24); older notes below that say "not run against a
real server" were written before that and refer to systematic tests. The owner also reads a
Microsoft 365 mailbox (reported 2026-12-24). Not yet used for real: Google OAuth sign-in, Linux and macOS.

## Experimental Rust version (2026-12-29)

A second implementation in Rust lies in `rust/` on the branch `experimental/rust-migration`. This document describes only the .NET
version. See [rust/status.md](rust/status.md) and [rust/benchmarks.md](rust/benchmarks.md).

## Formatted view and folders (2026-12-24)

| Area | Status | Notes |
| --- | --- | --- |
| Formatted message view | Implemented (sanitizer and view-model tests; the component itself checked by hand with a local server, not in CI) | [ADR 0017](adr/0017-formatted-message-view.md). Windows with WebView2 only; text is the default and the fallback. |
| Pictures from the internet | Implemented (downloader and view-model tests; real downloads and the component checked by hand, not in CI) | [ADR 0018](adr/0018-remote-pictures.md). Off by default; button in the message and a setting. |
| Message actions above the preview | Implemented | View menu; hidden while the preview is very low. |
| Excluding folders | Implemented (tests with fakes) | From a folder, from a message or in Accounts > Folders; undone in Accounts > Folders. A second Trash, Junk, Sent or Drafts folder recognised by its name follows the option for that kind of folder. |
| Group by folder, Check now | Implemented (view-model tests) | Per account, in the menu of the account and its tab; All accounts can also be grouped by account. |
| Pane sizes in a small window | Implemented (headless test) | Preview and account list give way to the message list; the wanted sizes are kept. |

## Installer and releases (2026-12-24)

| Area | Status | Notes |
| --- | --- | --- |
| Installer and portable ZIP | Implemented (`win-x64`: installed, started and uninstalled on a GitHub-hosted runner; `win-arm64`: built only) | `build/Build-Installer.ps1`: self-contained publish, Velopack 1.2.161 `Setup.exe`, portable ZIP with `portable.flag`, licence texts, SHA-256 checksums. Package ID `MailMonitor.App`, separate from the data folder `MailMonitor`; the build fails if they are equal. |
| Installer hooks | Implemented (unit tests with a substituted service) | First statement in `Main`, only for an installed copy (which also ignores `portable.flag`). Uninstalling removes the autostart entry of that copy. No update is applied. |
| CI and release workflows | Working | `ci.yml`, `release.yml`: build, tests, silent install and uninstall on the runner, GitHub prerelease with the changelog section ([deployment/releasing.md](deployment/releasing.md)). Published beta 1 and beta 2. |
| Code signing | None | SignPath Foundation declined; no other way chosen (backlog B3). The release workflow refuses stable versions. |
| Licence and About | Implemented (tests) | MIT licence; Help > About names it and links to the GitHub project. The commit is no longer part of the product version, so that all files carry the same version; About still shows it. |

## Editing account connections (2026-12-23)

| Area | Status | Notes |
| --- | --- | --- |
| Connection form | Implemented (view-model and headless tests, screenshots) | Accounts window > Connection: host, port, security, user name and address of IMAP/POP3 accounts, with the wizard's validation; protocol fixed; host, port and security read-only for OAuth accounts. Part of the unsaved-changes prompt. A test result is void after any later edit. |
| Credential binding | Implemented (unit tests) | `AccountConnectionPolicy`, enforced by `AccountService` (`UpdateAsync`, `UpdateWithPasswordAsync`) and `ConnectionTester`: another host needs a newly typed password, an OAuth account never changes its server. Password and settings are saved together or not at all. |
| Mailbox reset | Implemented (fakes) | Another host or login name deletes the account's cached data. `AccountSyncGate` cancels a running cycle and waits for it before the reset, so an old cycle never writes into the new cache; the next cycle is an initial listing. Operations on messages of the previous mailbox are rejected, its message windows close and its lines leave an open new-mail popup. The new listing is never announced, also with "notify on initial synchronization". |
| Missing selected folder | Implemented (coordinator tests) | After a server change saved without a loaded folder list, the old folder choice is kept. A selected folder the server does not have is skipped, the other folders are checked, and the account shows a warning (tree, tabs, diagnostics). Only when every selected folder is missing does the check fail. |

Known gaps: not checked in the running app or against a real server. Saving waits until a running synchronization has
reacted to its cancellation. Monitored folders of the old mailbox stay configured unless the folders of the new one are
loaded by a test and saved. If the application is restarted before the new listing is complete, the rest of it follows
"notify on initial synchronization" again.

## New-mail popup and autostart (2026-12-23)

| Area | Status | Notes |
| --- | --- | --- |
| New-mail popup | Implemented (view-model and headless tests, screenshots; window checked on Windows 11) | One borderless topmost window in the corner of the primary working area: up to five newest messages of all accounts, "and N more", mark all as seen, open main window; a click on a message closes the popup and selects it in the main window's list (`MainWindowViewModel.RevealMessageAsync`, headless tests), close. `general.notificationPopup` and `notificationPopupSeconds`, test button in Settings. Fed by `NotificationCoordinator`, so ledger, rules, do-not-disturb and hidden details apply. A scratch host on Windows 11 at 100 % scaling confirmed position, tool-window and no-activate styles, an unchanged foreground window and the automatic close. |
| Autostart | Implemented for Windows (fake registry, throw-away registry key) | `WindowsAutoStartService`: per-user Run entry, real state shown, failures reported, Task Manager choice respected, repair of an entry with a missing executable. Hidden on other systems and when the process is not the application's own executable. |

Known gaps: not checked in the running application; clicking the popup, other DPI scalings, several monitors and a real
full-screen application were not tried; no real sign-in with the Run entry was made. The popup is held back
during full-screen applications and Windows Do not disturb, with one summary popup afterwards (each optional; fakes and
headless tests; reading the real Windows mode was checked on Windows 11 with it on; no real popup was held back yet). The format of the `StartupApproved` value is undocumented.

## Read state, new mail and tray count (2026-12-14)

| Area | Status | Notes |
| --- | --- | --- |
| Local read state | Implemented (SQLite, fakes and view-model tests) | Cache schema v3 adds `messages.local_read` (NULL = no override) and `messages.is_new`. Effective read = local ?? server ?? unread, used by the rows, the read filters, the navigation counts and the tray. A sync that changes the server read value clears the local override. Mark read/unread work for every account: server operation for enabled Manage accounts whose provider supports it (the confirmed state is also stored locally), otherwise local only (POP3, read-only, disabled) with a tooltip note. An enabled Manage IMAP account whose provider is unavailable is refused with a reason instead of being marked locally. Viewing marks read locally (`markReadOnView`: preview after 1.5 s or message window, default; window only; never); `markReadOnServerOnView` (off by default) also queues the server operation. |
| New mail | Implemented (same) | `is_new` is set for messages discovered after a scope's initial listing (`SyncCoordinator`, separate call after the apply). Cleared when the message becomes read (locally or on the server), a rule silences it or moves it, an operation moves it, the main window stays active 2 s (also when the window was activated at startup before the counts were loaded), or "Mark all as seen" (tray menu). Mail arriving while the window stays active remains new until the next activation. A message found under a new key whose Message-ID the account already had (an IMAP message moved to another monitored folder) is not new and keeps its local read state. New rows show an accent envelope icon, a bold accent-coloured subject and sort before unread rows. No "New only" list filter (counts only). |
| Tray | Implemented (render and unit tests; not checked in a real Windows tray) | `trayCountMode`: New (red badge, default), Unread (orange), new otherwise unread, None; 1–99 and "99+" from 24 px, 1–9 and "9+" in the 16 and 20 px images; icon regenerated only when the shown number, colour or paused state changes. Tooltip: totals plus up to five accounts (accounts with new mail first, a zero part left out), at most 127 characters; lines that do not fit are left out. |
| Rules | Implemented (fakes) | Rule "mark as read" on an account without server read state (POP3) marks the message read locally (history reason `LocalOnly`), also in read-only mode (it never touches the server); "don't notify" clears the new flag. Read-only accounts still skip every rule action that changes the server. |

Known gaps: tray badge legibility at 100/125/150 % DPI was not checked in a real Windows tray; the navigation tree shows unread counts only (the new
count feeds the tray); a failed `MarkNewAsync` after a sync only loses the "new" flag (logged as a warning); no test
against a real IMAP or POP3 server. A UIDVALIDITY reset re-lists the folder as an initial listing, so its messages are not new, but their local read overrides are lost.

## Account tabs, Help menu and update option (2026-12-14)

| Area | Status | Notes |
| --- | --- | --- |
| Account tabs | Implemented (view-model and headless tests, screenshots) | `general.navigationLayout` (`SidePanel` default, `Tabs`), Settings > Appearance and View > Account tabs (saved at once, applied live). Tabs = the top level of the navigation tree (All accounts, accounts in order) with colour marker (hidden for the account colour style None), unread badge, read-only lock and status icon; the tab selection and `SelectedNode` mirror each other. Folder combo box ("All folders" + the monitored folders) for folder-tree accounts; selecting a folder-tree account tab loads its folders like expanding it in the tree. One scrollable row in narrow windows. Ctrl+Tab / Ctrl+Shift+Tab (window tunnel handler, tabs layout only). The saved folder selection is restored in the tabs layout. The tree's width is kept while hidden. |
| Help > About | Implemented (view-model and headless tests, screenshots) | Product name from the build, version from `AssemblyInformationalVersion` with the commit (the SDK's `SourceRevisionId`, already embedded by the build), .NET runtime, OS, data folder and mode, licence status, THIRD-PARTY-NOTICES.md (copied next to the executable) in the text viewer, optional project link (MSBuild `ProjectUrl`, http/https only, opened through `IExternalLauncher`). No "Open folder" button: there is no safe launcher API for folders (`IExternalLauncher` opens only .eml files and web links), the path is selectable text instead. |
| Updates | Check only (unit tests with simulated answers; run once against the real GitHub releases) | `GitHubUpdateChecker` reads the public releases of the project (anonymous HTTPS, bounded, versions strictly parsed, page address built from the project URL). Help > Check for updates and, when `updates.checkAutomatically` is on, `UpdateMonitor` once a day; the result is a dialog with the changes and a status-bar button that opens the release page. Nothing is downloaded or installed (ADR 0013 item 4). |

Known gaps: not checked in the running app; the folder combo box lists only folders the account monitors (as the tree does).

## Deleting and view state (2026-12-14)

| Area | Status | Notes |
| --- | --- | --- |
| View state | Implemented (view-model and configuration tests) | `ui.unreadOnly` (All accounts toggle), `ui.selectedNavigation` (All accounts / account / folder scope ID) and the sort are restored in `InitializeAsync` before the first query and saved 1 s after a change (debounced, only when changed) and at exit. Search text is not stored. Removed account → All accounts; folder no longer listed or flat account → its account (the folder restore waits for the account's folder list). |
| Mark for deletion | Implemented (SQLite, fakes, view-model and headless tests) | Cache schema v4 adds `messages.marked_for_delete`; cleared when a sync removes the message. `general.deleteMode = MarkForDeletion` makes Delete / the toolbar button ("Mark") / the delete menu items toggle marks. "Delete marked (N)" (toolbar, Message menu, context menu, tray) takes all marks of all accounts, runs one MoveToTrash request per account through `ExecuteOperationAsync` (planner checks), one confirmation with count and accounts; accounts that cannot move to the Trash are skipped with their reason and keep their marks. "Unmark all". |
| Confirmations | Implemented (view-model tests) | `general.confirmMoveToTrash`, `general.confirmPermanentDelete` (both default on). |
| Shift = delete permanently | Implemented (view-model tests; the Shift+click modifier path in the view is not covered by an automated test) | Shift+Delete key binding, and Shift held on pointer release over the Trash button / Message > delete / context delete item, call the permanent path (planner `DeletePermanently` check, refusal reason shown in a message box and the status bar). |
| Rule action MarkForDeletion | Implemented (fakes) | Local per-message action, not destructive, also on read-only accounts, once only via the ledger, blocked by Protect, recorded only in simulation. PopMan `MarkForDelete` and a marks-only black list map to it. |

The message window's Delete key and Delete button use the same logic (`IMessageWindowHost.DeleteRowsAsync`): mark mode
marks or unmarks its message (shown as "Marked for deletion" in its header line), Shift+Delete and Shift+click delete
permanently where allowed, otherwise Move to Trash with the configured confirmation (view-model tests).

Known gaps: "Delete marked" moves to the Trash only, so marked messages of accounts without a Trash (POP3, IMAP without
MOVE) stay marked; its dialog names the reason and, where the provider can delete permanently, tells the user to select
them and press Shift+Delete. Shift+click on the buttons and menu items is not covered by an automated pointer test (the
flag the view sets is). Not checked in the running app or against a real server.

## Phase 6: rules (2026-12-14)

| Area | Status | Notes |
| --- | --- | --- |
| Rules window | Implemented (headless-tested) | Tools > Rules (Ctrl+R), Settings > Rules and "Create rule from message…" (main menu and message context menu; prefilled with the sender address and subject, scoped to the message's account). Master-detail: ordered list with Move up/down (no drag and drop), enable switch stored at once, Simulation/Active and "Moves mail" badges, highlight swatch. Editor: name, all or selected accounts, all/any/none root group with condition rows and one level of nested groups, operators filtered by field type (text, number, yes/no, regex with validation and time-limit note, wildcard, "does not" via negation), case-sensitivity; actions: highlight (palette or #RRGGBB), categories, don't notify, play sound (labelled as not yet audible), protect, flag, mark as read, move to Trash / folder (IMAP folder picker for a single scoped account) / report spam (only when a provider supports it); stop processing; mode; explicit per-rule authorization with the per-run cap shown. Validation through `RuleValidator` with localized messages. Save/Revert and the same unsaved-changes prompt as the Accounts window (selection change, New, Duplicate, import, paste, window close). Imported rules that nest deeper than the editor shows are kept unchanged and shown as text. Saving calls `IRuleProcessingService.RequestRecompute()`. |
| Test and history | Implemented (headless-tested) | Test tab: `SimulateAsync` of the rule as edited (also unsaved) on up to 2,000 newest cached messages of one or all accounts; each match lists what would run, be recorded only, or be blocked (not authorized, protected, read-only account). History tab: `IRuleHistoryStore` entries for the selected rule or all rules, Clear history with confirmation. |
| Import/export and PopMan paste | Implemented (synthetic text only) | Export to JSON, import from JSON (notices shown, confirmation, rules added in simulation without authorization, conflicting IDs replaced). "Paste PopMan rules…": monospace text box, preview per rule with its line, conditions, actions and notices, unsupported parts (Open, Print, raw areas, syntax errors) listed; selected rules added in simulation. Unnamed PopMan rules get a localized name. Not offered from the File > Import flow (the rules file is imported there already). |
| Rule-driven display | Implemented (headless-tested) | Rule highlight colour has priority over the account colour in every account-colour style (row tint plus a coloured edge at the subject); optional Categories and Rules columns (hidden by default, in the column chooser); row tooltip with matched rules and categories; preview and message window show a "Rules: …" line with category chips. The list refreshes on `AnnotationsChanged`. |
| Notifications | Implemented (headless end-to-end test) | With the real composition and the mock provider, a "don't notify" rule silences its account while the other accounts still notify. Messages a rule (or the user) marked read, moved to Trash/another folder or reported as spam in the cycle are not announced. Silencing and rule sounds apply only for active rules (a simulation rule never changes notifications). Rule sounds only select the sound name; no sound is played yet. |
| Demo rules | Implemented | `--demo` on an empty configuration adds three example rules: phishing demo (red, category, move to Trash in simulation only), newsletters (green, silenced), invoices (amber). Never added to a configuration that already has accounts or rules. |

Review fixes (2026-12-14, second round): rule-actioned messages are no longer announced; recompute never downloads
bodies; disabled accounts are evaluated locally only; a failed or cancelled cycle defers server actions without
downloading bodies; a provider failure stops further body downloads of the run; the once-only ledger also keys on a
content identity (Message-ID, sender, subject), so a message restored from the Trash or renumbered by a UIDVALIDITY reset
is not processed again; an `AlreadyApplied` skip consumes the action; a regex-timeout breaker suspends a rule after 3
timeouts per run (destructive actions deferred when it carried Protect); the rule test is cancellable; recompute pages per
configured account; account renames, rule assignments, imports and rule changes seen by a cycle schedule a recompute;
simulation rules no longer suppress notifications or select the sound. UI: stronger rule-highlight tint (as strong as the
4.5:1 text contrast allows) and a 5 px rule stripe, 4 px account edge, tab divider in the rule editor, server actions
first and no colour code in the rule list caption, "Moves mail (not authorized)" badge, Trash note in the warning and
auto-scroll to it, reasons on their own capitalized line in the history, localized colour swatch names.

Spec 8.5 coverage and deferrals:

- Covered (mock provider and fakes only): all 13 condition fields, all operators with negation and nested all/any/none
  groups, regex and wildcard with timeouts, every action (highlight, category, don't notify, sound selection, protect,
  flag, mark read, move to Trash/folder, report spam), ordering, enable/disable, stop processing, simulation, history,
  JSON import/export, PopMan rule text conversion, explicit destructive authorization, per-run destructive cap, loop
  protection ledger.
- Deferred or limited: the sound of "Play sound" is one of the Windows notification sounds, never a file;
  Report spam is offered only where a provider has the capability; PopMan raw areas (`Mail`, `Header`, `HTML`) and
  `Open`/`Print` are not supported; "Add sender/subject to list" (PopMan F9) and the black/white lists are not
  implemented; body conditions on old messages stay unknown after a rule change (no downloads during recompute); no
  rule server action has run against a real mail server.

Screenshots (`tests/MailMonitor.Desktop.Tests/Headless/RulesWindowTests.cs`, `MAILMONITOR_SCREENSHOTS=1`): rules list and
editor, actions, destructive authorization, test results, history, PopMan paste preview (English dark and Czech light) and
the main window with rule highlights in the Stripe and RowTint styles. All were inspected.

Verification (2026-12-14, Windows 11, .NET SDK 10.0.405, own `--artifacts-path`):

- `dotnet build MailMonitor.slnx --no-incremental`: succeeded, 0 warnings, 0 errors.
- `dotnet test --solution MailMonitor.slnx` with `MAILMONITOR_SCREENSHOTS=1`: 2058 tests, 2056 passed, 1 failed, 1 skipped
  (icon generator). The failure was `MailMonitor.Provider.Tests.ConnectionSecurityTests.ConnectTimeout_IsReportedAsNetworkError`
  (expected Network, got TlsFailure), a timing-sensitive test outside the rules work; the Provider project then passed
  106 of 106 twice when run alone.
- Portable `--demo` launch (about 22 s, closed through the main window with close-to-tray turned off in the throwaway
  configuration, exit code 0): demo accounts and the three example rules were seeded, rules ran after each account's
  first sync (moves only simulated, nothing executed), and the log has no warnings or errors.
- Not run: real mail servers (no rule server action has run against one), clicking through the running app, Linux, macOS.
- After the second-round review fixes: `dotnet build MailMonitor.slnx --no-incremental` 0 warnings, 0 errors;
  `dotnet test --solution MailMonitor.slnx` with `MAILMONITOR_SCREENSHOTS=1`: 2082 tests, 2081 passed, 0 failed, 1 skipped
  (icon generator). The rules, account-colour and main-window renders were inspected. The portable `--demo` launch was not
  repeated.

Orchestrator verification (2026-12-14, after the final review fixes and the tab-header style fix): `dotnet build
MailMonitor.slnx` 0 warnings, 0 errors; `dotnet test --solution MailMonitor.slnx` with `MAILMONITOR_SCREENSHOTS=1`:
2083 tests, 2082 passed, 0 failed, 1 skipped (icon generator); rules, column chooser, unsaved-changes and account-colour
renders inspected. Portable `--demo` launch: 25 s, 30 log lines, no WRN/ERR/FTL, demo rules written to `settings.json`.
Not run: real mail servers, clicking through the running app.

## Phase 3 to 5 integration (2026-12-13, committed in c032cb2)

| Area | Status | Notes |
| --- | --- | --- |
| Microsoft sign-in (MSAL, WAM or system browser) | Implemented (runtime-unverified) | `MailMonitor.Authentication`: `OAuthTokenService` as `IAccessTokenProvider`, MSAL client per registration, protected token cache (fails closed), XOAUTH2 for `outlook.office365.com` IMAP/POP3. Desktop: parent window handle from the active Avalonia window, wizard page "Sign in" (IMAP recommended, POP3 alternative, Graph hidden), connection test and folders with the token, identity binding (`ProviderAccountId`; an identity already used by another account is refused). **Never run against a real Microsoft account.** The build ships no client ID, so sign-in needs a registration ([authentication/developer-setup.md](authentication/developer-setup.md)); without one the wizard explains this and links to the Advanced settings. |
| Google sign-in (RFC 8252 loopback + PKCE) | Implemented (runtime-unverified) | `MailMonitor.Authentication.Google`. The Gmail API provider does not exist yet, so Gmail OAuth is offered only for IMAP/POP in Advanced mode (own registration) after an explicit full-mailbox (`https://mail.google.com/`) confirmation; standard Gmail uses app-password IMAP. The authorization URL is opened only after its host is checked against the registration. **Never run against a real Google account.** |
| Settings > Advanced: OAuth registrations | Implemented | Lists built-in, release-file, developer-file and user registrations with their source, whether a client ID is set (8-character prefix only) and the sign-in host. Add, edit and remove user registrations (Microsoft, Google, generic https endpoints) with localized validation; the registry reloads without restart. A Google desktop client secret goes to the secret store, never to `settings.json`. Removing a registration in use asks for confirmation. Generic providers can be saved but this build cannot sign in with them. |
| Accounts window sign-in state | Implemented | Badges "Sign-in needed" / "Password missing"; Connection card with Sign in / Sign in again, Sign out (revocation explained per provider, warning when another account shares the identity), registration in use and sign-in host. Sign-out disables the account. |
| PopMan and Thunderbird import | Implemented (synthetic fixtures only) | Infrastructure import service plus the desktop import window: discovery list and Browse, preview with per-item warnings (no passwords imported, plaintext upgraded to TLS, rules in simulation, sign-in needed, duplicates), apply through the shared configuration write gate, result summary and "Open Accounts". Not verified with files from a genuine PopMan 1.3.18 or a real Thunderbird profile (backlog 5.6). |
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
| 2.3 | Password / app-password authentication via `ISecretStore` | Implemented | Credentials only after TLS is established. The wizard and the accounts window store passwords only through `IAccountService` (`SetPasswordAsync`, `UpdateWithPasswordAsync`), and both fail closed (nothing is saved) when the secret store is unavailable or locked. |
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
| System tray | Partial | Tray icon with Open, Refresh all, Pause/Resume and Exit; a click on the icon shows the main window or, when it is in view and has no window of its own open (Settings, a dialog), hides it; close-to-tray, minimize-to-tray and start minimized. Windows only verified through code review and headless tests, not by manual testing. |
| Notifications | Partial | Desktop popup or in-window toast through `NotificationCoordinator` (de-duplication ledger, do-not-disturb, initial-sync suppression, detail hiding). Sound: `NotificationSoundPlayer` plays the Windows notification sounds (rule, then account, then Settings; one per 5 s; silent while the popup is held back; not verified by ear). **No native OS notifications** yet. |
| Rules engine | Implemented (mock provider and fakes only) | `RuleProcessingService` runs rules after every sync cycle before notifications: persisted highlight/category/suppression/sound annotations, background recompute on rule changes, server actions with simulation, Manage/authorization checks, per-run destructive cap, Protect, executed-once ledger and history (SQLite cache schema v2), bounded read-only body fetch for body conditions, JSON rule export/import and PopMan rule text conversion. The desktop UI is described in "Phase 6: rules" above. See [architecture/rules.md](architecture/rules.md). |
| Diagnostics window | Implemented | Account status with localized error category and sanitized detail; copied report is redacted and replaces user-profile paths with `%APPDATA%`-style placeholders. |

## Not started

- Microsoft Graph and Gmail API providers (Phases 3 and 4). OAuth sign-in for IMAP/POP3 exists (see above); Graph is hidden in the wizard.
- Validation of the IMAP/POP3 providers and of account discovery against real servers, DNS and autoconfig hosts.
- Auto-start on Linux and macOS.
- Native OS notifications (Windows toast).
- Signed releases, installing updates from inside the app.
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
