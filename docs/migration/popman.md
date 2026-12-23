# PopMan to MailMonitor migration design

Status: Phase 0 design (normative). Settings import implemented 2026-12-13 and verified by unit tests with
synthetic fixtures only; see section 11 for implementation notes and deviations. Not runtime-verified (backlog B4).
Research date: 2026-12-09.
Applies to: PopMan **1.3.18** (verified from source; see `compatibility-matrix.md`).
Binding rules: spec sections 11 (credential storage) and 12 (PopMan migration).

Source citations use the conventions from `docs/research/popman-analysis.md` section 1:

- `Z1:<path>` is a file in `PopManSrc.zip` (SHA-256 `0B66CD4F…C7F2E4`).
- `Z2:<path>` is a file in `PopMan.zip` (portable 1.3.18).
- `Z3:<path>` is a page in `PopMan.chm`.

All facts were derived by reading the code; nothing was executed. This document contains **no PopMan code** and **no key material**.

---

## 1. Principles

1. One-way, **read-only** import. Never write, lock, rename, touch or "fix up" any PopMan file or registry key.
2. **Settings-only by default.** Secrets are never imported automatically (section 8).
3. Treat every input as untrusted. Use bounded sizes, tolerate malformed data, and never crash the app.
4. Map only what has a verified equivalent. Report everything else in the compatibility report (spec 12: "Do not silently reinterpret").
5. Imported destructive rules and black-list behaviour start **disabled or in simulation mode** (spec 8.5, 12).
6. Be repeatable and idempotent. Detect duplicates and offer merge, skip or replace with explicit approval.
7. Produce a migration report without secrets.

---

## 2. Discovery (verified locations only)

PopMan 1.3.18 selects its storage mode at startup: if `<directory of PopMan.exe>\PopMan.ini` **exists**, it uses INI ("local storage") mode; otherwise it uses registry mode (`Z1:PopMan.cpp` `InitInstance`; `Z2:HowSettingsAreStored.txt`).

| Mode | Settings | Data folder (rules, lists, cache, logs) | Evidence |
|---|---|---|---|
| Installed / registry | `HKEY_CURRENT_USER\Software\PopMan` (key tree, see section 3) | `%APPDATA%\PopMan\` (`SHGetSpecialFolderLocation(CSIDL_APPDATA)` + `PopMan`; on Vista+ typically `C:\Users\<user>\AppData\Roaming\PopMan`) | `Z1:PopMan.h` `szMainRegKey`; `Z1:PopMan.cpp` `GetGlobalAppDataPath` |
| Portable / INI | `<exe dir>\PopMan.ini` | `<exe dir>\Data\` | `Z1:PopMan.h` `szPopManIniFile`; `Z1:PopMan.cpp` `GetAppDataPath` |
| Fallback | If CSIDL_APPDATA resolution fails, the data path falls back to the exe directory | — | `Z1:PopMan.cpp` `GetGlobalAppDataPath` |

Discovery procedure for MailMonitor:

1. **Manual selection (primary).** The user picks either `PopMan.ini` or the PopMan program folder. If a folder is picked, look for `PopMan.ini` and a `Data\` subfolder in it, and nowhere else.
2. **Registry (Windows only).** Open `HKCU\Software\PopMan` **read-only** (`KEY_READ`). Do this only for the current user; never load other users' hives. The registry format is verified from source (section 3.4).
3. **Installed data folder.** `%APPDATA%\PopMan\` for the current user only.
4. **Portable auto-discovery** is optional and must be limited to locations the user confirms. One such location is the folder named in the `PopMan` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, which PopMan writes **unquoted** as `<app dir>\PopMan.exe -minimize` (`GetAppPath()` + `\PopMan.exe -minimize`; `Z1:PopManDoc.cpp` `SetAutoStart`), so paths with spaces are not quoted. A discovery parser must strip a trailing ` -minimize`, accept both quoted and unquoted forms, and must not split on the first space; take the directory of the `...\PopMan.exe` path. Do not scan drives (spec 12).
5. **Both present.** A 0-byte `PopMan.ini` means PopMan has not yet copied the registry into the INI. On its next start PopMan imports the registry and data files into it (`Z1:PopMan.cpp`). If the INI is 0 bytes and the registry key exists, offer the registry as the source and explain this.
6. **Data files** (resolve relative to the data folder of the chosen mode):
   - `Rules.txt`, or the name stored in `Settings\RulesFileName`. The name is always joined to the data folder (`Z1:PopManDoc.cpp` `OnNewDocument`). Reject absolute paths and `..` segments from this value.
   - `BlackList.dat`, `WhiteList.dat`.
   - `MailCache.dat`: read-state cache. Not imported (section 7.4).
   - `PopManLogFile.log`, `RuleLogFile.log`: never read or imported; they may contain message metadata or protocol traffic. With `CompactLogging=0`, PopMan masks only client lines beginning with `PASS `; the Gmail `AUTH XOAUTH2 <base64 ... auth=Bearer <access token>>` line is logged unmasked (`Z1:PopManDoc.cpp` `OnDataTraffic`; `Z1:POP3Account.cpp`), so the log can contain bearer tokens. Never open, copy, attach to diagnostics, or display them.
   - `temp\`: ignored.
7. **Running-instance check (advisory).** PopMan rewrites the entire INI on exit and saves the registry on exit or shutdown (`Z1:Settings.cpp` `Close`; `Z1:PopManDoc.cpp` `SaveSettings`). Warn the user to close PopMan first. PopMan creates the named mutex `PopMan-3D27B5E3-841D-4dc2-B0ED-5FAEA6DE1990` (`Z1:PopMan.cpp`). Checking for that mutex with a read-only open is optional and needs no write access.

---

## 3. Settings container format

### 3.1 Logical model

Settings are a tree of keys. Each key has named values and child keys. The same tree is stored in either the registry or the INI file (`Z1:Settings.h`/`Settings.cpp`, classes `CSettings` and `CSettingsKey`). Top-level keys used by 1.3.18:

| Key path | Purpose | Evidence |
|---|---|---|
| `Accounts\Acc1` … `Accounts\AccN` | One key per account, numbered from 1 | `Z1:PopManDoc.cpp` `OnNewDocument`/`SaveSettings`; `Z1:PopMan.h` `szAccountsKey` |
| `Settings` | Global options | `Z1:PopMan.h` `szSettingsKey`; `Z1:PopManDoc.cpp` |
| `MainWindow` | Main window geometry, font and preview | `Z1:MainFrm.cpp`, `Z1:PopManView.cpp` |
| `MsgWindow` | Message window geometry and font | `Z1:MessageFrm.cpp`, `Z1:MessageView.cpp` |
| `View` | Tab options | `Z1:PopManView.cpp` |
| `View\All` | Column layout in non-tab mode | `Z1:PopManView.cpp`, `Z1:MailList.cpp` |
| `View\Tabs` | Column layout in tab mode | Same |
| `View\Tabs\Tab1..TabN` | Tab definitions | Same |

### 3.2 INI file format (portable mode)

| Aspect | Fact | Evidence |
|---|---|---|
| Encoding | **No BOM.** Text is converted between the program's UTF-16 strings and the process **ANSI code page** with ATL `A2T`/`T2A`. Typically Windows-1252 on Western systems; on other locales the corresponding ANSI code page (e.g. 1250, 1251, 932, 936). The exact ACP selection (`CP_ACP` or thread ACP) is UNVERIFIED. Characters that cannot be represented are lost on write (typically `?`, UNVERIFIED) | `Z1:Settings.cpp` `ReadIniFile`/`SaveIniFile`; `Z1:PopMan.vcxproj` (Unicode configurations) |
| Line endings | The reader splits **only on CRLF**; the writer emits CRLF. A LF-only file would be read as one line by PopMan | `Z1:Settings.cpp` |
| Section header | A line whose first non-blank character (after leading spaces and tabs) is `[`. The name runs up to the **first** `]`; text after it is ignored. An empty name (`[]`) skips the line | `Z1:Settings.cpp` `ReadIniFile` |
| Hierarchy | The section name is the key path with `\` separators, e.g. `[Accounts\Acc1]`, `[View\Tabs\Tab2]`. Path segments are matched **case-insensitively** | `Z1:Settings.cpp` `NormalizeKey`/`GetSubKeyByName` |
| Key/value line | Leading spaces and tabs are stripped. The name is everything before the **first** `=` (not trimmed on the right). The value is everything after it, **verbatim** (not trimmed, no quotes). A line with no `=` or a leading `=` is ignored | `Z1:Settings.cpp` |
| Comments | **Not supported.** `;` and `#` lines are ignored only because they contain no `=`; a `;key=value` line would be read as key `;key` | `Z1:Settings.cpp` |
| Values before any section | Stored on the root key (unused by 1.3.18) | `Z1:Settings.cpp` |
| Value-name case | Lookup is **case-sensitive** (MFC `CMapStringToString`) | `Z1:Settings.h` (`CFileKey::m_Values`) |
| Duplicate value names | The last occurrence wins | `Z1:Settings.cpp` |
| Duplicate section headers | Each header creates a separate node; lookups return the **first** matching node | `Z1:Settings.cpp` `GetSubKeyByName` |
| Write order (≥ 1.3.3) | Sections are written depth-first in tree insertion order. Values within a section are sorted **lexicographically** (ordinal, case-sensitive `CString` compare). A blank line follows each written section. A key with no values but with children (e.g. `Accounts`, `View\Tabs`) is **not** written as its own header | `Z1:Settings.cpp` `SaveKey`; W3 1.3.3 |
| String escaping | `§` is an escape character, applied to strings in **both INI and registry**: `§§` → `§`, `§r` → CR, `§n` → LF. `§` followed by any other character stays literal (both characters kept). A trailing lone `§` is dropped by PopMan's reader | `Z1:Settings.cpp` `QueryValue(CString)`/`SetValue(CString)` |
| Integers | Signed values (`int`/`long`) are written with `%d` and read with `strtol` base 10. A parsed value equal to `LONG_MAX` is mapped to `-1`. Unsigned values (`DWORD`/`UINT`) are written with `%u` and read with `strtoul`. Invalid text parses as `0` (C semantics: leading whitespace allowed, parsing stops at the first non-digit) | `Z1:Settings.cpp` |
| Booleans | Stored as integers `0`/`1`. On read, any non-zero value means true | `Z1:Settings.cpp` |
| Colours (`COLORREF`) | Unsigned decimal of `0x00BBGGRR`, e.g. red = `255`, blue `RGB(0,0,180)` = `11796480` | Type usage in `Z1:Account.cpp`; Win32 `COLORREF` layout |
| Save trigger | The whole file is rewritten on exit (`CSettings::Close`) and on `Flush` | `Z1:Settings.cpp`; `Z1:PopManDoc.cpp` `SaveSettings` |

