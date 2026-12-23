# Architecture overview

Status: Phase 1 (application foundation), 2026-12-09. This document describes the intended architecture and marks
what already exists. When this document and the code disagree, the code in `src/MailMonitor.Core` (contracts) is
authoritative and this document must be corrected.

## 1. Purpose

MailMonitor (provisional name) is a lightweight, secure, cross-platform desktop application that **monitors, inspects,
filters and manages incoming e-mail directly on mail servers** without downloading whole mailboxes. It is a modern
replacement for PopMan: always running in the background, tray icon, notifications, a compact message table, local
rules, and safe plain-text preview. Windows is the primary platform; Linux and macOS are secondary.

## 2. Non-goals

- Not a full e-mail client: no composing or sending, no SMTP, no calendar/contacts/files.
- No cloud backend, mailbox synchronization service, mandatory account, analytics, advertising or AI processing.
- No webhooks or Pub/Sub; monitoring is local polling with incremental sync (plus IMAP IDLE).
- No HTML rendering, remote content, script execution or attachment execution in v1.
- No plaintext mail protocols ([ADR 0016](../adr/0016-no-plaintext-protocols.md)).
- No reuse of PopMan code or of third-party OAuth registrations ([ADR 0012](../adr/0012-popman-migration-policy.md),
  [ADR 0006](../adr/0006-authentication-architecture.md)).

## 3. Layered structure

```mermaid
flowchart TB
    subgraph Desktop["MailMonitor.Desktop (Avalonia, composition root)"]
        Views["Views / XAML"] --> VMs["View models (CommunityToolkit.Mvvm)"]
        Host["Generic host + DI registration"]
    end

    subgraph Application["MailMonitor.Application"]
        AccountSvc["AccountService"]
        SyncCoord["SyncCoordinator (hosted service)"]
        OpSvc["MessageOperationService"]
        ProvReg["MailProviderRegistry"]
        Notify["Notification coordination"]
    end

    subgraph Core["MailMonitor.Core (contracts + domain model)"]
        Contracts["IMailProvider, IMailProviderFactory, IMailboxCache,<br/>IConfigurationStore, ISecretStore, IAccessTokenProvider,<br/>IOAuthProviderRegistry, platform interfaces, rules model"]
    end

    subgraph Libraries["Implementations"]
        Infra["MailMonitor.Infrastructure<br/>(JSON config, SQLite cache, logging, OAuth registry loading, paths)"]
        Sec["MailMonitor.Security<br/>(secret store, redaction, token audience guard, safe text/links)"]
        Mock["MailMonitor.Providers.Mock"]
        MailKitP["MailMonitor.Providers.MailKit (planned)"]
        MsP["MailMonitor.Providers.Microsoft (planned)"]
        GoP["MailMonitor.Providers.Google (planned)"]
        Auth["MailMonitor.Authentication (planned)"]
        Plat["Platform-specific projects (planned)"]
    end

    VMs --> Application
    Host --> Application
    Host --> Libraries
    Application --> Core
    Infra --> Core
    Infra --> Sec
    Sec --> Core
    Mock --> Core
    MailKitP --> Core
    MsP --> Core
    GoP --> Core
    Auth --> Core
    Plat --> Core
```

Arrows mean "references". Only Desktop references everything; nothing references Desktop.

## 4. Projects, responsibilities and dependency rules

| Project | Responsibility | Status |
| --- | --- | --- |
| `MailMonitor.Core` | Domain model and contracts. Namespaces: `Accounts`, `Messages`, `Providers`, `Authentication`, `Security`, `Rules`, `Configuration`, `Storage`, `Platform`. Also the rule evaluator (pure logic). | Contracts settled |
| `MailMonitor.Application` | Use cases and orchestration: `IAccountService`, `ISyncCoordinator`, `IMessageOperationService`, `IMailProviderRegistry` (contracts in `Application/Abstractions`). | In progress |
| `MailMonitor.Security` | `ISecretStore` implementation, log redaction, token audience guard, link inspection, safe display text, attachment name sanitizing. | In progress |
| `MailMonitor.Infrastructure` | `IConfigurationStore` (`settings.json`), `IMailboxCache` (SQLite), logging setup, OAuth registry loading, `AppPaths`. | In progress |
| `MailMonitor.Providers.Mock` | Deterministic synthetic provider; no network. | In progress |
| `MailMonitor.Desktop` | Avalonia UI, view models, localization (English, Czech), composition root; executable `MailMonitor`. | In progress |
| `MailMonitor.Providers.MailKit` | IMAP + POP3 (Phase 2). | Planned |
| `MailMonitor.Providers.Microsoft` | Graph (Phase 3). | Planned |
| `MailMonitor.Providers.Google` | Gmail API (Phase 4). | Planned |
| `MailMonitor.Authentication` | MSAL and native-app PKCE token providers (Phases 3–4). | Planned |
| `MailMonitor.Migration.PopMan` | PopMan import (Phase 5). | Planned |

Dependency rules ([ADR 0002](../adr/0002-modular-monolith-and-project-layout.md)):

