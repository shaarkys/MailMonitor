# ADR 0002: Modular monolith and project layout

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §3 (platform isolation), §5 (architecture and suggested structure), §20
- **Related decisions:** [ADR 0001](0001-technology-stack.md), [ADR 0003](0003-provider-contract-and-message-identity.md)

## Context

The specification asks for a modular monolith with clear separation of responsibilities, no microservices or external
databases, a Core project without UI/database/network/platform dependencies, and platform-specific code behind
interfaces. Its suggested project list (§5) is explicitly "a proposed structure, not an instruction to create
unnecessary projects"; consolidation is allowed where it reduces complexity.

IMAP and POP3 are both implemented with MailKit, share connection, TLS, SASL and error-classification code, and are
always shipped together. Platform integrations (tray, notifications, autostart, secret storage) are small and only
some of them need platform-specific packages.

## Decision

One process, one solution (`MailMonitor.slnx`), several class-library projects with a strict, acyclic dependency
direction. Current projects (Phase 1):

| Project | Responsibility | May reference |
|---|---|---|
| `MailMonitor.Core` | Domain model and contracts: accounts, messages, `IMailProvider`, sync/operation contracts, OAuth registry model, `ISecretStore`, rules model, configuration model, cache contract, platform service interfaces. | `Microsoft.Extensions.Logging.Abstractions` only |
| `MailMonitor.Application` | Use cases and background orchestration (account service, sync coordinator, message operation service, provider registry, notification coordination, rule execution). | Core; `Microsoft.Extensions.*.Abstractions`, Options |
| `MailMonitor.Security` | Secret storage (`ISecretStore` implementation), log redaction, safe link handling, safe text extraction from untrusted mail. | Core; MSAL.Extensions (storage only), MimeKit.Core |
| `MailMonitor.Infrastructure` | Versioned JSON configuration store, SQLite mailbox cache, logging setup (Serilog), OAuth registry loading, application paths. | Core, Security; Microsoft.Data.Sqlite, Serilog |
| `MailMonitor.Providers.Mock` | Deterministic synthetic provider for development, demos and tests. No network. | Core |
| `MailMonitor.Desktop` | Avalonia shell, view models, views, localization resources and the **composition root** (generic host, DI registration). Produces the `MailMonitor` executable. | All of the above |

Planned projects (created when their phase starts, not before):

| Project | Phase | Responsibility |
|---|---|---|
| `MailMonitor.Providers.MailKit` | 2 | IMAP **and** POP3 providers in one project (consolidates the spec's `Providers.Imap` and `Providers.Pop3`). |
| `MailMonitor.Authentication` | 3–4 | `IAccessTokenProvider` implementations: MSAL (Microsoft) and the native-app PKCE engine (Google, advanced providers), token-audience guard. |
| `MailMonitor.Providers.Microsoft` | 3 | Microsoft Graph provider (typed `HttpClient`). |
| `MailMonitor.Providers.Google` | 4 | Gmail API provider (typed `HttpClient`). |
| `MailMonitor.Migration.PopMan` | 5 | Read-only PopMan configuration import. |
| Platform-specific projects (for example `MailMonitor.Platform.Windows`) | 6–8 | Only where a platform-specific package or TFM is required (for example Windows notifications). Implementations of `INotificationService`, `IAutoStartService`, `IExternalLauncher`, `IPlatformInfo`. |

Test projects mirror the libraries: `MailMonitor.Core.Tests` (Core, Application, Providers.Mock),
`MailMonitor.Infrastructure.Tests`, `MailMonitor.Security.Tests`, `MailMonitor.Desktop.Tests` (headless UI).

Dependency rules (enforced by project references and code review):

1. Core references no other project and no UI, database, network or OS-specific package.
2. Application references Core only. It contains no I/O; it talks to the outside world exclusively through Core
   interfaces.
3. Providers reference Core (and later Authentication contracts in Core); they never reference Application,
   Infrastructure or Desktop, and never each other.
4. Only Desktop (the composition root) references every project. No library references Desktop.
5. Platform-specific code lives behind the Core interfaces in `MailMonitor.Core.Platform` and `ISecretStore`; a
   platform TFM such as `net10.0-windows…` may appear only in a platform-specific project.
6. No static mutable global state; all services are resolved through DI and use injected `TimeProvider` for time.

## Consequences

- Fewer projects than the suggested structure (`Providers.MailKit` instead of two, platform code split only where a
  platform package forces it), so builds and navigation stay simple.
- The dependency direction keeps Core and Application testable without UI, network or OS services.
- Infrastructure depends on Security because configuration and cache code use redaction and secret-store services;
  Security must therefore never depend on Infrastructure.
- Adding a provider means adding a project that implements `IMailProviderFactory`/`IMailProvider` and registering it in
  the composition root; no change to Application is needed (see
  [provider-contract.md](../architecture/provider-contract.md)).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| The full suggested list (separate `Providers.Imap`, `Providers.Pop3`, a single `Platform` project) | Duplicates MailKit plumbing; a single `Platform` project would have to multi-target or mix platform packages. |
| One big application project | Loses the enforced Core/Application isolation the specification requires. |
| Microservices, background Windows service, or broker | Explicitly discouraged by the specification; WAM also needs an interactive user session. |

## References

- [Architecture overview](../architecture/overview.md)
- [Provider contract](../architecture/provider-contract.md)
- Project files under `src/` and `tests/`