### 3.3 Registry format (installed mode)

- Root: `HKCU\Software\PopMan`. Subkeys mirror the key paths above, e.g. `HKCU\Software\PopMan\Accounts\Acc1` (`Z1:Settings.cpp` `GetRootKey`, `Z1:RegKey.cpp`).
- Strings are `REG_SZ` (with the same `§` escaping). Numbers and booleans are `REG_DWORD`. Signed values are stored as the DWORD bit pattern (`Z1:RegKey.cpp` `SetValue`). Registry value names are case-insensitive (Win32 semantics).
- PopMan's registry-to-INI import copies only `REG_DWORD` and `REG_SZ` values (`Z1:PopMan.cpp` `ImportRegistrySettings`). MailMonitor must also ignore other types and report them.
- **String read limit in PopMan:** `Z1:RegKey.cpp` `CRegistryKey::QueryValue(LPCTSTR, CString&)` reads into a fixed `TCHAR Buf[300]`. A `REG_SZ` of 300 or more TCHARs including the NUL returns `ERROR_MORE_DATA` and PopMan treats it as absent. Consequences: an over-long obfuscated `Pass` makes `CAccount::ReadSettings` reject the whole account (plaintext secret > 222 characters, since `Pass` is unwrapped Base64), and the registry-to-INI import silently drops such values. MailMonitor's registry reader must read values of any length (bounded by the general input cap) and report "PopMan ignored this value" for ≥ 300-TCHAR strings.
- **Double masking after PopMan's own registry-to-INI import:** the import reads raw (already `§`-masked) `REG_SZ` data via `CRegistryKey` and writes it through `CSettingsKey::SetValue`, which masks `§` again (`Z1:PopMan.cpp` `ImportRegistrySettings`; `Z1:Settings.cpp` `SetValue`). An INI created by that import holds `§§n` where the registry held `§n`. MailMonitor applies the single unescape exactly as PopMan does (yielding the literal text `§n`) and does not try to "repair" it; it may flag values containing literal `§r`/`§n` after unescaping as "possibly double-escaped by PopMan's registry import".
- On non-Windows hosts, registry discovery is unavailable. Only INI and data-file import applies there, for example when the user copies a portable folder.

### 3.4 Parsing rules for MailMonitor (normative)

1. Read the INI **byte-exact** with a size cap (suggested 4 MiB; anything larger is rejected as suspicious). Open read-only with `FileShare.ReadWrite | FileShare.Delete` so PopMan is never blocked.
2. **Encoding:**
   - If the file starts with a UTF-8 BOM, decode as UTF-8. This is not produced by 1.3.18 but may come from hand edits.
   - Otherwise, if the bytes are valid UTF-8 and contain non-ASCII characters, show "UTF-8 (detected)" and let the user confirm.
   - Otherwise, decode with the **current Windows ANSI code page**. On non-Windows hosts default to Windows-1252.
   - Always show a preview and allow a manual code-page override (1250, 1251, 1252, 1253, 1254, 1257, 932, 936, 949, 950).
   - Register `System.Text.Encoding.CodePages` on .NET.
   - Record the chosen encoding in the migration report.
3. Unescape `§` **after** decoding to Unicode (U+00A7), using exactly the PopMan rules in section 3.2.
4. Accept CRLF, and also LF and CR line endings for robustness. Flag non-CRLF endings in the report as "file not written by PopMan".
5. Apply PopMan's line grammar (section 3.2). Ignore unknown sections and keys, and report them.
6. Case-folding:
   - Treat section-path matching as case-insensitive, as PopMan does.
   - Treat value names as case-sensitive, as PopMan does, but if a value is found only under a different casing, report it as "ignored by PopMan".
   - For registry sources, value names are case-insensitive.
7. Numbers: implement PopMan's `strtol`/`strtoul` semantics. Bound every numeric field (section 5). Out-of-range values become the MailMonitor default and are reported.
8. Never evaluate, expand or execute any value. Environment variables, paths and command lines stay inert.
9. Parse into an immutable in-memory DTO (`PopManSnapshot`). The mapping layer consumes the DTO; the DTO never escapes the migration module.

---

## 4. Account keys (`Accounts\AccN`)