1. Core depends on nothing but `Microsoft.Extensions.Logging.Abstractions`; no UI, database, network or OS-specific code.
2. Application depends on Core only and performs no direct I/O.
3. Providers depend on Core only (never on Application, Infrastructure, Desktop or each other).
4. Security depends on Core; Infrastructure depends on Core and Security.
5. Desktop is the only composition root. All services are created through DI; there is no static mutable state.
6. All time-dependent code uses an injected `TimeProvider`; all async APIs take a `CancellationToken`; library code uses
   `ConfigureAwait(false)`.

## 5. Runtime view

```mermaid
sequenceDiagram
    participant Timer as SyncCoordinator (hosted, per-account workers)
    participant Reg as MailProviderRegistry
    participant Prov as IMailProvider (one per account)
    participant Tok as IAccessTokenProvider
    participant Cache as IMailboxCache (SQLite)
    participant Notif as Notification coordination
    participant UI as Desktop UI

    Timer->>Reg: AcquireProvider(account)
    Reg-->>Timer: lease on the provider (created on first use; disposed with the lease at cycle end)
    Timer->>Cache: GetCursorAsync(account, scope)
    Timer->>Prov: SynchronizeAsync(SyncRequest{FolderId, Cursor})
    Prov->>Tok: GetTokenSilentAsync(account) (OAuth accounts only)
    Prov-->>Timer: SyncResult (kind, upserts, removed, next cursor)
    Timer->>Cache: ApplySyncResultAsync (one transaction)
    Cache-->>Timer: SyncApplyResult (newly discovered keys)
    Timer-->>Notif: SyncCompleted event (background thread)
    Notif->>Cache: MarkNotifiedAsync(keys) (persistent dedupe)
    Notif->>UI: New-mail popup via INotificationService
    Timer-->>UI: StatusChanged event → marshal to UI thread
```

Components:

