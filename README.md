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

**Pre-alpha. Phase 2 (IMAP and POP3) is implemented; OAuth sign-in and settings import are integrated but not yet committed. Not production ready. IMAP and POP3 support has only been tested against in-process fake servers, never against a real mail server: do not use it with mailboxes you care about.**

| Area | State |
| --- | --- |
| Phase 0: research and architecture (PopMan analysis, parity matrix, provider and auth research, threat model, dependency assessment) | Done (see [docs](#documentation-map)) |
| Phase 1: .NET solution, Avalonia shell, MVVM, DI, settings, SQLite cache, localization (English, Czech), logging, credential-store interfaces, mock provider, unit tests | Done (accepted 2026-12-10). The macOS/Linux credential stores and some main-window items remain partial; see [docs/implementation-status.md](docs/implementation-status.md) |
| Phase 2: IMAP and POP3 providers (MailKit), account wizard with presets and autoconfiguration, connection test, capability-driven commands | Done (implemented, not yet committed): tested against fake servers only; **not validated against real servers** |
| Microsoft Graph and Gmail API providers | Not started (Phases 3 and 4). |
| OAuth sign-in (Microsoft, Google) for IMAP/POP3 | Implemented and wired into the wizard, the Accounts window and Settings; tested with fakes only, **never against a real Microsoft or Google account**. Needs an app registration (client ID), see below. |
| PopMan and Thunderbird settings import | Implemented (File > Import); tested with synthetic files only ([docs/migration/popman.md](docs/migration/popman.md), [docs/migration/thunderbird.md](docs/migration/thunderbird.md)) |
| System tray and notifications | Partial: tray icon with menu, close/minimize to tray and start minimized; in-app notifications (no OS toasts, no sound playback) |
| Rules | Implemented (not yet committed): rules run after every synchronization and before notifications; Rules window (Tools > Rules, Ctrl+R) with editor, dry-run test, history, JSON import/export and PopMan rule paste; rule colours and categories in the message list and preview. Tested with the mock provider and fakes only; server actions **never run against a real server** |
| Auto-start | Not started (contract exists) |
| Installer, portable ZIP, code signing, auto-update | Not started |
| Linux and macOS | **Not supported.** They compile because the code is cross-platform, but they have not been run or tested. |

[docs/implementation-status.md](docs/implementation-status.md) has the detailed, current status. [docs/backlog.md](docs/backlog.md) has the prioritized plan.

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
- Use the tray icon and in-app notifications.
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
- OS (toast) notifications and auto-start. The tray icon and in-app notifications work.
- Rule sounds: the "Play sound" action is stored and selects the notification sound, but no sound is played until native notifications exist.
- Rule server actions (flag, mark as read, move) have only been exercised against the mock provider.
- Installers and packages.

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
- No OAuth registrations, mail accounts or network access to mail servers are needed for Phase 1.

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

If a file named `portable.flag` is next to the application executable, the app keeps its configuration, cache and logs in the application folder instead of the per-user profile. Portable mode does **not** make stored credentials portable or more secure. Secrets still need an OS vault or, later, an explicitly unlocked encrypted vault. See [docs/security/credential-storage.md](docs/security/credential-storage.md).

## Repository layout

```text
MailMonitor.slnx            Solution (SDK-style .slnx)
global.json                 SDK pin and test runner selection
Directory.Build.props       Shared build settings (net10.0, nullable, warnings as errors, NuGet audit)
Directory.Packages.props    Central package versions
src/
  MailMonitor.Core/            Domain model and contracts. No UI, database, network or platform dependencies.
  MailMonitor.Application/     Use cases and background orchestration (sync coordination, operations)
  MailMonitor.Security/        Secret storage, log redaction, safe text and link handling
  MailMonitor.Infrastructure/  Versioned JSON configuration, SQLite cache, logging, app paths
  MailMonitor.Providers.Mock/  Deterministic synthetic provider (no network)
  MailMonitor.Desktop/         Avalonia UI and composition root
tests/
  MailMonitor.Core.Tests/            Core, Application and mock-provider tests
  MailMonitor.Infrastructure.Tests/  Configuration, SQLite and logging tests
  MailMonitor.Security.Tests/        Secret store, redaction and safe-content tests
  MailMonitor.Desktop.Tests/         View-model and headless UI tests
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
| Version history | [CHANGELOG.md](CHANGELOG.md) |

## Version control

The project is a Git repository (Phase 1 is committed; Phase 2 and the integration work are not committed yet). Commit work in reviewable increments. The [`.gitignore`](.gitignore) already excludes build output, local OAuth configuration, databases, logs and `PopMan.ini` files. Never commit real PopMan configurations, account data, tokens or OAuth client secrets.

## License

**The final license has not been chosen.** It needs the project owner's explicit approval. Until then, no license is granted, and the code must not be redistributed.

Facts relevant to that decision:

- MailMonitor is an **independent, clean-room implementation**. It contains no PopMan source code, resources, help text, translations, icons or other assets. See [docs/research/popman-analysis.md](docs/research/popman-analysis.md) §7.
- PopMan is licensed under the GNU GPL version 2 or (at your option) any later version. Because no PopMan code is used, PopMan's license does not constrain MailMonitor's license choice. Reading PopMan configuration files for import relies only on interoperability facts. A legal review is still recommended before release.
- PopMan's name, logos and icons are not used as branding. Its OAuth client registrations are never reused.
- Third-party dependencies and their licenses are listed in [docs/architecture/dependencies.md](docs/architecture/dependencies.md).

## Acknowledgement

MailMonitor is inspired by **PopMan** by Christian Hübner ([ch-software.de/popman](https://www.ch-software.de/popman/)), a long-standing, practical mail monitor for Windows. MailMonitor is an independent project. It is not affiliated with, endorsed by or supported by Christian Hübner or PopMan.