Account loading: PopMan iterates `n = 1 .. CountSubKeys(Accounts)` and loads `Acc<n>`. A missing `Acc<n>` is skipped, so accounts numbered above the subkey count are silently ignored by PopMan (`Z1:PopManDoc.cpp` `OnNewDocument`). PopMan rejects an account (does not load it) if any of `Name`, `User`, `Server`, `Port` or `Pass` is **missing**; an empty value is allowed (`Z1:Account.cpp` `ReadSettings`).

**MailMonitor:** enumerate all `Acc<digits>` children, sort them numerically to define the account order, and import them even if they have gaps. Report missing required keys and gaps, and mark such accounts "needs review".

| Key | Type | PopMan meaning and default | MailMonitor mapping | Evidence |
|---|---|---|---|---|
| `Name` | string | Display name; unique case-insensitively within PopMan | `Account.DisplayName`; de-duplicate against existing accounts | `Z1:PopManDoc.h`; `Z1:Account.cpp` |
| `Protocol` | string | Absent means `POP3`. Values listed in section 4.1 | Protocol and security, see section 4.1 | `Z1:PopManDoc.cpp` `LoadAccount` |
| `Server` | string | Host name | `Host` (trim; IDN normalise; validate) | `Z1:Account.cpp` |
| `Port` | UINT | Default 110 | `Port` (1..65535, else default by protocol) | `Z1:Account.cpp` |
| `User` | string | Login name; often the email address | `Username`. Also `EmailAddress` if it parses as an address | `Z1:Account.cpp` |
| `Pass` | string | **Obfuscated secret.** Empty means prompt on connect. May hold a Gmail refresh token (section 8) | **Never imported by default.** Used only to show "a password was saved" (non-empty: yes/no) | `Z1:Account.cpp`; `Z1:OAuth2.h` |
| `Active` | bool | Include when receiving; default 1 | `Enabled` | `Z1:Account.cpp` |
| `UseCustomColor` | bool | Default 0 | `Account.Color` is set only if 1 | `Z1:Account.cpp` |
| `CustomColor` | COLORREF | List font colour; default system window-text colour | `Account.Color` (convert BBGGRR to `#RRGGBB`) | `Z1:Account.cpp` |
| `TrayColor` | COLORREF | Tray-circle colour; default `RGB(0,0,180)`; falls back to `CustomColor` if absent | `Account.AccentColor` (optional) or ignore | `Z1:Account.cpp` |
| `TimeOutVal` | UINT | Server timeout in seconds. If absent, the constructor default stays: **30** for core `POP3`/`POP3 TLS` (`Z1:POP3Account.cpp` `SetTimeOut(30)`), **60** for plugin protocols (`IMAP4rev1*`, `POP3 SSL`/`APOP`; `Z1:PluginAccount.cpp` constructor `m_nTimeOut = 60`) | `Account.NetworkTimeout` (clamp to 5..300 s); use the protocol-dependent default when absent | `Z1:Account.cpp` `ReadSettings`; `Z1:POP3Account.cpp`; `Z1:PluginAccount.cpp` |
| `RetrieveMode` | UINT | 0 all complete, 1 header plus `Lines`, 2 (default) small complete / large partial | `Account.DownloadPolicy` (metadata-first; see section 4.2) | `Z1:Account.h` enum `RETRIEVE_MODE` |
| `Lines` | UINT | Body lines for mode 1; default 900 | `DownloadPolicy.PreviewLines` | `Z1:Account.cpp` |
| `MaxSizeOfSmallMails` | UINT | KB threshold for mode 2; default 1024 | `DownloadPolicy.FullDownloadMaxKb` | `Z1:Account.cpp` |
| `LinesBigMails` | UINT | Body lines for large mails in mode 2; default 900 | `DownloadPolicy.PreviewLines` | `Z1:Account.cpp` |
| `UseCustomInterval` | bool | Per-account interval enabled; default 0. Effective only if `Settings\CustomAutoCheck`=1 | `Account.SyncInterval` set only if both are 1 | `Z1:Account.cpp`; `Z1:PopManDoc.cpp` `OnAutoCheck` |
| `CustomInterval` | UINT | Minutes; default 10 | `Account.SyncInterval` (clamp to the MailMonitor minimum) | `Z1:Account.cpp` |
| `UIDLForDelete` | bool | Default 1 | Not mapped. MailMonitor always uses UIDL (spec 7.4). Report if 0 | `Z1:Account.cpp` |
| `LimitMessages` | bool | Hidden setting: on a normal check, list only the newest N messages; default 0 | `Account.MaxMessagesPerSync` (optional) | `Z1:Account.cpp`; `Z1:POP3Account.cpp` |
| `LimitMessagesCount` | int | N; default 10 | As above | Same |
| `TopSupported` | bool | POP3 only; auto-detected cache | Ignore (runtime capability) | `Z1:POP3Account.cpp` |
| `StrictHeaderCheck` | bool | POP3 only; auto-detected cache | Ignore | `Z1:POP3Account.cpp` |
| `Parameters` | string | Plugin protocols only; plugin-specific parameter string | Parse for IMAP only (section 4.3); otherwise report | `Z1:PluginAccount.cpp` |

### 4.1 Protocol and security mapping

| PopMan `Protocol` | Meaning (1.3.18) | MailMonitor proposal | Default action |
|---|---|---|---|
| `POP3` (or absent) | POP3, **no TLS**, `USER`/`PASS` (or XOAUTH2 with the Gmail prefix). Typically port 110 | Generic POP3 with **`STLS` required** on the same port. If the user explicitly accepts, offer an upgrade to implicit TLS on 995. **Never** import as plaintext (spec 10: "Never fall back silently to unencrypted connections") | Import; mark "security upgraded, connection test required" |
| `POP3 TLS` | POP3 with implicit TLS (SChannel); typically 995 | Generic POP3, implicit TLS | Import |
| `POP3 SSL` | Plugin: POP3 over OpenSSL; typically 995. Whether this is implicit TLS or STLS is UNVERIFIED | Generic POP3, implicit TLS if port 995, otherwise STLS required | Import; flag as plugin-derived |
| `POP3 APOP` | Plugin: APOP over plaintext, port 110 | Generic POP3 with STLS required. APOP is not offered (it is MD5-based and obsolete). Report the change | Import; warn |
| `POP3 SSL+APOP` | Plugin: APOP over SSL, port 995 | Generic POP3, implicit TLS, normal SASL/`USER`/`PASS` | Import; warn |
| `IMAP4rev1` | Plugin (c-client): IMAP; typically 143. STARTTLS is controlled by the `TLS` parameter (semantics UNVERIFIED) | Generic IMAP, **STARTTLS required**, or 993 implicit TLS if the user agrees | Import; warn |
| `IMAP4rev1 (SSL)` | Plugin: IMAP with implicit TLS; typically 993 | Generic IMAP, implicit TLS | Import |
| Any other string | A third-party plugin protocol | Not supported | Skip; report the protocol name |

**Case policy.** PopMan matches the core names `POP3` and `POP3 TLS` **case-sensitively** (`stProtocol == _T("POP3")` / `_T("POP3 TLS")` in `Z1:PopManDoc.cpp` `LoadAccount`). Any other spelling goes to plugin lookup, which compares **case-insensitively** (`CompareNoCase` in `GetProtocolFromName`); if no plugin matches, PopMan still loads the account with a dummy protocol and shows the error dialog "Failed to initialize account ...: No plugin available to provide protocol ...". So `pop3` is *not* a working core POP3 account in PopMan. MailMonitor's importer matches the table values exactly (ordinal); a case-only mismatch with a core name (e.g. `pop3`, `Pop3 Tls`) is reported as "PopMan would not have loaded this as written" and offered to the user as the closest protocol, never silently mapped. Plugin names that differ only in case (`imap4rev1`, `imap4rev1 (ssl)`, `pop3 ssl`) were accepted by PopMan and are mapped case-insensitively.

