# PopMan functional analysis, licensing and research limitations

Status: Phase 0 research deliverable. Research date: 2026-12-09.
Scope: the original PopMan by Christian Hübner (https://www.ch-software.de/popman/). This document records **facts** for a clean-room, independent reimplementation ("MailMonitor"). No PopMan source code is copied here, and none may be copied into MailMonitor.

Related documents:

- `docs/research/feature-parity-matrix.md`: feature-by-feature mapping to MailMonitor phases.
- `docs/migration/popman.md`: configuration format and migration design.
- `docs/migration/compatibility-matrix.md`: verified PopMan versions and formats.

---

## 1. Sources and evidence

All downloads were stored as untrusted data under the session scratchpad (`.../scratchpad/research/popman/`). Nothing was built, installed or executed. CHM content was extracted with 7-Zip as an archive; it was not opened in a help viewer.

| ID | Source | Retrieved | Notes |
|---|---|---|---|
| W1 | https://www.ch-software.de/popman/ (index.htm) | 2026-12-09 | Feature summary, "Copyright 2002-2022" footer |
| W2 | https://www.ch-software.de/popman/download.htm | 2026-12-09 | Current download 1.3.18, Gmail OAuth notice, 27 languages, portable ZIP note, help files (English `PopMan.chm`, Portuguese `PopManPortuguese.chm`). Live re-check 2026-12-09: page byte-identical (SHA-256) to the saved copy |
| W3 | https://www.ch-software.de/popman/changelog1.3.htm | 2026-12-09 | 1.3 change log 1.3.1 (2010-04-12) to 1.3.18 (2023-03-23) |
| W4 | https://www.ch-software.de/popman/privacypolicy.htm | 2026-12-09 | Local storage, Google refresh-token handling, daily update check. "Last updated: June 3, 2022" |
| W5 | https://www.ch-software.de/popman/screenshots.htm | 2026-12-09 | Screenshot captions only |
| Z1 | https://ch-software.de/popman/download/PopManSrc.zip | 2026-12-09 | 569,975 bytes (HTTP HEAD re-check 2026-12-09: `Content-Length: 569975`, `Last-Modified: Thu, 23 Mar 2023 22:21:59 GMT`), SHA-256 `0B66CD4FA727963AB483B91851B0934BCAFE88759F9DC5F646041069CAC7F2E4`. Flat C++/MFC source tree, no plugin sources |
| Z2 | https://www.ch-software.de/popman/download/PopMan.zip | 2026-12-09 | 5,212,486 bytes, SHA-256 `B98C61AE7FE19D01F91D3201CAF9B3B0AB9A275A5F086ACFBB20B7713198DBCA`. Portable binary distribution. `PopMan.exe` FileVersion 1.3.18.0 |
| Z3 | https://www.ch-software.de/popman/download/PopMan.chm | 2026-12-09 | 541,567 bytes, SHA-256 `689C774704CB9764D8070D4BDEAE98413FF39CDD793D934F932CC1D29D2D8AC6`. English help. The same file is in Z2 |

Citation convention used below: `Z1:Settings.cpp` means the file at that relative path inside `PopManSrc.zip`. `Z2:Plugins/ReadMe.txt` means a path inside `PopMan.zip`. `Z3:html/Rules.htm` means a page inside the CHM.

### 1.1 Version correspondence

- The source in Z1 declares version **1.3.18**, not beta, with update date `03/23/2023` (`Z1:PopMan.h`, constants `cstAppVersion` and `szPopManUpdated`).
- The download page offers "PopMan 1.3.18" (W2). The change log's newest entry is "1.3.18 2023-03-23" (W3).
- `Z2:PopMan.exe` reports FileVersion `1.3.18.0` (read from PE version metadata; not executed).
- **Conclusion:** Z1, Z2 and Z3 correspond to PopMan 1.3.18. No newer version was found on the official site as of 2026-12-09.

---

## 2. Product summary

PopMan is a Windows (MFC, C++) "POP3 and IMAP4 manager". It lists messages waiting on the server without downloading complete mailboxes, previews them safely as text, deletes unwanted mail directly on the server, applies text-file rules and black or white lists, and monitors accounts in the background from the system tray (W1; `Z3:html/WhatIs.htm`; `Z3:html/WhyUse.htm`).

- Platforms: Windows XP or later; Linux via WINE (W1, W2; `Z3:html/SysRequirements.htm`).
- Price and model: freeware/donation (W1 donation link). The licence is GPL (section 7).
- Privacy: all data is stored locally. There is no advertising and no usage statistics. A daily update check contacts ch-software.de and can be disabled (W4; `Z1:AutoUpdate.cpp` URLs `https://www.ch-software.de/popman/updateinfo.dat`, `currRelease.info`, `currBeta.info`).

---

## 3. Functional inventory (user-visible)

### 3.1 Accounts and protocols

| Protocol name (as stored) | Implemented by | Transport and auth | Default port | Evidence |
|---|---|---|---|---|
| `POP3` | Core (`CPOP3Account`) | Plain TCP; `USER`/`PASS`, or `AUTH XOAUTH2` if the stored secret carries the Gmail OAuth prefix | 110 | `Z1:POP3Account.h` `GetProtocolName`; `Z1:POP3Account.cpp` `ConnectAndLogin`; `Z1:DlgAccount.cpp` |
| `POP3 TLS` | Core | **Implicit TLS** from connect, via Windows SChannel (`Z1:TLS/*`). Not STLS. Manual certificate-chain policy check (`CertVerifyCertificateChainPolicy`, SSL policy) | 995 | `Z1:SyncTlsSocket.cpp` `Connect`; `Z1:TLS/SSLClient.cpp`; `Z1:TLS/CertHelper.cpp`; W3 1.3.7 |

`POP3 TLS` SChannel details (`Z1:TLS/SSLClient.cpp` credential setup; `Z1:SyncTlsSocket.cpp` `IsCertAcceptable`): `grbitEnabledProtocols = SP_PROT_TLS1_2_CLIENT` (TLS 1.2 only; no TLS 1.3), flags `SCH_CRED_MANUAL_CRED_VALIDATION | SCH_CRED_NO_DEFAULT_CREDS | SCH_USE_STRONG_CRYPTO`. The manual validation callback accepts a server certificate only if it is both trusted and name-matching (`return trusted && matchingName;`). No accept-anyway override was found in the core callback. Client certificates are not used (the `SelectClientCertificate` hook assignment is commented out).
| `POP3 SSL`, `POP3 APOP`, `POP3 SSL+APOP` | Plugin `Plugins/ProtocolPOP3SSL.dll`: Delphi 5 + Indy + OpenSSL 1.0.2u (`libeay32.dll`/`ssleay32.dll` 1.0.2u). Based on PopTray work | SSL/TLS (OpenSSL); APOP | 995 / 110 / 995 | Static string scan of `Z2:Plugins/ProtocolPOP3SSL.dll` (`",POP3 SSL:995,POP3 APOP:110,POP3 SSL+APOP:995"`); `Z2:Plugins/ReadMe.txt`; W2 (1.3.16 note) |
| `IMAP4rev1`, `IMAP4rev1 (SSL)` | Plugin `Plugins/ProtocolIMAP4rev1.dll`: UW c-client based ("Copyright 1988-2007 University of Washington", Apache-2.0 notice). Author Sebastian Schuberth | IMAP4rev1; STARTTLS and XOAUTH2 strings present | 143 / 993 | Static strings in `Z2:Plugins/ProtocolIMAP4rev1.dll`; `Z2:Plugins/ReadMe.txt`; `Z1:DlgAccImport.cpp` `AddAccount` (maps port 993 to `IMAP4rev1 (SSL)`, other ports to `IMAP4rev1`) |

Notes:

- Protocol plugins are DLLs in `<app>\Plugins`. Their names come from the plugin at runtime. An account whose protocol has no loaded plugin still loads, but PopMan shows an error (`Z1:PopManDoc.cpp` `LoadAccount`; `Z1:Plugin.h`).
- The plugin **source code is not included** in `PopManSrc.zip`. The IMAP plugin's embedded PDB path is `D:\PopMan\PopManSrc\Plugins\IMAP4rev1\Release\ProtocolIMAP4rev1.pdb` (static string in `Z2:Plugins/ProtocolIMAP4rev1.dll`): a `Plugins` subfolder inside the author's PopManSrc tree that was left out of the published Z1. Either way the plugin source is unavailable. Plugin behaviour is therefore only partially verifiable (section 9).
- **Gmail OAuth2** was added in 1.3.13 (2022-05-26) and extended to POP3 in 1.3.15 (W3). The flow is:
  - Authorization-code flow with PKCE S256.
  - Loopback redirect `http://127.0.0.1:<free port>/`.
  - Authorization endpoint `https://accounts.google.com/o/oauth2/v2/auth`.
  - Scopes `https://mail.google.com/` and `profile` (authorization request `scope=<escaped https://mail.google.com/>%20profile`). The token request sends an empty `scope=` parameter (`Z1:OAuth2.cpp`, authorization-request and token-request `Format` calls).
  - `login_hint`.
  - Token endpoints `oauth2.googleapis.com/token` and `www.googleapis.com/oauth2/v4/token`.
  - The app's own client ID and secret are embedded in the binary (`Z1:OAuth2.cpp`; the values are deliberately not recorded here).
- The resulting **refresh token is stored as the account password** with the prefix `OAUTH2:GMAIL:` (`Z1:OAuth2.h`; `Z1:DlgAccount.cpp` `OnGotSignInResult`; W4). Access tokens are kept in memory only (W4).
- The "Sign in with Google" button is **shown** when the lowercased server name contains `.gmail.`; visibility depends only on the server name. It is **enabled** only when the user name contains `@` at index > 0 (`Z1:DlgAccount.cpp` `OnCheckVisibilityGoogleSignIn`).
- W2 states: "Access to Google GMail via OAuth2 stopped working in November 2024". It recommends a Google App Password instead. The cause is not stated (UNVERIFIED; likely client verification or policy).
- **No Microsoft or Outlook OAuth support** exists in PopMan 1.3.18. No Microsoft endpoints appear in `Z1:OAuth2.cpp`, and none are documented in W1 to W4.
- Account fields:
  - Name, protocol, server, port, user, password.
  - Active flag.
  - Custom font colour and tray-circle colour.
  - "Use UIDL when deleting".
  - Per-account AutoCheck interval.
  - Server timeout.
  - Retrieve mode: all complete, header plus N lines, or small mails complete.
  - A hidden "only newest N messages" limit.
  - A plugin parameter string.

  Sources: `Z1:Account.h`, `Z1:Account.cpp`, `Z1:POP3Account.cpp`, `Z1:PluginAccount.cpp`, `Z3:html/SetupAccounts.htm`.
- An empty password means **prompt on each connect**. The prompt dialog has a "remember" option (`Z1:POP3Account.cpp`; `Z1:PopManDoc.cpp` `GetAccountPass`; `Z3:html/SetupAccounts.htm`).
- Account import is available from Outlook Express (`HKCU\Software\Microsoft\Internet Account Manager\Accounts`) and from Windows Mail XML account files (`%LOCALAPPDATA%\Microsoft\Windows Mail\`) (`Z1:DlgAccImport.cpp`; W3 1.3.1).
- An unlimited number of accounts is supported. They are stored as `Acc1..AccN` (see the migration doc).

### 3.2 Retrieval model

- POP3 uses `STAT`/`LIST`/`UIDL`/`TOP`. Messages are listed newest-first. The `TOP` capability is auto-detected (`TopSupported`), as is a header-strictness fallback (`StrictHeaderCheck`) (`Z1:POP3Account.cpp`).
- Retrieve modes per account:
  - `0` all complete.
  - `1` header plus `Lines` lines.
  - `2` (default) mails smaller than `MaxSizeOfSmallMails` KB complete, otherwise header plus `LinesBigMails` lines.

  Sources: `Z1:Account.h` enum `RETRIEVE_MODE`; defaults in `Z1:Account.cpp`.
- Read and unread state is kept locally in `MailCache.dat`, keyed by an obfuscated per-message signature plus user and server. It is not a server flag (`Z1:PopManDoc.cpp` `LoadMailCache`/`SaveMailCache`; `Z1:Mail.cpp`).
- For IMAP accounts, "Mark as seen on server" (F8) sets `\Seen` (W3 1.3.2; `Z3:html/Shortcuts.htm`).
- Dial-up networking integration is present (`DUN` setting; `Z3:html/OptionGeneral.htm`).

### 3.3 Main window

- A list view with sortable, resizable and reorderable columns: `Attach`, `From`, `Subject`, `Size`, `To`, `Date` (received), `Account`, `Sent`, `Priority`, `UserAgent`, `Rules`, `Sender`, `FromComplete` (`Z1:MailList.cpp` column table; W3 1.3.18 added Sender and From <Sender>).
- Unread messages are shown in bold (option). There are per-account font colours, and rule `Color()` can override them.
- There is an optional preview pane, placed below or beside the list (`PreviewLayout`), and a status bar and toolbar (`Z1:MainFrm.cpp`; `Z3:html/OptionView.htm`).
- **Tab view:**
  - One tab per account, or accounts grouped into tabs. Tabs can be joined, separated or renamed.
  - Single-line or multi-line tabs.
  - A separate **Trash tab** for messages marked for deletion, or an option to hide them.

  Sources: `Z1:PopManView.cpp`; `Z3:html/ArrangeTabs.htm`; `Z3:html/MainWnd.htm`.
- Menus and actions (`Z3:html/MainWnd.htm`; `Z3:html/Shortcuts.htm`):

  | Action | Key |
  |---|---|
  | Accounts | — |
  | Update | F5 |
  | Cancel | Esc |
  | Open | Ctrl+O |
  | Source | F10 |
  | Save As | Ctrl+S |
  | Reply | Ctrl+R |
  | Block sender | — |
  | Trust sender | — |
  | Delete | Del |
  | Empty Trash | F12 |
  | Mark as seen on server (IMAP) | F8 |
  | Add item to Rules list | F9 |
  | View externally (`.eml`) | F11 |
  | Toggle tab view | Ctrl+M |
  | Launch email client | Ctrl+E |
  | Hide to tray | Shift+Esc |
  | Protect message | Ctrl+T |
  | Select All | — |
  | Print (message window) | Ctrl+P |

  Protect (Ctrl+T) is from W3 1.3.1, View externally from W3 1.3.16, and Select All from W3 1.3.18.
- Themes: the icon, cursor and toolbar sets live in `<app>\Themes\<name>` (`Z1:PopMan.cpp`; `Z3:html/MainWnd.htm`).

### 3.4 Message window and safe preview

- HTML is never rendered. Text and links are extracted, and link targets are shown in tooltips. Images and formatting are not displayed (`Z3:html/ViewMails.htm`; W1).
- The window shows a header block (From with address, To, Date, Subject), Find and Find next, Copy, Font, Print, Source, Save As, Reply, Delete, and "Add item to Rules list" (`Z3:html/MessageWnd.htm`).
- Attachments of completely loaded messages are listed and can be opened (`Z1:Attachment.cpp`; W3 1.3.6). MailMonitor must not open them automatically (spec 8.6).

### 3.5 Deletion semantics

- By default, Delete only **marks** a message for deletion. The message appears struck through and moves to the Trash tab. Ins unmarks it.
- **Empty Trash** (F12) deletes all marked messages on the server.
- Shift+Delete deletes immediately. The `MarkDelete` option can make immediate deletion the default.
- Confirmations are configurable separately for the main window and for the preview/message window.
- Deletion is permanent. The one-line log file can help identify lost mail.

  Sources: `Z3:html/DeleteMails.htm`; `Z3:html/OptionGeneral.htm`.
- POP3 deletion uses UIDL verification (`UIDLForDelete`, default on) and checks list integrity (`Z1:Account.cpp` `VerifyIntegrity`; `Z1:POP3Account.cpp`).
- "Protected" messages cannot be deleted by accident (context menu, Ctrl+T, or the rule action `Protect`) (W3 1.3.1).

### 3.6 Black list and white list

- Files: `BlackList.dat` and `WhiteList.dat` in the data folder. They hold one entry per line. An entry containing `@` (not at position 0) is an address; otherwise it is a domain (`Z1:MailAddressFilterList.cpp`).
- Matching:
  - The sender From address is compared case-insensitively.
  - A domain entry matches the domain exactly or any subdomain (suffix preceded by `.`).
- Black list: by default, mail from a listed sender is **deleted from the server automatically**. With `MarkBlackListedMail=1` it is instead marked for deletion, marked read and treated as not new (`Z1:PopManDoc.cpp` `OnNewMail`; `Z3:html/MainWnd.htm`).
- White list: senders are immune to the black list and to the rule actions `MarkForDelete`, `NotNew`, `Read` and `Delete`. Other actions still apply (`Z1:Rule.cpp` `CRule::Apply`; `Z1:PopManDoc.cpp` `OnNewMail`; W3 1.3.18).

### 3.7 Rules engine

- A plain-text DSL file: `Rules.txt` by default, or the name in `RulesFileName`, in the data folder.
- It is edited in an external text editor ("Tools > Rules...") and reloaded automatically when its modification time changes (`Z1:Rule.cpp` `CheckReload`; `Z3:html/Rules.htm`).
- `ExampleRules.txt` is shipped (`Z2:ExampleRules.txt`).
- Full grammar facts are in `docs/migration/popman.md` section 6.
- Conditions:
  - "Where" areas: any header name, or the special areas `Message`, `Header`, `Mail` and `HTML`. `<Name>` means a raw (undecoded) header.
  - Predicates: `contains`, `equals`, `begins with`, `ends with`, `is empty`, each optionally negated with `not`.
  - Quantors: `any of`, `all of`, `none of`.
  - Strings: substring (`"..."`), whole word (`'...'`), and `regex:"..."`.
  - Areas can be combined with `or`, `and`, or `+` (concatenation).
  - Conditions are combined with `and`/`or`. **OR binds more strongly than AND.**
  - Rules can carry the attributes `[Name=..., Account=...]`.
  - Named strings and lists can be defined.
- Actions: `MarkForDelete`, `NotNew`, `Read`, `Delete`, `PlaySound(file)`, `PlaySingleSound(file)`, `Open(file[,params])` (executes a program or document), `PrependSubject(text)`, `Protect`, `Color(RRGGBB)` (1.3.17), and `Print` (1.3.18). Sources: `Z1:Rule.cpp` `ParseActions`; W3.
- All rules are evaluated in file order. There is no "stop processing". The `NotNew` result is OR-combined across rules (`Z1:Rule.cpp` `CRulesManager::Apply`).
- **Subject mutation is visible to later rules.** `PrependSubject` calls `SetSubject` on the mail object, and the `Subject` area is read back from that object (`Z1:Rule.cpp` `CRule::Apply`, `GetAreaTextOfMail`). A later rule's `Subject` condition therefore sees the prefixed subject; rule order matters.
- **New-only gating of actions** (`Z1:Rule.cpp` `CRule::Apply`, guard `bNewOriginal`): `PlaySound`, `PlaySingleSound` (additionally only while `m_SoundCache` is empty) and `Open` run only when the message was new when the rule started. `Print` and `PrependSubject` have no such guard and run on every match, including messages that are not new. How often `Apply` is re-invoked for an already-listed message was not traced (UNVERIFIED).
- A rule log is kept in `RuleLogFile.log` (optional, with a size limit). A "Rules" column has a tooltip explaining why a rule matched (W3 1.3.8).

### 3.8 Background monitoring, notification and tray

- AutoCheck:
  - Global interval in minutes (`UpdateInterval`, default 10).
  - Optional per-account intervals (`CustomAutoCheck` plus the per-account keys).
  - "Only while minimized".
  - A "don't check between" quiet window (`SuspendFrom`/`SuspendTo`, seconds since midnight; default 20:00 to 08:00).
  - A check at startup after a delay in seconds (default 60).

  Sources: `Z1:PopManDoc.cpp`; `Z3:html/OptionAutoCheck.htm`; `Z3:html/OptionGeneral.htm`.
- Notification:
  - When: Only minimized, AutoChecked-or-minimized (default), or Always.
  - A WAV sound (`SoundNotify`/`SoundFile`).
  - Optionally show the main window.
  - A new-mail tip window (detailed with sender and subject, or a balloon tip; duration in seconds, default 900).
  - Flashing a keyboard LED (Scroll, Num or Caps).
  - "Notify for protected messages only".
  - A non-persistent mute mode.

  Sources: `Z1:PopManDoc.h`; `Z1:PopManDoc.cpp`; `Z1:NewTip.cpp`; `Z3:html/OptionNotification.htm`.
- Tray:
  - A message-count badge showing All, Unread (default) or New messages.
  - Per-account rotation with an interval in 1/10 s (default 25).
  - Coloured per-account circles and "advanced account info" markers.
  - Configurable left, middle, right and double-click actions: Nothing, ShowWindow, CheckMail, PopUpMenu, RunEmailClient, CheckAndShow, ToggleWindow, ToggleAutoCheck, ShowMailInfo.
  - A double-click delay.
  - X-button and Min-button hide to tray.

  Sources: `Z1:PopManDoc.h` enums; `Z1:MainFrm.cpp`; `Z3:html/OptionTray.htm`; `Z3:html/OptionMouseActions.htm`.
- Startup:
  - Optional autostart through `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `PopMan`, data `<app dir>\PopMan.exe -minimize` written **without quotes**, even when the path contains spaces (`GetAppPath()` + `\PopMan.exe -minimize`).
  - Single instance through a named mutex (`PopMan-3D27B5E3-...`). A second instance first shows the message box "Please start one instance only." (translated via `i18n`), then restores and activates the existing main window, then exits.
  - An optional startup password (application password protection).

  Sources: `Z1:PopManDoc.cpp` `SetAutoStart`; `Z1:PopMan.cpp` `InitInstance`.

### 3.9 Email-client integration

- A system email client can be launched (from `Software\Clients\Mail`). PopMan can then quit, hide to tray, or do nothing.
- Reply options: temporary `.eml`, MAPI (default), `mailto:`, or a command line with `[TO]`/`[SUBJECT]` placeholders. The default is `mailto:[TO]?subject=[SUBJECT]`.
- Additional options are HTML line breaks and "enforce address".

  Sources: `Z1:PopManDoc.cpp`; `Z3:html/OptionEmailClient.htm`.
- Messages can be saved as `.eml` or `.txt`, including multi-save with a file-name template (`Z3:html/SaveMails.htm`).

### 3.10 Logging

- `PopManLogFile.log` records either the full protocol traffic or one compact line per new mail. Compact mode is the default; the compact line includes rule, black-list and white-list information. The size limit defaults to 750 KB.
- `RuleLogFile.log` has a default limit of 250 KB.

  Sources: `Z1:PopManDoc.cpp` constructor; `Z3:html/OptionLogging.htm`.
- **Security note:** full traffic logging (`CompactLogging=0`) records server dialogue. `Z1:PopManDoc.cpp` `OnDataTraffic` masks only client data that begins with `PASS ` (replaced by `PASS ******`). The Gmail OAuth login `AUTH XOAUTH2 <base64 of user=...^Aauth=Bearer <access token>...>` (`Z1:POP3Account.cpp`) goes through the same path (`Z1:Account.cpp` traffic callbacks) and is **not masked**, so `PopManLogFile.log` can contain Google bearer access tokens (Base64-wrapped). Plugin-protocol traffic logging was not examined. MailMonitor must never read or import PopMan log files and must never log secrets (spec section 15).

### 3.11 Languages

- W2 lists 27 languages (including English and Tamil). The portable 1.3.18 ZIP ships only **25** translation files plus the `Translation.lng` template in `Z2:Languages/`: Bulgarian, Catalan, Chinese, `Chinese_TW`, Croatian, Czech, Danish, Dutch, Estonian, French, German, Greek, Hungarian, Italian, Japanese, Lithuanian, Norwegian, Polish, Portuguese, Russian, Slovak, Spanish, Swedish, Turkish, Ukrainian. English is built in; there is no `Tamil.lng` in Z2. File stems are English language names except `Chinese_TW`.
- The format is an INI-like `[File Info]` section (Language, Author, Email, Date, Comment, LangID) and a `[Translations]` section with `English<=>Translated` lines (`Z2:Languages/ReadMe.txt`; `Z2:Languages/German.lng` header).
- The file name is stored in `Settings\Translation`. If it is absent, the Windows user default language is used.

### 3.12 Storage modes (portable or installed)

- **Installed (default):**
  - Settings are in the registry under `HKCU\Software\PopMan`.
  - Data files are in `%APPDATA%\PopMan\` (`CSIDL_APPDATA` + `PopMan`).
- **Portable:** if a file named `PopMan.ini` exists next to `PopMan.exe`:
  - Settings go to that INI file.
  - Data files go to `<exe dir>\Data\`.
  - If the INI is 0 bytes at startup, PopMan first copies the registry tree and the data files from the installed locations.
  - The portable ZIP ships an empty `PopMan.ini`.
  - **Import artefacts** (`Z1:PopMan.cpp` `ImportRegistrySettings`): string values are read raw with `CRegistryKey` and written through `CSettingsKey::SetValue`, which masks `§`, CR and LF (`§§`, `§r`, `§n`; `Z1:Settings.cpp`). Because registry-mode values are already masked by the same `SetValue`, the import **double-masks** them: a registry value `§n` becomes `§§n` in the INI and reads back as the literal text `§n` instead of a line break. Strings of 300 or more TCHARs are silently dropped (see the next item).
- **Registry string read limit:** `Z1:RegKey.cpp` `CRegistryKey::QueryValue(LPCTSTR, CString&)` uses a fixed `TCHAR Buf[300]`. A `REG_SZ` of 300 or more TCHARs including the terminating NUL fails (`ERROR_MORE_DATA`) and is treated as absent. Because `CAccount::ReadSettings` returns failure when `Pass` is absent, an account whose obfuscated `Pass` is that long is rejected in registry mode. The obfuscated form is Base64 (`Z1:StrFunctions.cpp` `Crypt`, no line breaks), so this needs a plaintext secret of more than 222 characters; typical Gmail refresh tokens are shorter (token length is not specified by Google; UNVERIFIED). MailMonitor's registry reader must not inherit this limit.

  Sources: `Z1:PopMan.cpp` `InitInstance`/`GetAppDataPath`/`GetGlobalAppDataPath`/`ImportRegistrySettings`/`ImportDataFile`; `Z2:HowSettingsAreStored.txt`; `Z2:PopMan.ini` (0 bytes); W2.
- Details are in `docs/migration/popman.md`.

### 3.13 Command line

| Argument | Effect | Evidence |
|---|---|---|
| `-minimize` (the **entire** command line must equal this string) | Start minimized without activation; used by the autostart entry | `Z1:PopMan.cpp` (`_tcscmp(m_lpCmdLine, "-minimize")`) |
| `-updatesuccess` (entire command line) | Shows the "successfully updated" message (legacy auto-update) | `Z1:PopMan.cpp` |
| Standard MFC shell commands | `CCommandLineInfo`/`ProcessShellCommand` (no PopMan-specific semantics found) | `Z1:PopMan.cpp` |

No other documented command-line options were found (W1 to W4, Z3).

### 3.14 Auto-update

- The built-in auto-update was removed in 1.3.2 (W3). The program still runs a daily version check that can be disabled (`CheckForUpdates`, `LastUpdateCheck`, `LatestVersion`, `LatestBetaVersion`) (W4; `Z1:PopManDoc.cpp`; `Z1:AutoUpdate.cpp`).

---

## 4. Typical UX workflow (observed from help and source)

1. First run. If no `Accounts` key exists, PopMan offers to import from Outlook Express or Windows Mail (`Z1:PopMan.cpp`). Otherwise the user adds accounts in File > Accounts.
2. Update (F5), or AutoCheck: headers and partial bodies are listed in the message table, newest first. The status bar shows the state (Connecting, Login, Loading) and any errors.
3. Rules, the black list and the white list run on each newly listed message. They can mark the message, delete it immediately, mute it, colour it, play a sound, and so on.
4. The user previews messages in the pane or message window as safe text and inspects the source if needed.
5. The user deletes messages. They are marked and moved to Trash; Empty Trash (F12) performs the server deletion. Shift+Del deletes immediately.
6. PopMan runs in the tray. On new mail it shows the tip window, plays a sound, updates the badge and flashes the LED. The user may launch the real mail client.

---

## 5. Notable behaviours and pitfalls relevant to MailMonitor

- **Silent destructive defaults:**
  - The black list deletes on the server by default.
  - Rules can `Delete` immediately.
  - `Open(...)` executes arbitrary programs.

  MailMonitor spec 8.5 forbids executing programs and requires destructive rules to be imported disabled or in simulation mode.
- **Credential storage is not secure.** Passwords and Google refresh tokens are kept in `Pass`; the app password is kept in `CurrPd`. Both use reversible obfuscation with a hardcoded static key (section 8; `docs/migration/popman.md` section 8).
- **Plaintext POP3 is a first-class option** (`POP3`, port 110, `USER`/`PASS` without TLS). MailMonitor must not silently import this as an insecure connection (spec section 10).
- **The OR-over-AND precedence** in rules is non-standard. It is documented in a source comment in `Z1:Rule.cpp` ("OR has a stronger binding than AND") and is easy to mistranslate.
- **Read state is local and keyed by an obfuscated signature** (subject, date and Message-ID). It is not transferable (`Z1:Mail.cpp`).
- **INI writing rewrites the whole file on exit.** Running PopMan concurrently with a migration can produce an inconsistent snapshot (`Z1:Settings.cpp` `Close`/`SaveIniFile`).

---

## 6. Third-party and embedded components (inventory)

| Component | Location | Licence or notice found | Evidence |
|---|---|---|---|
| PopMan core (most `.cpp`/`.h`) | Z1 root | GPL v2 **or (at your option) any later version**; "Copyright (C) 2002-2010 Christian Hübner … All Rights Reserved." in headers | File headers, e.g. `Z1:PopMan.cpp`, `Z1:Settings.cpp` |
| GPL v2 text | `Z1:license.txt`, `Z2:License.txt`, `Z3:html/License.htm` | GNU GPL Version 2, June 1991 | Files |
| `MessageBoxDialog.*` | Z1 | "Copyright (c) 2004 Michael P. Mehl", "Mozilla Public License Version 1.1a" | Header |
| `NTKbdLites.*` | Z1 | "Copyright 1999 Mark J. McGinty … Free Usage granted to the public domain" | Header |
| `FixTB.*`, `StaticLink.*` | Z1 | Microsoft Systems Journal 1997/1998, Paul DiLascia. No licence statement | Header |
| `htmlhelp.h`, `htmlhelp.lib` | Z1 | "Copyright (c) 1996-1997, Microsoft Corp." (SDK redistributable; terms not stated) | Header |
| `GBK/*.h` | Z1 | GNU LIBICONV, GNU Library GPL v2 or later | `Z1:GBK/gbk.h` header |
| `TLS/*` (SChannel client), `OAuth2.*`, `sha-256.*`, `UniquePtr.h`, `PrintMail.*`, `GeneratedCodepages.h` | Z1 | **No licence or copyright header.** Origin UNVERIFIED (`sha-256.cpp` cites Wikipedia pseudo-code) | Headers absent |
| `ProtocolPOP3SSL.dll` | Z2 binary only | Based on PopTray (Renier Crause); Delphi/Indy; licence UNVERIFIED | `Z2:Plugins/ReadMe.txt`; static strings |
| `ProtocolIMAP4rev1.dll` | Z2 binary only | UW c-client (Apache License 2.0 notice in binary); plugin author Sebastian Schuberth; plugin licence UNVERIFIED | `Z2:Plugins/ReadMe.txt`; static strings |
| OpenSSL `libeay32.dll`/`ssleay32.dll` 1.0.2u | Z2 | OpenSSL/SSLeay dual licence (version from PE metadata). OpenSSL 1.0.2 is end-of-life upstream | PE FileVersion |
| Themes | Z2 `Themes/*` | e.g. Nuvola: LGPL 2.1 (`Themes/Nuvola/license.txt`); FarmFresh: icons CC BY 4.0 (Fatcow) per `_readme.txt` | Files |
| Translations `.lng` | Z2 `Languages/*` | No explicit licence statement; various authors | Files |

---

## 7. Licensing assessment (facts, not legal advice)

1. **Licence of the PopMan source.**
   - PopMan-authored source files are licensed under the **GNU GPL version 2 or (at your option) any later version** (headers in Z1, for example `Z1:PopMan.cpp`).
   - The verbatim GPL v2 text is included (`Z1:license.txt`).
   - The help file's licence page states "PopMan is licensed under the GPL" (`Z3:html/License.htm`), and `Z2:ReadMe.txt` repeats the GPL v2-or-later notice with "Copyright (C) 2002-2023".
   - The website pages (W1, W2) carry only a copyright footer and do not restate the licence.
2. **Redistribution obligations** if anyone redistributes PopMan or a derivative work (GPL v2 sections 1 to 3):
   - Keep copyright and licence notices.
   - Provide the complete corresponding source, or a written offer.
   - License derivative works as a whole under the GPL.
   - Mark modified files.
3. **Reuse permission.** The GPL permits reuse of PopMan code only in GPL-compatible, GPL-licensed derivative works. Embedded third-party parts carry their own terms (MPL 1.1a, LGPL, public domain, unlicensed MSJ samples, files without notices), so they are not uniformly reusable. Note: the FSF lists MPL 1.1 as GPL-incompatible (https://www.gnu.org/licenses/license-list.html#MPL), but `Z1:MessageBoxDialog.cpp` offers an LGPL 2.1 alternative in its header, which the same FSF entry says makes such a part GPL-compatible when chosen. Irrelevant for MailMonitor (no code reuse), recorded for completeness.
4. **Project decision (binding for MailMonitor): clean-room, no code reuse.**
   - MailMonitor must not copy, translate or paraphrase PopMan source code, resources, themes, icons, help text or translation files.
   - Interoperability facts may be used to read legacy configuration files: file names, section and key names, value encodings, and rule-language syntax as documented to end users. This is ordinary interoperability information and is recorded here without code. Whether specific facts are protectable in a given jurisdiction is a legal question and UNVERIFIED; obtain legal review before release.
5. **Names and branding.** Do not use "PopMan" as a product name or imply endorsement. Factual references such as "imports PopMan settings" are a separate trademark and descriptive-use question; obtain legal review (UNVERIFIED).
6. **OAuth client credentials.** PopMan embeds its own Google OAuth client ID and secret (`Z1:OAuth2.cpp`). MailMonitor must **not** extract, record or reuse them (spec 12, "Credential handling"; binding amendment).
7. **Shipped binaries.** Nothing from Z2 (PopMan.exe, plugins, OpenSSL DLLs, themes) may be redistributed with or loaded by MailMonitor.

---

## 8. Credential storage characterization (summary)

- The account `Pass` value and the application startup password `Settings\CurrPd` are stored as **Base64 text of a repeating-key XOR transform with a static key hardcoded in the program** (`Z1:StrFunctions.cpp` function `Crypt`; used by `Z1:Account.cpp` and `Z1:PopMan.cpp`).
- This is **reversible obfuscation, not encryption**. There is no DPAPI, no OS credential vault and no per-user or per-machine key. Anyone with the file or registry export and knowledge of the program can recover the secret.
- The key material and the routine are deliberately **not reproduced** in any MailMonitor document.
- For Gmail accounts using OAuth, the decoded value is `OAUTH2:GMAIL:` followed by a Google refresh token bound to **PopMan's** OAuth client. It is unusable by, and must never be used by, MailMonitor.
- Verification status:
  - The mechanism is identified from source code only.
  - It was **not** verified against real files written by PopMan 1.3.18. Running the binary was out of scope.
  - Unicode-build specifics (XOR on UTF-16 code units, then the program's Base64 helper) were not verified byte-exactly.
  - Therefore **not reliably verified** for the purpose of spec section 12 credential migration.
- Policy implication:
  - Default import is settings-only.
  - Password migration stays **Deferred / disabled** until a maintainer explicitly approves it, verifies it against fixtures generated by a genuine PopMan install, and obtains a legal review.
  - Even then it may apply only to generic POP3/IMAP passwords, never to OAuth tokens or `CurrPd`.

---

## 9. Research limitations

- **Nothing was executed.** PopMan was not run, built or installed. Behaviour derived from code reading (including the INI writer's exact output and the rule-evaluation semantics) is **statically derived and UNVERIFIED at runtime**.
- **Plugin sources are absent.** For `IMAP4rev1` and `POP3 SSL`, the plugin parameter syntax, defaults and behaviour come only from static string scans of the DLLs, for example the format strings `Mailbox = "%s"; UseSearchCmd = "%s"; Criteria = "%s"; IgnoreMailboxNotExisting = "%s"; TLS = "%s"; Expunge = "%s"; FastMode = "%s"`. The meanings and defaults of these parameters are UNVERIFIED, with one partial exception: W3 (1.3.1, 2010-04-12) says the IMAP4 parameter `FastMode` is "enabled by default". POP3SSL plugin parameters are unknown.
- **IMAP plugin TLS/certificate handling.** `Z2:Plugins/ProtocolIMAP4rev1.dll` contains the c-client mailbox flags `/ssl`, `/notls`, `/novalidate-cert` (and `validate-cert`). Whether the plugin's `TLS` parameter maps to `/notls` or to `/novalidate-cert` (which would disable certificate validation) is UNVERIFIED. MailMonitor never imports any certificate-validation setting.
- **Older PopMan versions** (1.2.x, early 1.3.x, 1.0/1.1) were not obtained. Their storage formats are unverified. The change log shows that 1.3.3 changed the INI key order to lexicographic and that 1.3.2 introduced "proper Unicode support"; earlier INI encodings may differ (see the compatibility matrix).
- **ANSI code page.** INI and data files are written in the process ANSI code page through ATL conversion macros. Whether this is `CP_ACP` or `CP_THREAD_ACP` in the shipped binary depends on build macros and is UNVERIFIED.
- **Windows Mail and Outlook Express import** paths were read from source, not tested.
- **Website.** No separate FAQ or online manual page was found; the online help content is the CHM (Z3). W2 also offers a Portuguese help file (`https://www.ch-software.de/popman/download/PopManPortuguese.chm`), which was not downloaded or reviewed. Forum content was not reviewed.
- **Gmail OAuth.** The reason for the November 2024 breakage is not stated by the author (W2). The current Google policy is out of scope for this document; see the provider and auth research documents.
- **Not legal advice.** The licence analysis records facts. A legal review is needed before release.
