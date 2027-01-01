# Implementation status

Status date: 2026-12-30. MailMonitor is written in Rust since 0.2.0-beta.1. Versions up to 0.1.0-beta.6 were the .NET version; its code and its
status document are on the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/blob/dotnet/docs/implementation-status.md).

- **Tests**: automated tests with synthetic data.
- **Used**: seen working in the running program on Windows 11 x64. "Real" means with real accounts, reported by the owner on 2026-12-29;
  "demo" means with the demo accounts. "No" is not a known defect; it only says that nobody has checked it.

**Not checked with real servers:** Google sign-in, sign-in under Conditional Access or with a security key, and deleting over POP3.

## Features

| Area | Implemented | Tests | Used | Notes |
|---|---|---|---|---|
| Account wizard, discovery, connection test | Yes | Yes | First page | Discovery over the network not run |
| Accounts window: edit, password, folders, colour, sound, sign-in state | Yes | Yes | Opened | The colour is chosen from swatches |
| Several accounts at once, retry, pause, refresh | Yes | Yes | Demo | |
| IMAP: IDLE, UIDVALIDITY, QRESYNC, move, permanent deletion | Yes | Yes, loopback servers | Real: receiving, reading, moving to Trash, deleting | Gmail: permanent deletion through the Trash (2027-01-01) is tested with a loopback server only |
| POP3: UIDL, TOP, deletion with verification | Yes | Yes, loopback servers | Real: sign-in and receiving | The sign-in that failed at first works since 0.2.0-beta.1. Deleting was not tried with a real server. |
| Implicit TLS, STARTTLS, certificate check with revocation | Yes | Yes, synthetic chains | Real (with IMAP) | |
| Microsoft sign-in (Windows account broker, browser) | Yes | Parts | Real | Not checked: work accounts with special requirements, see the manual tests |
| Google sign-in | Yes | Yes, simulated answers | No | Only with an own registration; Gmail works with an app password |
| Unified list, account tree, tabs, folders, grouping | Yes | Yes | Real | |
| Sorting, column selection and width, multiple selection, grouping, search | Yes | Yes | Partly | Widths shrink in proportion instead of scrolling sideways |
| Safe text preview, link and attachment warnings | Yes | Yes | Real | |
| Formatted view (WebView2) | Yes | Yes | Yes | No network access with a hostile page, compared with an unprotected control |
| Pictures from the internet on request | Yes | Yes, loopback | No | |
| Read state, flag, trash, permanent deletion, mark and delete later | Yes | Yes | Read state | |
| Rules: editor, test, history, import, export, PopMan text | Yes | Yes | Opened | Regular expressions: see below |
| Rules for messages already listed, permanent deletion by a rule, applying rules to selected messages (2027-01-01) | Yes | Yes | Demo mode only | Not tried with real mail |
| Handing new messages over to agents: choice in rules, permissions, queue, history ([ADR 0023](adr/0023-handing-messages-to-agents.md)), target ChatGPT Dots with an automatic tunnel ([ADR 0024](adr/0024-chatgpt-dots.md)) | Yes | Yes | Demo mode only | On 2026-12-30 a real Dot was notified through the automatic tunnel and read demo messages. Not tried: real mail, text and attachments with a real Dot, running for more than a day. |
| Connection to ChatGPT in the status bar | Yes | Yes | Demo mode, turned off only | |
| Export and import of all settings, without passwords and keys | Yes | Yes | Demo mode | Moving to a second computer not tried |
| New-mail popup, do not disturb, sounds | Yes | Yes | Popup | Popup never took the focus; sound not heard |
| Tray icon with count, close and minimize to tray | Yes | Yes | Yes | |
| Single instance, start with Windows, installer hooks | Yes | Yes | Single instance | |
| Open the default or a chosen mail program | Yes | Yes | Chosen program | Store apps such as the new Outlook not tried |
| Settings, live theme | Yes | Yes | Real | Do-not-disturb times are typed |
| Import from PopMan and Thunderbird | Yes | Yes, synthetic files | First page | |
| Diagnostics with redacted report, log files | Yes | Yes | Yes | |
| Update check | Yes | Yes, simulated answers | No | |
| English and Czech, light and dark theme | Yes | Yes | Yes | |
| German, Spanish, French, Italian, Dutch, Polish, Russian | Yes | Completeness, placeholders, plural forms | Pictures of the main windows | Translated by AI and not yet read by native speakers |
| Portable mode, demo mode | Yes | Yes | Yes | |
| Accessibility | Yes | No | Names, roles and actions read through UI Automation | Not tried with a screen reader |
| macOS, Linux | No | No | No | The crates separate Windows code, nothing was built there |

## Installer

The release workflow installs, starts and uninstalls the setup program silently on clean Windows machines of GitHub, for x64 and ARM64, and
checks that user data stays. The owner uses the installed x64 version. Beyond that test, nobody has used the program on ARM64.

## Updating from the .NET version

Settings, database, rules, sign-in registrations and passwords keep their files and formats, so there is no migration step, and installing
0.1.0-beta.6 again goes back. This was tested in both directions with synthetic files.

Exception: the token cache of MSAL is not read. Accounts signed in through the browser, and probably personal Microsoft accounts, need
one new sign-in ([ADR 0022](adr/0022-rust-microsoft-sign-in.md)).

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
6. In a test mailbox: move to Trash, permanent deletion, mark and delete, a rule that moves messages, a rule that deletes permanently, rules applied to selected messages. Compare with webmail. At Gmail check that Shift+Delete leaves the message neither in the Trash nor in All Mail.
7. Open a copy of an existing data folder: accounts, rules, read marks and passwords have to be there. Then open the same copy with .NET.
8. Installer over the .NET version and back; uninstall; start with Windows.
9. ARM64: everything above at least once.
10. Two monitors with different scaling; a screen reader; the popup during a full-screen program.