**Certificate validation.** No certificate-validation setting is ever imported. PopMan's core `POP3 TLS` accepted only trusted, name-matching certificates over TLS 1.2 (`Z1:TLS/SSLClient.cpp`, `Z1:SyncTlsSocket.cpp` `IsCertAcceptable`). The IMAP plugin binary contains c-client `/novalidate-cert`, `/notls` and `/ssl` flags; whether its `TLS` parameter maps to `/notls` or `/novalidate-cert` is UNVERIFIED. Imported accounts always use MailMonitor's default (full) certificate validation.

**Provider detection** (applies after protocol mapping):

- If the server host matches Gmail or Google (`*.gmail.com`, `*.googlemail.com`; PopMan itself tests for `.gmail.` in the server name), propose a **Google account**:
  - Recommend the Gmail API with fresh OAuth, or Gmail IMAP/POP with fresh OAuth, or with an app password re-entered by the user.
  - Keep the PopMan protocol only as the fallback choice.
- If the host matches Microsoft consumer or Microsoft 365 hosts (`outlook.office365.com`, `pop-mail.outlook.com`, `imap-mail.outlook.com`, `*.outlook.com`, `*.hotmail.com`), propose a **Microsoft account**: recommend Graph or IMAP/POP with fresh OAuth.
- The host list must come from the central provider registry (see the auth and provider research docs). The values above are examples, and the current hosts and policies must be re-verified there (UNVERIFIED in this document).
- Never reuse tokens. Never reuse PopMan's client ID (spec 12).

### 4.2 Retrieval policy mapping

MailMonitor is metadata-first (spec 9). PopMan's retrieve modes map to "how much body text to fetch for preview and rules":

| PopMan | MailMonitor |
|---|---|
| `RetrieveMode=0` (all complete) | `PreviewFetch=Full` with the global size cap (spec 8.6 limits still apply) |
| `RetrieveMode=1` | `PreviewFetch=HeadersPlusLines(Lines)` (POP3 `TOP`; IMAP partial `BODY.PEEK`) |
| `RetrieveMode=2` | `PreviewFetch=FullIfSmallerThan(MaxSizeOfSmallMails KB) else HeadersPlusLines(LinesBigMails)` |
| Out-of-range | Default `2` / 1024 / 900; report |

### 4.3 IMAP plugin `Parameters` (partially verified)

- The format strings in the binary show the pattern `Mailbox = "<v>"; UseSearchCmd = "<v>"; Criteria = "<v>"; IgnoreMailboxNotExisting = "<v>"; TLS = "<v>"; Expunge = "<v>"; FastMode = "<v>"` (static scan of `Z2:Plugins/ProtocolIMAP4rev1.dll`). Value semantics and defaults are **UNVERIFIED**, except that W3 (1.3.1, 2010-04-12) describes `FastMode` as "enabled by default" (partial evidence; the effect of an explicit value is still UNVERIFIED).
- Parse it tolerantly as `name = "value"` pairs separated by `;`, honouring quotes. Map:
  - `Mailbox` to the monitored folder (if the value is non-empty and not `INBOX`, add it as an additional monitored folder after server-side folder validation).
  - `TLS` to a STARTTLS hint. MailMonitor still requires TLS.
- Report the other parameters as unsupported. **`Expunge` must never be imported as automatic expunge** (spec 7.3: never expunge unrelated messages).
- The POP3SSL plugin parameter format is unknown. Report any `Parameters` value as "not imported".

---

## 5. Global settings (`Settings`)

Defaults are from `Z1:PopManDoc.cpp` (`CPopManDoc` constructor) and `Z1:PopMan.cpp`, unless noted otherwise. Each entry shows the key, its type and PopMan default, then its meaning and the proposed MailMonitor mapping.

**Startup and monitoring**

- **`UpdateInterval`** (UINT, default 10)
  - Meaning: AutoCheck interval in minutes.
  - Mapping: global sync interval (clamp to the provider-safe minimum).
- **`Notification`** (bool, default 1)
  - Meaning: **AutoCheck enabled** (despite the name).
  - Mapping: background monitoring enabled.
  - Evidence: `Z1:PopManDoc.cpp` `OnAutocheckEnable`.
- **`CustomAutoCheck`** (bool, default 1)
  - Meaning: allow per-account intervals.
  - Mapping: gates the per-account intervals in section 4.
- **`AutoCheckMinimized`** (bool, default 1)
  - Meaning: AutoCheck only while minimized.
  - Mapping: not supported (MailMonitor monitors continuously). Report.
- **`SuspendAutoCheck`**, **`SuspendFrom`**, **`SuspendTo`** (bool, UINT, UINT; defaults 0, 72000, 28800)
  - Meaning: quiet window, times in seconds since midnight. The window may wrap past midnight.
  - Mapping: monitoring schedule or do-not-disturb (spec 8.4). Map to DND or a pause window; preserve the wrap.
- **`CheckMailOnStartup`** (bool, default 1)
  - Mapping: sync on start.
- **`StartCheckDelay`** (UINT, default 60)
  - Meaning: seconds; the UI allows 0..1800.
  - Mapping: startup sync delay.
  - Evidence: `Z1:DlgSettings.cpp`.
- **`DUN`** (bool, default auto-detect)
  - Meaning: use dial-up networking.
  - Mapping: not supported. Ignore silently; list under "obsolete".

**Notification**

- **`NotifyCode`** (DWORD, default 2)
  - Meaning: 1 = only when minimized, 2 = when AutoChecked or minimized, 3 = always.
  - Mapping: notification policy (closest equivalent). Report the semantic difference.
- **`SoundNotify`** (bool, default 1)
  - Mapping: play the notification sound.
- **`SoundFile`** (string, default system mail sound)
  - Meaning: WAV path.
  - Mapping: custom sound path. Import only if the file exists, is a `.wav` and is inside a user-chosen location. Never auto-play during import.
- **`ShowMainWnd`** (bool, default 0)
  - Meaning: show the window on new mail.
  - Mapping: "bring window to front on new mail" (optional) or report.
- **`NewMailTip`** (bool, default 1)
  - Meaning: show the new-mail tip.
  - Mapping: OS notifications enabled.
- **`DetailedTip`** (bool, default 1)
  - Meaning: the tip shows sender and subject.
  - Mapping: notification privacy level (`DetailedTip=0` hides sender and subject).
- **`BallonTip`** (sic) (bool, default 0)
  - Meaning: use a balloon tip instead of the window.
  - Mapping: not supported (the OS decides). Ignore.
  - Note: if `NewMailTip` is absent, PopMan forces `BallonTip`=0.
- **`NewTipDuration`** (UINT, default 900)
  - Meaning: tip display time in seconds.
  - Mapping: not supported (OS-controlled). Report.
  - Evidence: `Z1:NewTip.cpp`.
- **`NotifyProtectedOnly`** (bool, default 0)
  - Meaning: notify only for protected messages.
  - Mapping: rule-based suppression; report.
- **`KeyboardLight`** (DWORD, default 0)
  - Meaning: 0 none, 1 Scroll, 2 Num, 3 Caps.
  - Mapping: not supported. Report.

**Display**

- **`MarkUnread`** (bool, default 1)
  - Meaning: bold font for unread messages.
  - Mapping: UI preference.

**Deletion**

- **`MarkDelete`** (bool, default 1)
  - Meaning: Delete marks instead of deleting.
  - Mapping: delete moves to Trash / staging (MailMonitor default). If 0, still keep the safe default and report.
