# MailMonitor

> **This is the old .NET version (up to 0.1.0-beta.6), kept only as a backup.** MailMonitor is now written in Rust; the current
> source code is on the [`main` branch](https://github.com/shaarkys/MailMonitor/tree/main). Nothing is built, tested or released from this branch.

[![Release](https://img.shields.io/github/v/release/shaarkys/MailMonitor?include_prereleases)](https://github.com/shaarkys/MailMonitor/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**See what is waiting in all your mailboxes, without opening a mail program.**

MailMonitor is a small Windows app that sits in the system tray and watches your IMAP and POP3 accounts. It tells you about new
mail, shows all messages in one list, and lets you read, filter and delete them directly on the server, before anything is
downloaded to your mail program.

![Main window: messages of two accounts in one list, coloured by account and by rules, with a text preview](docs/images/main-window.png)

[**Download the latest version**](https://github.com/shaarkys/MailMonitor/releases) for Windows 10 and 11. It is free and open source.

## What it does

- **All accounts in one place.** One list for every mailbox, or separate tabs or a folder tree. Each account has its own colour.
- **Tells you about new mail.** A popup in the corner of the screen, a number on the tray icon, and do-not-disturb hours.
- **Safe preview.** Messages are shown as plain text, or formatted with one click. Pictures from the internet are loaded only if you allow it, and suspicious links and attachments are pointed out.
- **Cleans up on the server.** Delete messages right away, or mark them and delete them together. New accounts are read-only until you allow changes.
- **Rules.** Highlight, categorize, silence, flag, move or mark messages for deletion. A new rule first only simulates, so you can see what it would do.
- **Easy start.** The account wizard finds the server settings. Accounts can be imported from Thunderbird and PopMan.
- **Private.** No account with us, no cloud service, no telemetry. Passwords are encrypted by Windows and never written to settings or log files.
- English and Czech, light and dark theme, optional start with Windows.

It does not write or send mail: it works next to Outlook, Thunderbird or webmail and does not replace them.

## Screenshots

**Warnings before you click.** A link that leads somewhere else than its text says, a dangerous attachment, blocked remote content:

![A suspicious message in the dark theme, with a warning about a misleading link and a dangerous attachment](docs/images/suspicious-message.png)

**Rules** decide what is important:

![Rules window with conditions and actions](docs/images/rules.png)

**New mail** at a glance, without taking the keyboard focus:

![Popup listing new messages from two accounts](docs/images/new-mail-popup.png)

The screenshots show made-up messages.

## Which accounts work

| Account | How |
| --- | --- |
| Any IMAP or POP3 mailbox with SSL/TLS or STARTTLS | User name and password. Unencrypted connections are not supported. |
| Gmail | IMAP with an [app password](https://support.google.com/accounts/answer/185833) (needs 2-Step Verification in your Google account). |
| Yahoo, iCloud, GMX, Fastmail, Seznam | Server settings are built in. Some of them also need an app password. |
| Outlook.com, Microsoft 365 | Microsoft requires its own sign-in. It is built in, but for now you have to [register a client ID yourself](docs/authentication/developer-setup.md). |

## Install

Download one file from the [releases page](https://github.com/shaarkys/MailMonitor/releases). You need no administrator rights and no .NET.

| File | Use |
| --- | --- |
| `…-win-x64-Setup.exe` | Installer for most computers |
| `…-win-arm64-Setup.exe` | Installer for Windows on ARM |
| `…-Portable.zip` | No installation: unpack and start. Settings stay in the folder. |

The current version is a **beta**. It is [not digitally signed](docs/code-signing-policy.md), so Windows SmartScreen shows a warning; you can compare the file with the
published SHA-256 checksums. Uninstall it in Windows Settings > Apps; your accounts and settings are kept. More: [Windows guide](docs/deployment/windows.md).

**Known limits:** new versions are announced, but you download and install them yourself, and there is no Linux or macOS version.

Found a problem or missing something? [Open an issue](https://github.com/shaarkys/MailMonitor/issues). Please leave out passwords and private mail content.

## Privacy and security

MailMonitor connects only to the mail servers and sign-in services of the accounts you set up. It asks GitHub for
new versions only when you choose that, or once a day if you turn it on. Details: [privacy](docs/privacy.md) and
[security policy](SECURITY.md).

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (10.0.405 or later) and Windows.

```shell
dotnet build MailMonitor.slnx
dotnet test --solution MailMonitor.slnx
dotnet run --project src/MailMonitor.Desktop -- --demo
```

`--demo` adds accounts with made-up messages, so you can try the app without a mailbox. More in the [development guide](docs/development.md) and
[CONTRIBUTING](CONTRIBUTING.md). Changes in each version: [CHANGELOG](CHANGELOG.md).

## Support development

If this app is useful to you, you can optionally support its development:
[GitHub Sponsors](https://github.com/sponsors/shaarkys) · [Ko-fi](https://ko-fi.com/bretislavkubesa) · [PayPal](https://www.paypal.com/paypalme/bkubesa)

## Credits

MailMonitor is inspired by [PopMan](https://www.ch-software.de/popman/) by Christian Hübner, a mail checker that has not kept up with
modern mail services but is still useful after many years. MailMonitor is an independent project, written from scratch and not affiliated with PopMan.

Released under the [MIT License](LICENSE). Third-party components: [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES.md).
