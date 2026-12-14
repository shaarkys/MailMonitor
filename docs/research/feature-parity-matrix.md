# Feature parity matrix: PopMan 1.3.18 to MailMonitor

Status: Phase 0. Research date: 2026-12-09. Baseline: PopMan 1.3.18 (see `docs/research/popman-analysis.md`).

- Phases refer to spec section 21:
  - 0 Research
  - 1 Foundation
  - 2 Generic IMAP/POP3
  - 3 Microsoft
  - 4 Google
  - 5 Migration
  - 6 Background and rules
  - 7 Hardening and packaging
  - 8 Cross-platform
  - 9 Optional
- Status values:
  - **Planned**: will be implemented in the given phase.
  - **Deferred**: possible later; not in the initial release.
  - **Not supported**: deliberately not implemented, with a reason.
- Evidence: the analysis doc sections (§) and the source paths cited there.

## Accounts, protocols and authentication

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| Unlimited accounts | `Acc1..N`, any number (§3.1) | Arbitrary number of accounts (spec 8.1) | 1–2 | Planned |
| POP3 plaintext (`POP3`) | `USER`/`PASS` without TLS, port 110 | POP3 with mandatory STLS, or implicit TLS on 995. No plaintext | 2 | Not supported as plaintext (spec 10). Migrated accounts are upgraded to STLS-required |
| POP3 implicit TLS (`POP3 TLS`, `POP3 SSL` plugin) | SChannel (TLS 1.2 only, strong crypto, trusted + name-matching certificate required) / OpenSSL TLS, port 995 | POP3 over TLS through MailKit | 2 | Planned |
| POP3 APOP (plugin) | MD5 APOP challenge | Normal SASL/`USER`/`PASS` over TLS | 2 | Not supported (obsolete MD5 mechanism; TLS covers the need) |
| IMAP4rev1 / IMAP4rev1 (SSL) (plugin) | c-client plugin; INBOX or a configurable `Mailbox` | Generic IMAP (993 TLS, 143 STARTTLS required), folder discovery, UID/UIDVALIDITY, IDLE | 2 | Planned |
| Protocol plugin DLL interface | Third-party protocol DLLs in `Plugins\` | In-process provider abstraction only; no loading of third-party native DLLs | — | Not supported (security; spec 6 provider abstraction) |
| Gmail "Sign in with Google" (OAuth2 PKCE, loopback) for POP3/IMAP | PopMan's own Google client; refresh token stored as the obfuscated password; broken since Nov 2024 per the author | Google OAuth with MailMonitor's own client; Gmail API, Gmail IMAP/POP3 with XOAUTH2; tokens in the OS vault | 4 | Planned |
| Gmail with app password | Recommended by the author as a workaround (W2) | Gmail IMAP/POP with an app password (legacy mode), where Google still allows it | 2/4 | Planned (subject to current Google policy; verify in the provider docs) |
| Microsoft accounts | Not supported by PopMan (no Microsoft OAuth) | Graph and Microsoft IMAP/POP with OAuth (MSAL) | 3 | Planned (new capability) |
| Password not saved, prompt on connect | Empty `Pass` means a prompt with "remember" | Credential prompt; credentials stored only in `ISecretStore` | 2 | Planned |
| Credential storage | Reversible XOR+Base64 obfuscation in INI/registry | DPAPI / Credential Manager / Keychain / Secret Service; optional encrypted portable vault | 1–2, 8 | Planned (spec 11) |
| Account import from Outlook Express / Windows Mail | Reads the legacy registry / XML | Not planned. PopMan import is the only legacy importer | — | Not supported (obsolete clients) |
| Per-account active flag | `Active` | Enable/disable account (spec 8.1) | 1–2 | Planned |
| Per-account font colour / tray colour | `CustomColor`, `TrayColor` | Account colour or icon (spec 8.1) | 1 | Planned |
| Per-account timeout | `TimeOutVal` (s; default 30 core POP3, 60 plugin protocols) | Per-account network timeout (bounded) | 2 | Planned |
| Per-account AutoCheck interval | `UseCustomInterval`/`CustomInterval` | Per-account sync interval | 2 | Planned |
| Retrieve modes (complete / header+N lines / small complete) | `RetrieveMode`, `Lines`, `MaxSizeOfSmallMails`, `LinesBigMails` | Metadata-first sync with configurable preview fetch (TOP / partial fetch) and size limits | 2 | Planned |
| Limit to newest N messages | Hidden `LimitMessages(Count)` | Max messages per sync / initial-sync window | 2 | Planned |
| UIDL-based delete toggle | `UIDLForDelete` | Always UIDL-based (spec 7.4) | 2 | Not supported as a toggle (always on) |
| Dial-up networking | `DUN` | None (OS network-state awareness only) | — | Not supported (obsolete) |

## Message list and views

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| Message list with columns Attach, From, Subject, Size, To, Date, Account, Sent, Priority, UserAgent, Rules, Sender, FromComplete | Sortable, resizable, reorderable; persisted | Virtualized table with configurable columns (spec 8.2) including account, sender, address, subject, received, size, read, attachment, flag, rule matches, deletion status. Priority, UserAgent and Sent are optional columns | 1–2 | Planned (UserAgent/Priority: Deferred, Phase 9) |
| Unread in bold | `MarkUnread` | Read/unread styling | 1 | Planned |
| Preview pane below or beside | `Preview`, `PreviewLayout` | Optional preview pane with splitter persistence | 1–2 | Planned |
| Tab view per account / grouped tabs | `View\Tabs\TabN` | Account and folder navigation, unified view, account groups | 1 (nav), 9 (groups) | Planned (navigation); Deferred (custom tab groups) |
| Trash tab / hide marked | `TrashTab`, `HideMarked` | Distinct pending/marked-for-deletion state and view (spec 8.3) | 2 | Planned |
| Themes (icon, cursor and toolbar sets) | `Themes\<name>` | Light/dark/system themes; no third-party icon sets | 1 | Planned (OS/app theming); PopMan themes Not supported (licensing; not imported) |
| Fonts and colours of list and message window | `MainWindow`/`MsgWindow` font keys | Accessible font scaling; no free-form font picker initially | 7 | Deferred |
| Window geometry persistence | `MainWindow`, `MsgWindow` | Persist window, splitter and column layout (spec 8.2) | 1 | Planned |
| Keyboard shortcuts (F5, Del, F12, F10, Ctrl+O/S/R, ...) | See analysis §3.3 | Keyboard shortcuts and context menus (spec 8.2); PopMan-compatible key map where it does not conflict | 1–2 | Planned |
| Status bar with state and error | Connecting/Login/Loading; error tooltip | Status bar and per-account status, last error, diagnostics view | 1–2 | Planned |
| Search and filter in list | Not present (rules only) | Search and filtering (spec 8.2) | 2 | Planned (new) |

## Message operations

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| Safe text preview of HTML | HTML parsed to text; links in tooltips; no rendering | Plain-text default preview; safe link display with real destination (spec 8.6) | 2 | Planned |
| View source | F10 | View headers / raw source (bounded) | 2 | Planned |
| Open message window | Separate window | Message detail view/window | 2 | Planned |
| Open attachments | Attachments of fully loaded mails can be opened | Save attachment explicitly; no automatic execution | 9 | Deferred (spec 8.6 forbids executing; explicit save only) |
| Save as .eml / .txt; multi-save with template | `SaveFolder`, `SaveAs`, `FileTemplate` | Download as `.eml` (spec 8.3); `.txt` export and templates optional | 2 (eml), 9 (txt/template) | Planned / Deferred |
| View externally (F11) | Saves `.eml` and opens it with the associated app | Open an explicitly downloaded message externally (spec 8.3) | 2 | Planned |
| Print | Print message (Ctrl+P) | Print | 9 | Deferred |
| Reply (eml / MAPI / mailto / command line) | Hands off to an external client | `mailto:` hand-off only, if any | 9 | Deferred (mailto); MAPI and command-line Not supported (security, portability) |
| Launch email client | From `Software\Clients\Mail` | Open the default mail client | 9 | Deferred |
| Delete = mark, then Empty Trash (F12); Shift+Del immediate | Two-step delete; POP3 `DELE` | Move to Trash (IMAP/Graph/Gmail); POP3 staged delete with confirmation; pending, confirmed and failed states (spec 7.4, 8.3) | 2–4 | Planned |
| Unmark (Ins) | Restore from Trash tab | Restore from Trash where the provider supports it; un-stage for POP3 | 2–4 | Planned |
| Delete confirmations (main / message window) | `ConfirmDeleteMain`/`ConfirmDeleteMsg` | Confirmation for destructive and multi-message operations | 2 | Planned |
| Protect message | Ctrl+T or rule `Protect`; prevents deletion | Local "protected" flag excluded from destructive actions and rules | 6 | Partial: rule action `Protect` implemented (mock/fakes only); manual per-message protect (Ctrl+T) Planned |
| Mark as seen on server (IMAP, F8) | Sets `\Seen` | Mark read/unread on the server (spec 8.3) | 2 | Planned |
| Local read state | `MailCache.dat` | Local state in SQLite, separate from server state (spec 8.3, 13) | 1–2 | Implemented (mock/fakes and SQLite tests): local read/unread for every account, kept across restarts; server state wins when it changes; viewing marks read locally (setting); "new" until seen (PopMan semantics) |
| Copy sender / subject | Partial (via the message window copy) | Copy sender address / subject (spec 8.3) | 2 | Planned |
| Flag / archive / report spam | Not present | Per spec 8.3 where supported | 2–4 | Planned (new) |

## Rules, black list and white list

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| Text-file rules DSL | `Rules.txt`, external editor, auto-reload | Structured rule engine with editor, import/export (spec 8.5); PopMan DSL import | 5 (import), 6 (engine/editor) | Implemented (mock/fakes only) |
| Conditions on header fields / Message / Header / Mail / HTML | Areas | Sender, recipient, subject, headers, content when retrieved, size, age, account, folder, read status | 6 | Planned |
| Predicates contains, equals, begins with, ends with, is empty, not | Case-insensitive | Equals, Contains, StartsWith, EndsWith, IsEmpty, negation | 6 | Planned |
| Whole-word strings `'..'` | PopMan word boundaries | Whole-word matcher (PopMan-compatible boundary option) | 6 | Planned |
| Regex `regex:".."` | `std::wregex` ECMAScript, no timeout | .NET Regex (ECMAScript option) with a timeout (spec 8.5) | 6 | Planned |
| any / all / none of; named lists and strings | Lists and variables | List operators; named reusable lists | 6 | Planned |
| and / or with OR-over-AND precedence | CNF semantics | Explicit boolean tree; importer converts to CNF | 5–6 | Planned |
| Rule attributes Name, Account | Scope to account names | Rule name; account scoping | 6 | Planned |
| Actions MarkForDelete, Delete | Destructive; `Delete` is immediate | Move to Trash / staged POP3 delete; explicit authorization, simulation, caps, imported disabled (spec 8.5, 12) | 6 | Planned (with safeguards) |
| Actions NotNew, Read | Suppress notification; local read | Suppress notifications; mark read | 6 | Planned |
| PlaySound / PlaySingleSound | WAV, deduplicated per check | Play a notification sound (deduplicated) | 6 | Planned |
| Color | List text colour | Highlight message | 6 | Planned |
| PrependSubject | Mutates the displayed subject on every match (not new-only); later rules' `Subject` conditions see the prefixed subject | Assign a local category/label | 6 | Implemented (mock/fakes only; semantic change documented) |
| Protect | Protection from deletion | Protected flag | 6 | Implemented as rule action (mock/fakes only) |
| Open(file, params) | **Executes** a program/document | — | — | Not supported (spec 8.5 forbids executing programs) |
| Print (automatic) | Prints on every match (not new-only) | — | — | Not supported (unattended side effect; manual print Deferred) |
| No stop-processing; all rules always run | — | Priority, ordering, stop-processing, dry-run, history, loop protection, destructive caps (spec 8.5) | 6 | Implemented (mock/fakes only; superset) |
| Rule log (`RuleLogFile.log`) and Rules column tooltip | Explains matches | Rule execution history and match display | 6 | Implemented (mock/fakes only) |
| Add item to Rules list (F9) | Appends to a named list in the file | "Add sender/subject to list" action in the UI | 6 | Planned |
| Black list (block sender) | Address or domain(+subdomains); **auto-delete** by default or mark | Blocked-senders list; Move to Trash; simulation by default; never silent permanent delete | 6 | Planned (safer default) |
| White list (trust sender) | Immune to the black list and destructive/suppress actions | Trusted-senders list with the same immunity | 6 | Planned |

## Background operation, notifications and tray

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| AutoCheck timer | Global minutes interval | Background polling / IDLE / Graph delta | 2, 6 | Planned |
| AutoCheck only while minimized | `AutoCheckMinimized` | — | — | Not supported (continuous monitoring is the design goal) |
| Quiet hours (don't check between) | `SuspendFrom/To` | Do-not-disturb / pause window (spec 8.4) | 6 | Planned |
| Check on startup with delay | `CheckMailOnStartup`, `StartCheckDelay` | Sync on start with delay | 6 | Planned |
| Notification policy (minimized / autochecked / always) | `NotifyCode` | Notification settings; suppression during initial sync (spec 8.4) | 6 | Planned |
| New-mail tip window (detailed, duration) | Custom tip window | OS-native notifications, aggregated; privacy option to hide sender/subject (spec 8.4) | 6 | Planned |
| Balloon tip | Legacy option | OS-native notifications | — | Not supported (OS-controlled) |
| Sound notification (WAV) | `SoundNotify`/`SoundFile` | Configurable notification sound | 6 | Planned |
| Show window on new mail | `ShowMainWnd` | Optional | 9 | Deferred |
| Keyboard LED flash | Scroll/Num/Caps | — | — | Not supported (obsolete; not cross-platform) |
| Notify protected only | `NotifyProtectedOnly` | Rule-based notification suppression | 6 | Planned (via rules) |
| Mute mode | Runtime toggle | Pause notifications / DND | 6 | Planned |
| Tray icon with count (all/new/unread) | Badge with per-account colours | Tray icon with unread/new counter (spec 8.4) | 6 | Partial: number badge for new, unread, new-otherwise-unread or none (setting), tooltip with totals and up to five accounts, "Mark all as seen" in the tray menu; no per-account colours |
| Per-account rotation and advanced tray markers | Rotation interval, coloured markers | Per-account status in the tray menu | 6 | Planned (menu); rotation Not supported |
| Configurable tray mouse actions | Left, middle, right, double | Tray context menu; left-click opens (platform conventions) | 6 | Planned (subset); full mapping Deferred |
| X / Min hides to tray | `XHide`, `MinHide` | Close to tray / minimize to tray (spec 8.4) | 6 | Planned |
| Autostart (`HKCU\...\Run`, `-minimize`) | Registry Run value | Optional autostart after login (per OS), start minimized | 6, 8 | Planned |
| Single instance | Named mutex; second instance shows "Please start one instance only.", then activates the existing window | Single instance per user (spec 8.4) | 1 | Planned |
| Startup password protection | `LastKW`/`CurrPd` | OS account security plus vault unlock for the portable vault | 8 | Not supported as an app password (spec 11; no weak app password) |

## Platform, distribution and other

| PopMan feature | PopMan behavior | MailMonitor planned equivalent | Phase | Status |
|---|---|---|---|---|
| Portable mode (`PopMan.ini` + `Data\`) | INI next to the exe | Portable ZIP with an app-local data directory; encrypted portable vault | 7 | Planned |
| Registry-based installed mode | `HKCU\Software\PopMan` | Per-user app data directory (no registry settings) | 1 | Planned (different storage) |
| 27 UI languages per W2 (`.lng`; 1.3.18 ZIP ships 25 translations + built-in English, no Tamil) | Text translation files | .NET resource-based localization | 1, 7 | Planned (PopMan `.lng` files Not reused; licensing) |
| Logging (traffic / compact) | `PopManLogFile.log` (traffic mode masks only `PASS `; Gmail `AUTH XOAUTH2` bearer tokens are logged unmasked) | Structured diagnostics without secrets (spec 15) | 1 | Planned |
| Daily update check | Contacts ch-software.de | Signed update check, opt-in or opt-out (spec 16) | 9 | Deferred |
| Command line `-minimize` | Start minimized | `--minimized` (or equivalent) | 6 | Planned |
| Help file (CHM) | Windows HTML Help | Markdown/HTML user docs | 7 | Planned |
| Windows only (WINE on Linux) | MFC/Win32 | Windows primary; Linux/macOS native (Avalonia) | 8 | Planned |
| PopMan settings migration | — (n/a) | Migration wizard, settings-only (`docs/migration/popman.md`) | 5 | Planned |