- **`ConfirmDeleteMain`** (bool, default 1)
  - Mapping: confirm deletes.
- **`ConfirmDeleteMsg`** (bool, default 1)
  - Mapping: same as `ConfirmDeleteMain`.
- **`ShowMarkDeleteInfo`**, **`ShowEmptyTrashWarning`** (bool, default 1)
  - Meaning: one-time hints.
  - Mapping: ignore.

**Logging**

- **`LoggingEnabled`**, **`MaxLogSize`** (bool, int; defaults 1, 768000)
  - Meaning: maximum size in bytes.
  - Mapping: not imported (MailMonitor has its own diagnostics policy, spec 15).
- **`CompactLogging`** (bool, default 1)
  - Mapping: ignore.
- **`RulesLoggingEnabled`**, **`RulesMaxLogSize`** (bool, int; defaults 1, 256000)
  - Mapping: rule execution history enabled (spec 8.5).

**Saving and external email client**

- **`SaveFolder`**, **`SaveAs`**, **`FileTemplate`** (string, int, string; defaults "", 0, "")
  - Meaning: export folder, format (0 = eml, 1 = txt) and file-name template.
  - Mapping: export defaults (the folder only if it exists). Report the template.
- **`EmailClient`** (string, default system default)
  - Meaning: name of a `Software\Clients\Mail` client.
  - Mapping: not supported. Report.
- **`ReplyOption`**, **`ReplyParam`**, **`HTMLReply`**, **`EnforceAddress`** (DWORD, string, bool, bool; defaults 2, `mailto:[TO]?subject=[SUBJECT]`, 0, 0)
  - Meaning: reply method — 1 = eml, 2 = MAPI, 3 = mailto, 4 = command line.
  - Mapping: not supported. **Never import command lines.** Report.
- **`QuitOnEmailClient`** (DWORD, default 2)
  - Meaning: 0 nothing, 1 quit, 2 hide to tray.
  - Mapping: not supported. Report.

**Tray**

- **`ActionLeftClick`**, **`ActionMiddleClick`**, **`ActionRightClick`**, **`ActionDoubleClick`** (DWORD; defaults 8, 2, 3, 1)
  - Meaning: TRAYACTIONS — 0 Nothing, 1 ShowWindow, 2 CheckMail, 3 PopUpMenu, 4 RunEmailClient, 5 CheckAndShow, 6 ToggleWindow, 7 ToggleAutoCheck, 8 ShowMailInfo.
  - Mapping: tray click mapping where supported (Phase 6). Otherwise report.
  - Evidence: `Z1:PopManDoc.h`.
- **`DoubleClickDelay`** (bool)
  - Mapping: ignore.
- **`NumMailsInTray`** (bool, default 1)
  - Mapping: tray badge enabled.
- **`NumMails`** (DWORD, default 2)
  - Meaning: badge counts 0 all, 1 new, 2 unread.
  - Mapping: badge counter mode.
- **`RotateMailNum`**, **`RotationInterval`** (bool, UINT; defaults 0, 25)
  - Meaning: per-account rotation; interval in 1/10 s.
  - Mapping: not supported. Report.
- **`HighColorTray`**, **`AdvancedTrayInfo`** (bool; defaults 1, 0)
  - Mapping: ignore.

**Black list**

- **`MarkBlackListedMail`** (bool, default 0)
  - Meaning: 0 = black-listed mail is **deleted**; 1 = marked for deletion.
  - Mapping: black-list action, always imported in simulation (section 7.2): 1 → the local action **Mark for deletion**, 0 → **Move to Trash** with a warning that PopMan deleted.

**Rules**

- **`RulesFileName`** (string, default `Rules.txt`)
  - Meaning: rules file name relative to the data folder.
  - Mapping: rule source discovery (section 2).
- **`LastRulesDestList`** (string)
  - Meaning: last list used by "Add item to Rules list".
  - Mapping: ignore.

**Updates**

- **`CheckForUpdates`**, **`LastUpdateCheck`**, **`LatestVersion`**, **`LatestBetaVersion`** (bool, DWORD, string, string)
  - Meaning: update-check state.
  - Mapping: ignore (MailMonitor has its own update policy).

**Language and theme**

- **`Translation`** (string)
  - Meaning: `.lng` file name, e.g. `German.lng`.
  - Mapping: UI language. Map the file stem (an English language name, e.g. `German`) to a culture when MailMonitor has it. Special case: `Chinese_TW` (`[File Info] Language=Chinese Traditional`, map to `zh-Hant`/`zh-TW`); `Chinese` (`Language=Chinese`) is presumably Simplified (`zh-Hans`; UNVERIFIED, both files have `LangID=04`). `Translation.lng` is the empty template, not a language. Otherwise use the OS default and report. The 1.3.18 portable ZIP ships 25 translations (no `Tamil.lng`, although W2 lists Tamil); see `docs/research/popman-analysis.md` section 3.11.
- **`Theme`** (string)
  - Meaning: theme folder name.
  - Mapping: ignore (no themes are imported).

**Application password**

- **`LastKW`** (bool)
  - Meaning: **application startup password enabled**.
  - Mapping: not imported. Report that "PopMan had a startup password; MailMonitor protects credentials via the OS vault".
- **`CurrPd`** (string)
  - Meaning: **obfuscated application password**.
  - Mapping: **never read beyond presence; never imported** (section 8).

Window, layout and font keys are UI cosmetics and are **not imported by default**. An optional "import window layout" checkbox may map the following:

- `MainWindow`: `Maximized`, `Left`, `Top`, `Width`, `Height`, `StatusBar`, `ToolBar`, `Preview` (bool), `PreviewLayout` (0 below, 1 beside), `PaneSize`, `XHide` (X button hides to tray, default 1), `MinHide` (default 0), `FaceName`, `Points`, `Bold`, `Italic`, `ForeColor`. Evidence: `Z1:MainFrm.cpp`, `Z1:PopManView.cpp`.
- `MsgWindow`: geometry and font, using the same names. Evidence: `Z1:MessageFrm.cpp`, `Z1:MessageView.cpp`.
- `View`: `MultiTab` (default 1), `MultiLineTabs` (0), `HideMarked` (0), `TrashTab` (1).
- `View\All` and `View\Tabs`: `SortColumn`, `SortAsc`, and the per-column pair `<Col>Wdt` and `<Col>Idx`. Valid `<Col>` names are `Attach`, `From`, `Subject`, `Size`, `To`, `Date`, `Account`, `Sent`, `Priority`, `UserAgent`, `Rules`, `Sender` and `FromComplete`. `Idx=-1` means hidden. Evidence: `Z1:MailList.cpp`.
- `View\Tabs\Tab<n>`: `Caption`, `AutoCaption` and `Acc1..AccK` (account **names**). These map to MailMonitor account groups (optional).

`XHide`/`MinHide` map to close-to-tray and minimize-to-tray (spec 8.4) and **should** be imported, because they are behaviour rather than layout.

---

## 6. Rules file (`Rules.txt`) format and mapping

### 6.1 File-level facts

