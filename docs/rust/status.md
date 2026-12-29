# Status of the Rust version

Status date: 2026-12-29, branch `experimental/rust-migration`. The .NET version stays the released application.

Meaning of the columns: **Tests** = automated tests with synthetic data. **Live** = seen working in the running program with demo
accounts on Windows 11 x64. "No" is not a known defect; it only says that nobody has checked it.

**Not checked at all: a real mail server, a real Microsoft or Google sign-in, ARM64 hardware.** Until that has happened, the Rust
version is not a replacement.

## Functional parity

| Area | Implemented | Tests | Live | Notes |
|---|---|---|---|---|
| Account wizard, discovery, connection test | Yes | Yes | First page | Discovery over the network not run |
| Accounts window: edit, password, folders, colour, sound, sign-in state | Yes | Yes | Opened | The colour is chosen from swatches |
| Several accounts at once, retry, pause, refresh | Yes | Yes | Yes | |
| IMAP: IDLE, UIDVALIDITY, QRESYNC, move, permanent deletion | Yes | Yes, loopback servers | No | |
| POP3: UIDL, TOP, deletion with verification | Yes | Yes, loopback servers | No | Stricter check of the result than .NET |
| Implicit TLS, STARTTLS, certificate check with revocation | Yes | Yes, synthetic chains | No | |
| Microsoft sign-in (Windows account broker, browser) | Yes | Parts | Broker found | See the manual tests |
| Google sign-in | Yes | Yes, simulated answers | No | As in .NET only with an own registration |
| Unified list, account tree, tabs, folders | Yes | Yes | Yes | |
| Sorting, column selection and width, multiple selection, grouping, search | Yes | Yes | Partly | Widths shrink in proportion instead of scrolling sideways |
| Safe text preview, link and attachment warnings | Yes | Yes | Yes | |
| Formatted view (WebView2) | Yes | Yes | Yes | No network access with a hostile page, compared with an unprotected control |
| Pictures from the internet on request | Yes | Yes, loopback | No | |
| Read state, flag, trash, permanent deletion, mark and delete later | Yes | Yes | Read state | |
| Rules: editor, test, history, import, export, PopMan text | Yes | Yes | Opened | Regular expressions: see below |
| New-mail popup, do not disturb, sounds | Yes | Yes | Popup | Popup never took the focus; sound not heard |
| Tray icon with count, close and minimize to tray | Yes | Yes | Yes | |
| Single instance, start with Windows, installer hooks | Yes | Yes | Single instance | |
| Settings, live theme | Yes | Yes | Opened | Do-not-disturb times are typed |
| Import from PopMan and Thunderbird | Yes | Yes, synthetic files | First page | |
| Diagnostics with redacted report, log files | Yes | Yes | Yes | |
| Update check | Yes | Yes, simulated answers | No | |
| Czech and English, light and dark theme | Yes | Yes | Yes | |
| Portable mode, demo mode | Yes | Yes | Yes | |
| Accessibility | Yes | No | Names, roles and actions read through UI Automation | Not tried with a screen reader |
| macOS, Linux | No | No | No | The crates separate Windows code, nothing was built there |

## Data of the .NET version

Settings, database, rules, sign-in registrations and secrets keep their files and formats. Both directions were tested with synthetic
files: the Rust version opened files written by .NET and the other way round, including DPAPI secrets. No migration step is needed, so
going back only means installing the .NET version again.

Exception: the token cache of MSAL is not read. Accounts signed in through the browser, and probably personal Microsoft accounts, need
one new sign-in ([ADR 0022](../adr/0022-rust-microsoft-sign-in.md)).

## Known limitations

- Rules: regular expressions with balancing groups or conditionals are reported as invalid. The hint in the editor still names the
  100 ms limit of .NET; the Rust version limits the number of steps.
- When the light or dark theme is chosen by hand and Windows uses the other one, title and menu bar keep the colour of Windows.
- Tooltips and menus of our window are probably covered by the formatted view where they overlap. Browser shortcuts such as Ctrl+F are off there.
- A network that blocks the servers for certificate revocation makes the connection fail, as in the .NET version.
- Update check, token requests and discovery do not use a proxy.
- The certificate check of other systems than Windows accepts an unknown revocation status. This has to change before a release there.
- After signing in and then cancelling the account wizard, the token stays in the secret store, as in the .NET version.

## What has to be tested by hand

Use a separate Windows user or the portable copy, and test mailboxes only.

1. Work account: add it with the Windows account broker; once with a new sign-in, once with the account Windows already knows.
2. The same with MFA, a security key or Windows Hello, and on a device with Conditional Access that requires a compliant device.
3. Personal Outlook.com account. Google with an own registration.
4. Leave the program running for more than an hour: the token has to be renewed without a dialog. Sign out in the accounts window.
5. IMAP and POP3 at your usual providers: new mail through IDLE, sleep and wake-up, network off and on.
6. In a test mailbox: move to Trash, permanent deletion, mark and delete, a rule that moves messages. Compare with webmail.
7. Open a copy of an existing data folder: accounts, rules, read marks and passwords have to be there. Then open the same copy with .NET.
8. Installer over the .NET version and back; uninstall; start with Windows.
9. ARM64: everything above at least once.
10. Two monitors with different scaling; a screen reader; the popup during a full-screen program.
