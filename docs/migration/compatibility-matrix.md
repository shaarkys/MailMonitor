# PopMan compatibility matrix (migration sources)

Research date: 2026-12-09. Details are in `docs/migration/popman.md`. Evidence IDs (Z1, Z2, Z3, W1–W5) are defined in `docs/research/popman-analysis.md` section 1.

Verification levels:

- **Source-verified**: derived by reading the official PopMan source code that matches the version. Not runtime-tested.
- **Doc-verified**: stated in official PopMan documentation or website text.
- **Runtime-verified**: confirmed with files written by a genuine PopMan installation. **None so far.** PopMan was not executed.
- **UNVERIFIED**: no primary evidence was obtained.

## Versions and storage formats

| PopMan version / format | Verified? | Evidence | Notes |
|---|---|---|---|
| 1.3.18 (2023-03-23): INI (`PopMan.ini`, portable) | Source-verified; Doc-verified (existence and location) | `Z1:Settings.cpp`, `Z1:PopMan.cpp`, `Z1:PopMan.h` (version 1.3.18), `Z2:HowSettingsAreStored.txt`, `Z2:PopMan.ini` (0-byte placeholder), W2 | Primary migration target. ANSI code page, no BOM, CRLF, `§` escaping, lexicographic key order, sections are key paths. Exact ACP choice is UNVERIFIED. Not runtime-verified |
| 1.3.18: registry (`HKCU\Software\PopMan`) | Source-verified; Doc-verified | `Z1:Settings.cpp`, `Z1:RegKey.cpp`, `Z2:HowSettingsAreStored.txt` | `REG_SZ` (with `§` escaping) and `REG_DWORD`. Same key tree as the INI. PopMan reads strings into a fixed 300-TCHAR buffer; longer values are treated as absent (an over-long `Pass` rejects the account). MailMonitor reads them in full and reports |
| 1.3.18: data folder (`%APPDATA%\PopMan\` or `<exe>\Data\`) | Source-verified; Doc-verified | `Z1:PopMan.cpp` `GetAppDataPath`/`GetGlobalAppDataPath`; `Z2:HowSettingsAreStored.txt` | The documentation mentions XP-era paths; the code uses `CSIDL_APPDATA` |
| 1.3.18: `Rules.txt` (ANSI/Latin-1 or UTF-8 with BOM) | Source-verified; Doc-verified (syntax) | `Z1:Rule.cpp`, `Z1:Tokenizer.cpp`, `Z3:html/Rules.htm`, `Z2:ExampleRules.txt`, W3 | UTF-8 requires a BOM (since 1.3.18). Without a BOM, bytes map 1:1 to code points (Latin-1) |
| 1.3.18: `BlackList.dat` / `WhiteList.dat` | Source-verified | `Z1:MailAddressFilterList.cpp` | One entry per line; ANSI |
| 1.3.18: `MailCache.dat` | Source-verified | `Z1:PopManDoc.cpp`, `Z1:Mail.cpp` | Not imported (obfuscated signatures) |
| 1.3.18: account `Pass` / `Settings\CurrPd` secret encoding | Source-identified only (not runtime-verified, not byte-verified) | `Z1:StrFunctions.cpp` `Crypt`; `Z1:Account.cpp`; `Z1:PopMan.cpp` | Reversible static-key obfuscation. **Not reliably verified.** Password migration Deferred (`popman.md` §8) |
| 1.3.18: Gmail OAuth marker (`OAUTH2:GMAIL:` + refresh token inside `Pass`) | Source-verified; Doc-verified | `Z1:OAuth2.h`, `Z1:DlgAccount.cpp`, W4 | Never imported; fresh OAuth required |
| 1.3.18: plugin protocol names `POP3 SSL`, `POP3 APOP`, `POP3 SSL+APOP`, `IMAP4rev1`, `IMAP4rev1 (SSL)` | Partially verified (static binary strings plus source references) | `Z2:Plugins/*.dll` string scan; `Z1:DlgAccImport.cpp` (`IMAP4rev1`, `IMAP4rev1 (SSL)`); W2 (`POP3 SSL`) | Plugin sources were not published in Z1 |
| 1.3.18: IMAP plugin `Parameters` string | UNVERIFIED (format inferred from binary format strings only) | `Z2:Plugins/ProtocolIMAP4rev1.dll` strings `Mailbox = "%s"; … FastMode = "%s"` | Semantics and defaults unknown (W3 1.3.1: `FastMode` "enabled by default"); import `Mailbox` only, with validation. No certificate-validation or TLS-off setting is ever imported |
| 1.3.3 – 1.3.17: INI/registry | Partially inferred (UNVERIFIED) | W3 change log: 1.3.3 "Store settings in PopMan.ini file in deterministic order (lexicographically)"; 1.3.2 "Proper Unicode support"; 1.3.13/1.3.15 Gmail OAuth; 1.3.7 `POP3 TLS` | Same key schema expected; key order is irrelevant to the parser. Rules files without a BOM in all versions; UTF-8 BOM rules only from 1.3.18. `Color`/`Print` actions only from 1.3.17/1.3.18 |
| 1.3.2: INI | UNVERIFIED | W3 1.3.2 ("Proper Unicode support"; "Mark As Seen On Server") | Key order may be non-lexicographic (pre-1.3.3). Encoding behaviour unknown; treat as ANSI |
| 1.3.1 (2010-04-12) and 1.3 betas | UNVERIFIED | W3 1.3.1 (`MultiLineTabs`, Protect, Windows Mail import); `Z3:html/WhatsNew.htm` (plugins, tabs, themes, rules, black and white lists introduced in 1.3) | Likely an ANSI (non-Unicode) build; `§` escaping origin unknown. Test with user-supplied sanitized samples before claiming support |
| 1.2.x and earlier | UNVERIFIED | `Z2:Languages/ReadMe.txt` mentions "PopMan 1.2 German Translation" as an example comment only | No rules, lists, plugins or tabs (introduced in 1.3 per `Z3:html/WhatsNew.htm`). Account key schema unknown. Do not claim support |
| 1.3.x INI created by PopMan's one-time registry-to-INI import (0-byte `PopMan.ini`) | Source-verified (not runtime-verified) | `Z1:PopMan.cpp` `ImportRegistrySettings`; `Z1:Settings.cpp` `SetValue` | Strings are double `§`-masked (`§§n` for a registry `§n`); unescape once, as PopMan does. Registry strings ≥ 300 TCHARs were dropped by that import |
| Hand-edited INI (UTF-8 with or without BOM, LF endings, comments) | Tolerated by design (not a PopMan format) | `popman.md` §3.4 | PopMan itself would mis-read LF-only files; MailMonitor accepts them and warns |
| Registry export `.reg` files (user-provided) | Not supported initially | — | Possible later via a `.reg` (UTF-16LE) parser; Deferred |

## Support statement for the migration wizard (initial release)

- **Supported (settings-only):** PopMan 1.3.x configurations in INI or registry form, with the 1.3.18 key schema. Unknown keys are reported, not fatal.
- **Best effort:** versions before 1.3.18. The importer shows a warning: "Version not verified; review imported settings".
- **Not supported:** PopMan before 1.3, third-party plugin protocols, and credential import.
- **Runtime verification gap:** before the Phase 5 release, maintainers should generate synthetic fixtures with a genuine PopMan 1.3.18 on a disposable VM, using test accounts and no real credentials. Use them to confirm the INI byte format, the encoding and the registry types, then update this matrix to "Runtime-verified".