| Aspect | Fact | Evidence |
|---|---|---|
| Encoding | **UTF-8 if the file starts with an EF BB BF BOM** (since 1.3.18). Otherwise each byte becomes the UTF-16 code unit with the same value, which is effectively **ISO-8859-1** in the Unicode build. Bytes are not ACP-decoded | `Z1:Rule.cpp` `IsUTF8`, `ReadLine`, `LoadFromFile`; W3 1.3.18 |
| Lines | CR, LF or CRLF. Each line is trimmed on both sides | `Z1:Rule.cpp` `ReadLine` |
| Items | Rules, `define list` and `define string` are separated by **one or more blank lines** | `Z1:Rule.cpp`; `Z3:html/Rules.htm`; `Z2:ExampleRules.txt` |
| Comments | A line starting with `#` (after trimming) is dropped. `#` also begins an inline comment outside quotes, e.g. inside lists | `Z1:Rule.cpp` (`constCommentChar`); `Z2:ExampleRules.txt` |
| Order | Rules run in file order. Definitions may appear before or after use (multi-pass resolution) | `Z1:Rule.cpp` `LoadFromFile` |
| Errors | Any unresolved item makes PopMan show "Error while parsing rules file at line N" and **discard all rules** | `Z1:Rule.cpp` |
| Default names | An unnamed rule is called `Rule #<k>` (k = position among rules) | `Z1:Rule.cpp` |
| Reload | Reloaded when the file's mtime changes, on the next check | `Z1:Rule.cpp` `CheckReload` |

### 6.2 Grammar (informal EBNF, derived from `Z1:Rule.cpp`, `Z1:Tokenizer.cpp`, and `Z3:html/Rules.htm`)

```
item        := rule | listdef | stringdef
listdef     := "define" "list" NAME "=" "{" str ("," str)* "}"
stringdef   := "define" "string" NAME "=" str
rule        := [ "[" attr ("," attr)* "]" ] cond ( ("and"|"or") cond )* "->" action ("," action)*
attr        := "name" "=" str | "account" "=" strlist1
cond        := areas [ "not" ] predicate [ args ]
areas       := area ( "+" area )*  |  area ( "or" area )*  |  area ( "and" area )*   (one kind per condition)
area        := IDENT | "<" IDENT ">"            (IDENT length >= 2)
predicate   := "contains" | "equals" | "begins" "with" | "ends" "with" | "is" "empty"   (no args for "is empty")
args        := str | ("any"|"all"|"none") "of" strlist
strlist     := "{" str ("," str)* "}" | ["$"] NAME          (named list)
strlist1    := strlist | str | ["$"] NAME                    (named list or string)
str         := '"' text '"'            (substring, case-insensitive)
             | "'" text "'"            (whole word, case-insensitive)
             | "regex:" '"' pattern '"'  (std::wregex default = ECMAScript, case-sensitive)
             | ["$"] NAME               (named string)
action      := "MarkForDelete" | "NotNew" | "Read" | "Delete" | "Protect" | "Print"
             | "PlaySound" "(" P ")" | "PlaySingleSound" "(" P ")"
             | "Open" "(" P [ "," P ] ")" | "PrependSubject" "(" P ")" | "Color" "(" P ")"
```

Lexical facts:

- Keywords, attribute names, action names and area names are case-insensitive.
- Quoted strings are delimited by `"` or `'`. The escape character inside strings is **`~`**: for example `'Ru~'mor'` yields `Ru'mor`, and `~~` yields `~`.
- Action parameters `P` are tokens. Quoted or bare tokens are accepted (exact quoting rules are UNVERIFIED).
- `Color` takes `RRGGBB` with an optional `#` (trimmed, lowercased). Only an empty value or a value whose length (after removing `#`) is not 6 becomes black. A 6-character value is split into three pairs parsed with `std::stoul(pair, nullptr, 16)`: a pair with no leading hex digit (e.g. `zz0000`) throws `std::invalid_argument` (no `try` around it in `Z1:Rule.cpp`), and a partly valid pair such as `1g` parses as its prefix (`0x1`) (`Z1:Rule.cpp` `ParseColor`). The importer must validate `Color` arguments itself (exactly 6 hex digits after an optional `#`), report anything else as an invalid action, and must not assume a black fallback.

Semantics:

- **Area resolution:**
  - `Message` is the extracted body text, `Header` the raw header, `Mail` the raw full source, and `HTML` the raw HTML part.
  - `Subject` and `From` (without `<>`) are the decoded subject and the full From value.
  - Any other name is a header value, decoded unless written as `<Name>`.

  Source: `Z1:Rule.cpp` `GetAreaTextOfMail`.
- **Matching:**
  - `"..."` matches substrings, case-insensitively.
  - `'...'` matches whole words, case-insensitively. Word boundaries are the string ends or one of the characters ``space \t \r \n . ? ! , : ; @ < > ' $ & | ´ ` " ( ) [ ] { } + - * \ / ~ % =``. A match inside an email-address-like token is accepted only if it covers the whole address token (`Z1:StrFunctions.cpp` `word_boundaries`; `Z1:Rule.cpp` `CWordString`).
  - `equals` on plain strings is a case-insensitive full comparison.
  - With regex, `equals` means full match, `contains` means search, `begins with` means a search anchored at the start, and `ends with` appends `\z` (behaviour of `\z` under MSVC ECMAScript is UNVERIFIED).
- **Area combination:**
  - `or` and `and` mean any or all areas.
  - `+` concatenates the areas. It is allowed only with `contains` or `is empty`. `contains any of` is evaluated like OR and `contains none of` like AND, while `all of` requires real concatenation. Source: `Z3:html/Rules.htm`.
- **Quantors:** `not none of` is normalised to `any of`.
- **Condition combination:**
  - **OR binds more strongly than AND**, so `a or b and c or d` means `(a or b) and (c or d)`. The source states this explicitly in a code comment, and the evaluation loop implements it with short-circuit.
  - This is conjunctive normal form over conditions: split the condition chain at each `and` and OR together the members of each group.
- **Account attribute:** the rule applies only if the message's account **name** equals one entry, case-insensitively. Absent means all accounts.
- **Action effects:**
  - `MarkForDelete`: mark for deletion (Trash).
  - `NotNew`: suppress the "new" state and its notification.
  - `Read`: mark read locally.
  - `Delete`: **immediate server deletion** during the check.
  - `Protect`: clear the delete mark, set "always protected" and cancel `Delete`.
  - `PlaySound`/`PlaySingleSound`: only for new messages, deduplicated per check, suppressed in mute mode.
  - `Open`: **executes** a file or program with parameters, for new messages only.
  - `PrependSubject`: changes the displayed subject. Not gated on "new": runs on every match. Later rules' `Subject` conditions see the already-prefixed subject (`SetSubject` mutates the mail; `GetAreaTextOfMail` reads it back), so rule order matters; the converter must preserve file order.
  - `Color`: changes the list colour.
  - `Print`: prints automatically. Not gated on "new": runs on every match (only `PlaySound`, `PlaySingleSound` and `Open` check the original new state).

  Source: `Z1:Rule.cpp` `CRule::Apply`.
- **White list immunity:** for white-listed senders, `MarkForDelete`, `NotNew`, `Read` and `Delete` are skipped. The other actions still run.
- **No stop-processing:** every rule is evaluated for every new message.

### 6.3 Rule mapping to MailMonitor

Map each element to the MailMonitor rule model (spec 8.5). Anything without an exact equivalent becomes an **unsupported-rule** entry that is imported as disabled with the original text attached, never silently reinterpreted.

**Conditions and strings**

- Area `Subject`, `From`, `To`, `Cc`, or any header name
  - MailMonitor: a condition on that field, or "selected headers" for other headers.
  - Notes: map the decoded value. `<Raw>` becomes a raw-header condition if supported; otherwise mark unsupported.
- Areas `Message` and `HTML`
  - MailMonitor: "message content when explicitly retrieved" (spec 8.5).
  - Notes: flag "requires body retrieval".