- **Host.** The Desktop project builds a `Microsoft.Extensions.Hosting` generic host. Configuration is loaded through
  `IConfigurationStore` before the UI is shown; a newer-schema configuration stops the app with an explanation
  ([configuration.md §5](configuration.md#5-schema-versioning-and-migration)).
- **SyncCoordinator** (`ISyncCoordinator`, a `BackgroundService`). One independent worker per enabled account;
  bounded global concurrency (`GeneralSettings.MaxConcurrentSyncs`, default 4); never two overlapping cycles for one
  account; per-account poll interval (minimum `AccountSettings.MinimumPollInterval`, 1 minute); exponential backoff with
  full jitter for transient failures (base 30 s, cap 30 min) and `Retry-After` honoured; non-retryable categories
  (authentication, policy, TLS, configuration, credential store) wait at least 30 minutes or until the user acts;
  pause/resume; manual refresh (`RefreshAsync`). Per scope it loops `SynchronizeAsync` → `ApplySyncResultAsync`
  while `HasMore`, recovers once from `CursorInvalid` with a full resync, and caps pages per cycle. Status is persisted
  as `AccountRuntimeStatus` in the cache.
- **MailProviderRegistry** (`IMailProviderRegistry`). Owns exactly one live `IMailProvider` per account, created by the
  first `IMailProviderFactory` that supports the protocol and handed out as a `MailProviderLease`. A released or
  replaced instance is disposed only after its last lease is disposed
  ([provider-contract.md §1](provider-contract.md#1-lifecycle-and-threading)).
- **Mailbox cache** (`IMailboxCache`). Metadata, local annotations, cursors, notification ledger, operation states,
  runtime status ([configuration.md §8](configuration.md#8-cache-database)).
- **Notification coordination** (Application, Phase 6). Subscribes to `SyncCompleted`; ignores initial syncs unless
  `GeneralSettings.NotifyOnInitialSync`; applies rules (suppression), per-account settings, do-not-disturb and
  aggregation; calls `MarkNotifiedAsync` so a message is announced at most once even across restarts; passes content
  without subject/sender when `HideNotificationDetails` is on.
- **Message operations** (`IMessageOperationService`). Rejects writes for read-only accounts, missing capabilities
  and keys of other accounts before contacting the server; records pending/confirmed/failed/ambiguous states in the
  cache; never removes a message whose remote operation did not succeed.
- **UI.** Avalonia windows and view models read from the cache (`QueryAsync` with `MessageQuery`; filtering, and sorting
  for the columns that have a `MessageSortField`, in SQLite; other columns sort the loaded rows, see ADR 0009) and react to coordinator events.

## 6. Threading model

- The UI thread only renders and handles input. Network, file system and database work runs on the thread pool through
  async APIs; view models await services and marshal results back with `Dispatcher.UIThread`.
- Events from Application services (`AccountsChanged`, `SyncCompleted`, `StatusChanged`) are raised **on background
  threads**. Subscribers must marshal to the UI thread themselves. Handlers are invoked defensively: an exception in
  one handler is logged and does not break the coordinator.
- Providers serialize use of their protocol connections internally (MailKit clients are not thread-safe); callers may
  call provider members concurrently. One provider instance per account.
- The coordinator guarantees at most one cycle per account at a time and at most `MaxConcurrentSyncs` cycles overall.
- Token refreshes are serialized per account by the token provider (single flight).
- Interactive authentication is started only from a user action on the UI thread (WAM needs the parent window handle);
  background code never opens sign-in UI.
- No code blocks on async (`.Result`, `.Wait()`), and no synchronous I/O runs on the UI thread.

## 7. Error handling

| Layer | Mechanism |
| --- | --- |
| Providers | Throw `MailProviderException` with a sanitized `ProviderErrorCategory`; `IsTransient` only for `Network` and `Throttled`; `RetryAfter` carried through. Per-message write outcomes are reported in `MessageOperationResult`, not thrown. |
| Authentication | `TokenAcquisitionException` with `TokenFailureKind`; maps to `AuthenticationStatus.InteractionRequired`, `BlockedByPolicy`, etc. Background sync stops for that account and the UI offers "Sign in again". |
| Secret store | `SecretStoreException`; maps to `CredentialStoreUnavailable`. Never falls back to plaintext. |
| Configuration | `UnsupportedConfigurationVersionException` for newer files (no writes afterwards); corrupt files are quarantined and the backup is used. |
| Coordinator | Classifies failures, persists `AccountRuntimeStatus.LastError` (sanitized, length-limited), schedules backoff; one account's failure never affects other accounts. |
| UI | Shows a localized message per `ProviderErrorCategory` (parsed from the stored `LastError` by `SyncCoordinator.TryParseLastError`); the sanitized detail appears only as secondary text in Diagnostics. Category-specific actions (sign in, enable IMAP, check certificate, ...) are planned with the real providers. Never shows stack traces or server text containing secrets. |

Exception messages and log entries never contain passwords, tokens, authorization headers or message content
([ADR 0011](../adr/0011-logging-and-redaction.md)).

## 8. Cross-platform isolation

| Concern | Interface (Core) | Windows | Linux | macOS |
| --- | --- | --- | --- | --- |
| Secret storage | `ISecretStore` | DPAPI-protected files via MSAL.Extensions `Storage` | libsecret (Secret Service) via `Storage` | Keychain via `Storage` |
| Notifications | `INotificationService` | own popup window ([ADR 0014](../adr/0014-windows-notifications.md)) | D-Bus `org.freedesktop.Notifications` (Phase 8) | native (Phase 8) |
| Autostart | `IAutoStartService` | per-user Run entry (no admin) | XDG autostart | Login item |
| Opening links/files | `IExternalLauncher` | shell | `xdg-open` | `open` |
| Platform info / tray | `IPlatformInfo` (`SupportsTrayIcon`) | Avalonia `TrayIcon` | needs a StatusNotifierItem host | Avalonia `TrayIcon` |
| Authentication broker | inside `IAccessTokenProvider` | WAM | system browser (broker off in v1) | system browser (broker off in v1) |
| Paths | `AppPaths` (Infrastructure) | `%APPDATA%`, `%LOCALAPPDATA%` | XDG base directories | `~/Library` |
| Single instance | Desktop (BCL named mutex + named pipe) | `Local\` mutex | Unix domain socket | Unix domain socket |

The table is the target design. In Phase 1 only the paths and the secret-store design are in implementation; the
other platform integrations arrive in Phases 6 and 8. Where a capability is missing, the implementation reports
`IsSupported = false` and the UI degrades with an explanation. A platform is "supported" only after native testing on it (spec §18).

## 9. Where to find what

| Topic | Document |
| --- | --- |
| Decisions | [ADR index](../adr/README.md) |
| Installer, releases, code signing | [releasing.md](../deployment/releasing.md), [code-signing-policy.md](../code-signing-policy.md) |
| Dependencies, versions, licenses | [dependencies.md](dependencies.md) |
| Provider contract semantics | [provider-contract.md](provider-contract.md) |
| Configuration and cache | [configuration.md](configuration.md) |
| Authentication | [authentication/overview.md](../authentication/overview.md), [microsoft.md](../authentication/microsoft.md), [google.md](../authentication/google.md) |
| Capabilities per provider | [providers/capabilities.md](../providers/capabilities.md) |
| Protocol research | [imap-pop3.md](../providers/imap-pop3.md), [microsoft-graph.md](../providers/microsoft-graph.md), [gmail.md](../providers/gmail.md), [presets.md](../providers/presets.md), [autoconfig.md](../providers/autoconfig.md) |
| Security | [threat-model.md](../security/threat-model.md), [credential-storage.md](../security/credential-storage.md), [oauth-security-checklist.md](../security/oauth-security-checklist.md), [oauth-scope-inventory.md](../security/oauth-scope-inventory.md) |
| PopMan | [popman-analysis.md](../research/popman-analysis.md), [feature-parity-matrix.md](../research/feature-parity-matrix.md), [migration/popman.md](../migration/popman.md), [compatibility-matrix.md](../migration/compatibility-matrix.md) |
| Code: contracts | `src/MailMonitor.Core/**`, `src/MailMonitor.Application/Abstractions/**` |
