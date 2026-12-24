# MailMonitor

> **MailMonitor is a provisional name.** The product name is set by the MSBuild property `ProductName` in [`Directory.Build.props`](Directory.Build.props) (default `MailMonitor`). Keep the name configurable and do not hard-code it in new code.

MailMonitor is a secure, lightweight desktop mail monitor. It is a modern replacement for [PopMan](https://www.ch-software.de/popman/). It watches your mailboxes in the background and shows what is waiting on the server. It lets you inspect, filter and manage incoming messages directly on the server, without downloading whole mailboxes.

It is built with C#, .NET 10 LTS and Avalonia UI. Windows is the primary platform. The architecture is cross-platform from the start, so native Linux and macOS releases stay possible.

## What it is, and what it is not

It **is**:

- a background monitor for several accounts (IMAP, POP3, Microsoft 365 / Outlook.com via Microsoft Graph, Gmail via the Gmail API);
- a compact, information-dense message overview with safe plain-text preview;
- a local rule engine for highlighting, notification control and carefully guarded clean-up;
- local-first: no application account, no cloud backend, no telemetry.

It is **not**:

- a full email client like Outlook or Thunderbird (no composing or sending mail, no full offline mailbox);
- an HTML mail renderer (preview is plain text by default);
- a password-recovery tool for legacy PopMan configurations.

## Status

**Pre-alpha. IMAP and POP3, OAuth sign-in, rules and settings import are implemented. Not production ready. IMAP and POP3 support has only been tested against in-process fake servers, never against a real mail server: do not use it with mailboxes you care about.**

| Area | State |
| --- | --- |
| Phase 0: research and architecture (PopMan analysis, parity matrix, provider and auth research, threat model, dependency assessment) | Done (see [docs](#documentation-map)) |
| Phase 1: .NET solution, Avalonia shell, MVVM, DI, settings, SQLite cache, localization (English, Czech), logging, credential-store interfaces, mock provider, unit tests | Done (accepted 2026-12-10). The macOS/Linux credential stores and some main-window items remain partial; see [docs/implementation-status.md](docs/implementation-status.md) |
| Phase 2: IMAP and POP3 providers (MailKit), account wizard with presets and autoconfiguration, connection test, capability-driven commands | Done: tested against fake servers only; **not validated against real servers** |
| Microsoft Graph and Gmail API providers | Not started (Phases 3 and 4). |
| OAuth sign-in (Microsoft, Google) for IMAP/POP3 | Implemented and wired into the wizard, the Accounts window and Settings; tested with fakes only, **never against a real Microsoft or Google account**. Needs an app registration (client ID), see below. |
| PopMan and Thunderbird settings import | Implemented (File > Import); tested with synthetic files only ([docs/migration/popman.md](docs/migration/popman.md), [docs/migration/thunderbird.md](docs/migration/thunderbird.md)) |
| System tray and notifications | Partial: tray icon with menu, close/minimize to tray and start minimized; new-mail popup on the desktop, start with Windows (no native OS toasts, no sound playback) |
| Rules | Implemented: rules run after every synchronization and before notifications; Rules window (Tools > Rules, Ctrl+R) with editor, dry-run test, history, JSON import/export and PopMan rule paste; rule colours and categories in the message list and preview. Tested with the mock provider and fakes only; server actions **never run against a real server** |
| Auto-start | Implemented for Windows (Settings > Window) |
| Installer and portable ZIP | Implemented for Windows x64 and ARM64; the x64 installer is installed, started and uninstalled automatically on a clean GitHub-hosted Windows machine; ARM64 has not been run yet |
| Code signing | Prepared for SignPath Foundation, not active yet: see the [code signing policy](docs/code-signing-policy.md) |
| Automatic updates | Not started; there is no update check |
| Linux and macOS | **Not supported.** They compile because the code is cross-platform, but they have not been run or tested. |

[docs/implementation-status.md](docs/implementation-status.md) has the detailed, current status. [docs/backlog.md](docs/backlog.md) has the prioritized plan.

## Download

Download from the [releases page](https://github.com/shaarkys/MailMonitor/releases); early versions are prereleases. Windows 11 or
Windows 10, no administrator rights and no .NET installation needed.

| File | Use |
| --- | --- |
| `MailMonitor-<version>-win-x64-Setup.exe` | Installer for the current user, for most computers |
| `MailMonitor-<version>-win-arm64-Setup.exe` | The same for Windows on ARM |
| `MailMonitor-<version>-win-x64-Portable.zip`, `…-win-arm64-Portable.zip` | Unpack and start; settings and data stay in the folder |
| `MailMonitor-<version>-SHA256SUMS.txt` | Checksums |

The installer adds the program, a Start menu entry and an entry in Settings > Apps; starting with Windows is an option in the settings. Uninstall in Windows
Settings > Apps: your accounts and settings are kept. Previews marked **UNSIGNED PREVIEW** have no code signature, so Windows
SmartScreen may warn about them. More: [docs/deployment/windows.md](docs/deployment/windows.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).
This applies from the first signed release; the project has not been accepted yet.

- Committers, reviewers and approvers: [shaarkys](https://github.com/shaarkys)
- Privacy: this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. See [privacy](docs/privacy.md).

Details: [docs/code-signing-policy.md](docs/code-signing-policy.md).

## What works

### What you can do now

- Build and run the desktop app on Windows.
- Add an IMAP or POP3 account with the account wizard (File > Add account): it proposes settings from built-in presets
  and the mail domain, tests the connection in memory before anything is saved, and stores the password only in the
  system credential store. This path has **not** been tried against a real server yet.
- See synthetic accounts and messages from the mock provider in the main window, with sorting, search, preview, message operations against the mock, account management, settings and diagnostics.
- Import accounts and rules from PopMan or Thunderbird (File > Import). Passwords are never imported.
- Create rules (Tools > Rules, Ctrl+R, or "Create rule from message…" in the message context menu): highlight messages
  in a colour, assign categories, silence notifications (PopMan "NotNew"), flag, mark as read, protect, or move to
  Trash or a folder. New rules start in simulation; moving messages needs an explicit per-rule authorization and is
  capped per run. Test a rule against cached messages before saving it, see what rules did in the history, export and
  import rules as JSON, or paste the text of a PopMan `Rules.txt`. `--demo` on an empty configuration also adds three example rules.
- Sign in with Microsoft (Outlook.com, Microsoft 365) for IMAP/POP3 once a client ID is configured (see below).
- Use the tray icon and the new-mail popup, and start the application with Windows.
- Run the unit tests.

### Enabling Microsoft sign-in for development

Microsoft does not accept passwords for `outlook.office365.com` IMAP/POP3, so those accounts need OAuth sign-in, and
sign-in needs a client ID from an app registration. Source builds contain none, and MailMonitor never reuses the IDs
of Outlook, Thunderbird or PopMan. Register your own public-client app in the Microsoft Entra admin center as
described in [docs/authentication/developer-setup.md](docs/authentication/developer-setup.md), then either:

- add it in the app under Settings > Advanced: OAuth registrations (takes effect immediately), or
- put the client ID into `oauth-providers.local.json` in the configuration folder (`%APPDATA%\MailMonitor`) and restart.

Google works the same way with a Desktop OAuth client from your own Google Cloud project.

### What does not work yet

- Verified operation with real mail servers (IMAP/POP3 code exists but is untested against them).
- Verified sign-in with Microsoft or Google: the code exists but this build ships no app-owned client ID, and no real sign-in has been tried.
- Gmail through the Gmail API. Gmail OAuth over IMAP/POP is offered only in Advanced mode with your own registration, because it needs full mailbox access.
- Native OS (toast) notifications; the application shows its own popup window. Auto-start exists on Windows only.
- Rule sounds: the "Play sound" action is stored and selects the notification sound, but no sound is played until native notifications exist.
- Rule server actions (flag, mark as read, move) have only been exercised against the mock provider.
- Signed releases and automatic updates.

## Planned features

- Multiple accounts per provider: generic IMAP and POP3 (TLS or mandatory STARTTLS only), Microsoft Graph (Outlook.com, Hotmail, Live, Microsoft 365), Gmail API (Gmail, Google Workspace), plus verified presets (Yahoo, iCloud, GMX, Fastmail, Seznam/Email.cz/Post.cz).
- Modern authentication: OAuth 2.0 authorization code with PKCE in the system browser or the Windows broker (WAM). No password collection for Microsoft or Google.
- Two permission profiles per account: **read-only monitoring** and **mailbox management**. Read-only is enforced locally as well as by provider scopes.
- Metadata-first, incremental synchronization (Graph delta, Gmail history, IMAP UID/CONDSTORE/QRESYNC, POP3 UIDL/TOP) with backoff, throttling support and cursor safety.
- Safe plain-text preview. No remote content, no scripts, explicit and inspected link opening.
- Message operations with truthful state: pending, confirmed, failed and ambiguous are shown separately, and messages never disappear when a server operation failed.
- System tray, de-duplicated notifications, do-not-disturb, lock-screen privacy, start minimized, auto-start.
- Local rule engine with simulation (dry-run), guarded destructive actions and regex time limits.
- One-way, settings-only import of PopMan 1.3.x configurations (no passwords).
- English and Czech UI. Light, dark and system themes. Keyboard and screen-reader accessibility.

## Privacy

MailMonitor talks only to the mail servers and sign-in services of the accounts you set up. There is no telemetry, no advertising, no
cloud service of the project and no update check. What is stored on your computer, and where: [docs/privacy.md](docs/privacy.md).

## Security principles

- **Secrets stay in the operating-system vault.** Passwords and tokens go to DPAPI / Windows Credential Manager, macOS Keychain or Linux Secret Service, or to an explicitly unlocked encrypted vault. Configuration files contain only opaque references. If no secure store is available, the app **fails closed** and never falls back to plaintext.
- **No plaintext transports.** IMAP and POP3 require implicit TLS or mandatory STARTTLS, with full certificate and host-name validation. There is no option to turn this off.
- **Least privilege.** No send permissions, no access to calendars, contacts or files. Permission escalation is explicit and user-driven.
- **Tokens go only where they belong.** Each access token is bound to one resource and is only attached to requests for that resource's allowed hosts.
- **Mail content is untrusted.** Headers, bodies, attachment names, server responses and imported configuration are parsed with size, depth and time limits.
- **No secrets in logs.** Passwords, tokens, authorization codes, authorization headers and message bodies are never logged. Redaction happens at the source.
- **Local-first.** No analytics, no advertising, no cloud sync, no automatic diagnostic upload.

See [SECURITY.md](SECURITY.md), the [threat model](docs/security/threat-model.md) and [privacy](docs/privacy.md).

## Build and run

### Prerequisites

- **.NET SDK 10.0.405 or a later 10.0 feature band.** [`global.json`](global.json) pins `10.0.405` with `rollForward: latestFeature`. See [docs/development.md](docs/development.md) for installation, including a user-local install without administrator rights.
- Windows 11 or Windows 10 (x64 or ARM64) for running the desktop app. Building on Linux or macOS may work but is untested.
- No OAuth registrations, mail accounts or network access to mail servers are needed to build it and to run it with the mock provider.

### Commands

From the repository root:

```shell
dotnet restore MailMonitor.slnx
dotnet build MailMonitor.slnx
dotnet test --solution MailMonitor.slnx
dotnet run --project src/MailMonitor.Desktop
```

Notes:

- Warnings are errors (`TreatWarningsAsErrors`). A build with any warning fails.
- Tests use xUnit v3 on Microsoft.Testing.Platform (selected in `global.json`). Run one test project with `dotnet test --project tests/MailMonitor.Core.Tests`.
- To use a different product name: `dotnet build MailMonitor.slnx -p:ProductName=MyName`.

### Portable mode

The portable ZIP contains a file named `portable.flag` next to the application executable. With it, the app keeps its configuration, cache and logs in the application folder instead of the per-user profile. The file is only for the portable ZIP and for developer builds: a copy installed by the setup program ignores it, because uninstalling or upgrading deletes the program folder. Portable mode does **not** make stored credentials portable or more secure. Secrets still need an OS vault or, later, an explicitly unlocked encrypted vault. See [docs/security/credential-storage.md](docs/security/credential-storage.md).

## Repository layout

```text
MailMonitor.slnx            Solution (SDK-style .slnx)
global.json                 SDK pin and test runner selection
Directory.Build.props       Shared build settings (net10.0, nullable, warnings as errors, NuGet audit)
Directory.Packages.props    Central package versions
src/
  MailMonitor.Core/            Domain model and contracts. No UI, database, network or platform dependencies.
  MailMonitor.Application/     Use cases and background orchestration (sync coordination, operations)
  MailMonitor.Authentication*/ OAuth registry, sign-in and tokens (Microsoft, Google)
  MailMonitor.Security/        Secret storage, log redaction, safe text and link handling
  MailMonitor.Infrastructure/  Versioned JSON configuration, SQLite cache, logging, app paths
  MailMonitor.Providers.MailKit/ IMAP and POP3 provider
  MailMonitor.Providers.Mock/  Deterministic synthetic provider (no network)
  MailMonitor.Desktop/         Avalonia UI and composition root
tests/
  MailMonitor.Core.Tests/            Core, Application and mock-provider tests
  MailMonitor.Infrastructure.Tests/  Configuration, SQLite and logging tests
  MailMonitor.Provider.Tests/, MailMonitor.Authentication*.Tests/  Mail provider and sign-in tests
  MailMonitor.Security.Tests/        Secret store, redaction and safe-content tests
  MailMonitor.Desktop.Tests/         View-model and headless UI tests
build/                       Installer, portable ZIP and release scripts (PowerShell 7)
.github/workflows/           Continuous integration and releases
docs/                        Research, architecture, security, providers, migration, deployment
```

## Documentation map

| Topic | Document |
| --- | --- |
| Product specification | [Instructions.MD](Instructions.MD) |
| Development setup and troubleshooting | [docs/development.md](docs/development.md) |
| Rules for contributors and coding agents | [AGENTS.md](AGENTS.md), [CONTRIBUTING.md](CONTRIBUTING.md), [CLAUDE.md](CLAUDE.md) |
| Implementation status and backlog | [docs/implementation-status.md](docs/implementation-status.md), [docs/backlog.md](docs/backlog.md) |
| Dependencies, versions, licenses, open decisions | [docs/architecture/dependencies.md](docs/architecture/dependencies.md) |
| Security policy and vulnerability reporting | [SECURITY.md](SECURITY.md) |
| Threat model, OAuth checklist, credential storage, data retention | [docs/security/](docs/security/) |
| Privacy | [docs/privacy.md](docs/privacy.md) |
| Microsoft and Google OAuth registration | [docs/authentication/microsoft.md](docs/authentication/microsoft.md), [docs/authentication/google.md](docs/authentication/google.md) |
| Providers (IMAP/POP3, Graph, Gmail, presets, autoconfiguration) | [docs/providers/](docs/providers/) |
| PopMan analysis, parity matrix, migration | [docs/research/](docs/research/), [docs/migration/](docs/migration/) |
| Deployment per OS | [Windows](docs/deployment/windows.md), [Linux](docs/deployment/linux.md), [macOS](docs/deployment/macos.md) |
| Releasing and code signing | [docs/deployment/releasing.md](docs/deployment/releasing.md), [docs/code-signing-policy.md](docs/code-signing-policy.md) |
| Version history | [CHANGELOG.md](CHANGELOG.md) |

## Version control

Commit work in reviewable increments. The [`.gitignore`](.gitignore) already excludes build output, local OAuth configuration, databases, logs and `PopMan.ini` files. Never commit real PopMan configurations, account data, tokens or OAuth client secrets.

## License

MailMonitor is free and open-source software under the [MIT License](LICENSE). Third-party components keep their own licenses, see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

- MailMonitor is an **independent, clean-room implementation**. It contains no PopMan source code, resources, help text, translations, icons or other assets. See [docs/research/popman-analysis.md](docs/research/popman-analysis.md) §7.
- PopMan is licensed under the GNU GPL version 2 or (at your option) any later version. Because no PopMan code is used, PopMan's license does not apply to MailMonitor. Reading PopMan configuration files for import relies only on interoperability facts.
- PopMan's name, logos and icons are not used as branding. Its OAuth client registrations are never reused.
- Third-party dependencies and their licenses are listed in [docs/architecture/dependencies.md](docs/architecture/dependencies.md).

## Support development

If this app is useful to you, you can optionally support my ongoing development and maintenance:

- [GitHub Sponsors](https://github.com/sponsors/shaarkys)
- [Ko-fi](https://ko-fi.com/bretislavkubesa)
- [PayPal](https://www.paypal.com/paypalme/bkubesa)

Contributions are appreciated, never required, and do not affect features or support.

## Acknowledgement

MailMonitor is inspired by **PopMan** by Christian Hübner ([ch-software.de/popman](https://www.ch-software.de/popman/)), a long-standing, practical mail monitor for Windows. MailMonitor is an independent project. It is not affiliated with, endorsed by or supported by Christian Hübner or PopMan.