- Areas `Header` and `Mail`
  - MailMonitor: raw-header or raw-source contains.
  - Notes: if raw-source conditions are deferred, keep the rule disabled and report it.
- Predicates `contains`, `equals`, `begins with`, `ends with`, `is empty`
  - MailMonitor: Contains, Equals, StartsWith, EndsWith, IsEmpty.
  - Notes: all case-insensitive, as in PopMan.
- `'word'` strings
  - MailMonitor: a WholeWord matcher with PopMan's boundary set.
  - Notes: implement the PopMan-compatible boundary list as a named matcher option ("PopMan word semantics"). It is a fact, not code.
- `regex:"..."` strings
  - MailMonitor: .NET `Regex` with `RegexOptions.ECMAScript`, a timeout (spec 8.5) and case-sensitive matching.
  - Notes: validate at import time. ECMAScript differences between MSVC and .NET are possible; mark as "regex: verify" in the report.
- Quantors `any of`, `all of`, `none of`
  - MailMonitor: Any, All, None list operators.
- Named list or string definitions
  - MailMonitor: imported as reusable named lists (or inlined if MailMonitor lacks named lists).
- Area joins `or`, `and`, `+`
  - MailMonitor: multi-field conditions (Any field, All fields), or concatenation for `all of`.
- `and` / `or` between conditions
  - MailMonitor: a boolean tree built **in CNF**, `AND(OR(...), OR(...))`.
  - Notes: add a fixture test for the precedence.
- `[Account=...]`
  - MailMonitor: an account filter matched against the imported account (by PopMan `Name` to new account ID).
  - Notes: unmatched account names make the rule disabled and reported.
- `[Name=...]`
  - MailMonitor: the rule name.

**Actions**

- `MarkForDelete`
  - MailMonitor: **Mark for deletion** (`RuleActionKind.MarkForDeletion`): a local mark only, like PopMan; the user deletes marked messages later with "Delete marked". Not destructive, never contacts the server.
  - Notes: imported in simulation like every rule. If the same rule also has `Delete`, only Move to Trash is kept.
- `Delete`
  - MailMonitor: Move to Trash, or POP3 deletion.
  - Notes: **destructive. Disabled or simulation**, with an explicit warning that PopMan deleted immediately.
- `NotNew`
  - MailMonitor: suppress notification.
- `Read`
  - MailMonitor: mark as read.
  - Notes: PopMan's `Read` was local-only. Import it as a local category or read flag; do not set the server flag without confirmation.
- `Protect`
  - MailMonitor: Protect / exclude from destructive rules (if implemented).
  - Notes: otherwise it is unsupported, and the whole rule set is kept in simulation mode because protection semantics are missing.
- `PlaySound(f)`
  - MailMonitor: play a notification sound.
  - Notes: path checks as for `SoundFile`.
- `PlaySingleSound(f)`
  - MailMonitor: play a sound (with deduplication per sync).
- `Color(RRGGBB)`
  - MailMonitor: highlight the message.
- `PrependSubject(t)`
  - MailMonitor: assign a local category or label with text `t`.
  - Notes: the subject is never mutated. Report the semantic change.
- `Open(...)`
  - MailMonitor: **not supported.**
  - Notes: spec 8.5 forbids executing programs. Import the rule without this action, keep it disabled, and report it.
- `Print`
  - MailMonitor: **not supported** for automatic rules.
  - Notes: disable and report.

### 6.4 Black list and white list files

| Aspect | Fact | Evidence |
|---|---|---|
| Files | `BlackList.dat`, `WhiteList.dat` in the data folder | `Z1:PopMan.h` |
| Encoding | Read with MFC `CStdioFile` text mode. Written via `T2A` (ANSI code page), CRLF, no BOM. **Note:** the writer writes `GetLength()` bytes of the converted string, which can truncate multi-byte DBCS output (possible PopMan bug; UNVERIFIED) | `Z1:MailAddressFilterList.cpp` |
| Lines | Trimmed; empty lines skipped. An `@` at index > 0 means an address entry; otherwise a domain entry | Same |
| Matching | Sender From address only, case-insensitive. A domain entry matches equal domains or subdomains | Same |

Mapping:

- Black list: MailMonitor "blocked senders" rule(s) in simulation, with **Mark for deletion** when PopMan only marked (`MarkBlackListedMail=1`), otherwise **Move to Trash** with a notice that PopMan used to delete them.
- White list: a "trusted senders" list with **protection from destructive and suppressing rule actions**, the same immunity semantics as PopMan.
- Domain entries become a domain-or-subdomain condition. Reject entries with whitespace, control characters or wildcards, and report them.

---

## 7. Unsupported or ignored data

| Item | Handling |
|---|---|
| Window and layout cosmetics, fonts, themes, `Translation` mismatch | Optional import or ignore; always listed in the report |
| `DUN`, `KeyboardLight`, `BallonTip`, `NewTipDuration`, `HighColorTray`, `RotateMailNum`, `EmailClient`, reply options, update-check state | Not supported; listed as "obsolete or not applicable" |
| Third-party plugin protocols | Account skipped; reported |
| `Rules.txt` entries using `Open` or `Print`, or unparseable items | Imported disabled with the original text, or skipped with the line number |
| `MailCache.dat` (local read state) | **Not imported.** The key is an obfuscated signature of subject, date and Message-ID plus user and server (`Z1:Mail.cpp`; `Z1:PopManDoc.cpp`). It cannot be mapped without reproducing the obfuscation and is low value. MailMonitor performs a fresh metadata sync and suppresses notifications during the initial sync (spec 8.4) |
| Log files | Never read |
| `LastKW`/`CurrPd` (startup password) | Presence reported only |

The compatibility report must list every unrecognized section and key verbatim (names only, never values of `Pass`/`CurrPd`).

---

## 8. Credential policy

1. **Characterization.**
   - `Pass` and `CurrPd` hold Base64 text of a repeating-key XOR with a **static key hardcoded in PopMan** (`Z1:StrFunctions.cpp` `Crypt`; `Z1:Account.cpp`; `Z1:PopMan.cpp`).
   - This is reversible obfuscation, **not encryption**. It is not OS-protected (no DPAPI).
   - For OAuth Gmail accounts, the decoded secret is `OAUTH2:GMAIL:<refresh token>` issued to **PopMan's** Google client (`Z1:OAuth2.h`; W4).
2. **Verification status.** The mechanism is known from source only. It has **not** been verified against output of the real 1.3.18 binary, and Unicode/Base64 details are not byte-verified. It is therefore **not "reliably verified"** in the sense of spec 12.
3. **Default (mandatory):**
   - Settings-only.
   - The importer reads `Pass` only to record "password saved: yes/no" (empty or non-empty). It never decodes it.
   - All accounts are created with status "credentials required".
4. **Google and Microsoft accounts.** Require fresh OAuth through MailMonitor's own registered clients. **Never** decode, import or use PopMan refresh tokens or PopMan's client ID or secret (spec 12; amendment). If the account is Gmail with an app password, the user re-enters the app password.
5. **Application startup password** (`CurrPd`): never decoded, never imported.
6. **Optional legacy password migration** (generic POP3/IMAP only) remains **Deferred**. It may be enabled only when all of the following hold:
   - (a) A maintainer has explicitly approved it in an ADR.
   - (b) The decoding has been verified against synthetic fixtures produced by a genuine PopMan 1.3.18 installation and is covered by tests.
   - (c) A legal review is complete.
   - (d) The user explicitly opts in per account.
   - (e) The decoded secret goes directly to `ISecretStore` and is never displayed, logged or persisted elsewhere (spec 11, "Password migration").
   - (f) Accounts whose decoded value begins with `OAUTH2:` are refused.

   Key material must never be committed to documentation, and must be committed to code only if (a) to (c) are met.
7. The importer must not create copies of `PopMan.ini`, `BlackList.dat` or similar files. Parse them in memory (spec 12, "do not create additional unnecessary copies of password-bearing files").

---

## 9. Integrity, idempotence and rollback

- Source access is read-only: files are opened with `FileAccess.Read` and permissive sharing, and the registry with `KEY_READ`. Verify by test that file mtime and size are unchanged after import.
- Snapshot: compute SHA-256 of each source file read and store it in the migration report. This allows repeatability and detection of changes between preview and confirm. Re-read and re-verify the hash at confirm time; abort if it changed.
- Duplicate detection: an account identity key is `(normalized host, port, protocol family, username)`. On a match, offer **skip** (default), **merge preferences**, or **replace** (explicit confirmation). Never touch existing credentials.
- Transactional import: write all new entities in one SQLite transaction. On failure, roll back and keep the report.
- Imported rules and black-list rules default to **disabled or simulation** until reviewed. Record `ImportedFrom = PopMan 1.3.x` and the original rule text (non-secret) for traceability.
- The migration report lists:
  - the source path(s) and hashes;
  - the detected encoding;
  - accounts imported, skipped and needing review;
  - rules imported, disabled and unsupported, with line numbers;
  - list entries;
  - unknown keys;
  - security upgrades applied (e.g. plaintext POP3 to STLS-required).

  It contains no secrets and no `Pass`/`CurrPd` values.

---

## 10. Fixtures required (synthetic only, spec 12 and 18)

All fixtures must be synthetic. They use reserved domains (`example.com`, `example.net`, `invalid`) and contain **no real passwords** (`Pass=` empty). Do not commit real user files.

| Fixture | Purpose |
|---|---|
| `popman-1.3.18-portable-basic.ini` (Windows-1252, CRLF) | Happy path: two POP3 accounts, one IMAP plugin account, `[Settings]`, layout sections |
| `…-umlauts-cp1252.ini` / `…-cyrillic-cp1251.ini` / `…-sjis-cp932.ini` | Encoding detection and manual override |
| `…-escapes.ini` | `§§`, `§r`, `§n`, `§x`, trailing `§` |
| `…-from-registry-import.ini` | An INI produced by PopMan's one-time registry-to-INI import: values double-masked (`§§n` where the registry held `§n`). Single unescape must yield the literal text `§n`, as PopMan would read it |
| Registry fixture with a `REG_SZ` of ≥ 300 TCHARs (e.g. long `Pass`, `Parameters`) | MailMonitor reads it in full; report that PopMan itself treated it as absent (and rejected the account if it was `Pass`) |
| `…-gaps-and-dupes.ini` | `Acc1`, `Acc3` (gap), duplicate `[Accounts\Acc1]` header, duplicate keys, mixed-case value names, `;comment` lines, missing `Pass` |
| `…-lf-only.ini`, `…-utf8-bom.ini`, `…-empty.ini` (0 bytes), `…-huge.ini` (above the cap), `…-binary-garbage.ini` | Robustness |
| `…-protocols.ini` | Every protocol string in section 4.1 plus an unknown plugin protocol |
| `…-gmail-oauth-marker.ini` | A Gmail account whose `Pass` is a **dummy non-empty placeholder** (not a real encoded token). Tests that the importer never decodes it and forces fresh OAuth |
| `registry-export.reg` (synthetic) plus an in-memory registry abstraction | Registry-mode mapping (`REG_SZ`, `REG_DWORD`, unsupported types) |
| `Rules-ansi.txt` / `Rules-utf8bom.txt` | Encoding; `~` escapes; inline `#` comments; forward references; all predicates, quantors, areas (`<Raw>`, `+`, `or`, `and`) and actions; the precedence case `a or b and c or d`; a syntax-error item |
| `BlackList.dat` / `WhiteList.dat` | Address and domain entries, subdomain matching, malformed lines |
| Golden expected-output JSON | Expected DTO and expected MailMonitor entities and report for each fixture |

Optional verification fixtures for the Deferred password-migration feature may be produced **only** by a maintainer on a disposable VM running genuine PopMan 1.3.18 with throwaway test credentials. They must be stored outside the public repository unless they are verified to contain no real secrets.

---

## 11. Implementation notes (2026-12-13)

Code: contracts in `src/MailMonitor.Core/Import`, implementation in `src/MailMonitor.Infrastructure/Import`
(`PopMan/`, shared `ImportService`, `ImportAccountBuilder`, `ConfigurationImportTarget`, `ImportLedger`), registered
by `AddMailMonitorImport()`. Thunderbird import uses the same pipeline ([thunderbird.md](thunderbird.md)). Tests:
`tests/MailMonitor.Infrastructure.Tests/Import` (synthetic fixtures built in code; no real configuration files).

Implemented as designed:

- Discovery: `HKCU\Software\PopMan` (read-only, through `IPopManRegistry`), `%APPDATA%\PopMan`, the portable folder
  from the auto-start entry, and a user-chosen `PopMan.ini` or program folder. The single-instance mutex check is
  advisory only (`SourceAppMayBeRunning`).
- Section 3: INI and registry parsing, `§` escapes, `strtol` / `strtoul` numbers, encoding detection with manual
  code-page override (`ImportReadOptions.CodePageOverride`), first-duplicate-section-wins, case-mismatch reporting
  and size caps (INI 4 MiB, rules 2 MiB, lists 2 MiB).
- Sections 4 and 5: account keys, the protocol/security table (plaintext POP3/IMAP becomes STARTTLS required, with
  an implicit-TLS `Alternative`), retrieval policy, colours and sounds. Global settings with an equivalent:
  notifications, hidden details, do-not-disturb window, tray behaviour and UI language.
- Microsoft and Gmail binding: Microsoft hosts become OAuth accounts on the `microsoft` registration
  (`ProviderAccountId = null`, sign-in required). Gmail becomes a Gmail API account on `google`, with an app-password
  `Alternative` (ADR 0007).
- Section 6: rules grammar, including the OR-over-AND precedence, quotes, comments and forward references.
  Per-item errors carry line numbers, and the file as a whole never throws. Rules are imported in `Simulation` with
  `DestructiveActionsAuthorized = false`. Delete becomes move to Trash. `Open` / `Print` disable the rule. The black
  list becomes a simulation move-to-Trash rule, and the white list a protect rule. `RulesFileName` is confined to the
  data folder, and `MailCache.dat`, log files, the INI and the sender lists can never be opened as the rules file.
- Section 8: `Pass` is checked for presence only and is never decoded. It is excluded from the registry fingerprint.
- Section 9: one atomic configuration save per apply, source fingerprints (SHA-256) re-checked before the commit,
  and duplicate detection by protocol, host and login. Re-imports are idempotent through `import-ledger.json`, which
  holds hashes and target IDs only. `AccountSettings` and the configuration schema are unchanged.

Deviations and gaps:

- Duplicates: the choices are **skip** (default) or **add as new** (`ImportDuplicateAction.AddAsNew`). *Merge* and
  *replace* (section 1, item 6) are not implemented. Replacing an account would discard its stored credentials and
  needs an explicit UI confirmation flow, so it is left to the desktop import wizard.
- Fixtures are built in test code from the documented formats rather than kept as the files listed in section 10,
  and there are no golden expected-output JSON files.
- The import wizard UI is not built (desktop work). Nothing has been tested against files written by a genuine
  PopMan 1.3.18 (backlog B4).
