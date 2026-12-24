# AGENTS.md: repository instructions for coding agents and contributors

These rules apply to every change in this repository, whether made by a person or by a coding agent. A nested `AGENTS.md` in a subdirectory may add rules for that subtree. Where a nested file conflicts with this one, the nested file wins for its subtree. [CLAUDE.md](CLAUDE.md) only adds tool-specific hints and must never contradict this file.

The product specification is [Instructions.MD](Instructions.MD). Phase 0 research under [docs/](docs/) is authoritative for package versions, API facts, host names and OAuth scope strings. Do not assume an API, package, option or provider capability exists: verify it in the source, the installed package, or current official documentation first.

## 1. Before you change anything

1. Read the parts of `Instructions.MD` and `docs/` that cover your change.
2. Read [docs/implementation-status.md](docs/implementation-status.md) and [docs/backlog.md](docs/backlog.md) to see what exists and what is planned.
3. Read the existing code and contracts you will touch. Reuse existing helpers instead of adding duplicates.
4. Preserve unrelated work. Other people or agents may be editing other projects at the same time. Never revert, reformat or overwrite files outside your task.

## 2. Architecture rules

The solution is a modular monolith (`MailMonitor.slnx`). Dependency direction is strictly inward:

```text
Desktop (composition root, Avalonia UI)
  -> Application, Infrastructure, Security, Providers.*
Application        -> Core
Infrastructure     -> Core, Security
Security           -> Core
Providers.*        -> Core
Core               -> (only Microsoft.Extensions.*.Abstractions)
```

- **Core** holds the domain model and contracts. It must not depend on UI, database, network, file-system or platform-specific code (spec §5). Only `*.Abstractions` packages are allowed there.
- **Application** holds use cases and orchestration (sync coordination, operations). It depends on Core contracts only. No Avalonia, SQLite, HTTP or OS APIs.
- **Infrastructure** implements persistence (versioned JSON configuration, SQLite cache), logging and app paths.
- **Security** implements secret storage, log redaction, safe text extraction and safe link handling.
- **Providers.\*** implement `IMailProvider` / `IMailProviderFactory`. Each provider is independently testable.
- **Desktop** is the only place that wires everything together (DI) and the only project that references Avalonia.
- Platform-specific code (credential vaults, tray, notifications, auto-start, single instance, brokers, updates) sits behind interfaces in Core (`Platform/`, `Security/`). Where a platform feature is missing, degrade gracefully and tell the user.
- No circular references, no static mutable global state, no service locator. Use constructor injection.
- Prefer a simple design. Add a project only when it clearly separates responsibilities.

## 3. Contracts and where they live

These contracts are shared by several projects. Treat them as stable. Changing one needs a reason, an update of every implementation and test, and an ADR when the change is material.

| Area | Location |
| --- | --- |
| Accounts (`AccountId`, `AccountSettings`, `ServerEndpoint`, `TransportSecurity`, `AccessMode`, `AccountRuntimeStatus`) | `src/MailMonitor.Core/Accounts/` |
| Messages (`MessageKey`, `MessageSummary`, `MailFolder`) | `src/MailMonitor.Core/Messages/` |
| Providers (`IMailProvider`, `IMailProviderFactory`, `ProviderCapabilities`, `SyncRequest`/`SyncResult`/`SyncResultKind`, `MessageOperationRequest`/`Result`, `OperationState`, `MailProviderException`) | `src/MailMonitor.Core/Providers/` |
| Authentication (`OAuthProviderRegistration`, `OAuthResource`, `IOAuthProviderRegistry`, `AccessToken`, `IAccessTokenProvider`) | `src/MailMonitor.Core/Authentication/` |
| Secrets (`SecretReference`, `ISecretStore`) | `src/MailMonitor.Core/Security/` |
| Rules (`MailRule` and related types) | `src/MailMonitor.Core/Rules/` |
| Configuration (`AppConfiguration`, `IConfigurationStore`, `UnsupportedConfigurationVersionException`) | `src/MailMonitor.Core/Configuration/` |
| Storage (`IMailboxCache`, `MessageQuery`, `CachedMessage`, `LocalMessageState`) | `src/MailMonitor.Core/Storage/` |
| Platform (`INotificationService`, `IAutoStartService`, `IExternalLauncher`, `IPlatformInfo`) | `src/MailMonitor.Core/Platform/` |
| Application services (`IAccountService`, `ISyncCoordinator`, `IMessageOperationService`, `IMailProviderRegistry`) | `src/MailMonitor.Application/Abstractions/` |

Semantics that implementations must honour (read the XML docs in the contract files):

- A message is identified by `MessageKey` (account ID plus provider-unique ID). Never identify a message by its RFC `Message-ID` header alone, and never by an IMAP or POP3 sequence number.
- Nullable state on `MessageSummary` means "unknown". Do not invent a value.
- `SyncResultKind.Partial` never implies deletion. Only `CompleteSnapshot` or explicit removals remove cached messages. `CursorInvalid` triggers a controlled full resynchronization.
- A cursor advances only in the same transaction that applied its changes.
- `OperationState.Confirmed` only after server confirmation. Use `Ambiguous` when the outcome is unknown, and never blindly retry a destructive operation with an unknown outcome.
- Operations never cross account boundaries. Read-only accounts reject every write locally (`Rejected`).
- Unsupported capabilities are hidden or disabled, never emulated in a misleading way.

## 4. Security rules (non-negotiable)

- **No secrets outside the secret store.** Passwords, app passwords, access and refresh tokens, authorization codes, PKCE verifiers and client secrets of confidential clients must never appear in configuration JSON, SQLite, INI files, logs, exception messages, crash reports, diagnostic exports, environment variables used as storage, source code, test fixtures or Git. Configuration holds only `SecretReference` values.
- **Fail closed.** If the OS vault is unavailable or locked, report it (`SecretStoreAvailability`, `AuthenticationStatus.CredentialStoreUnavailable`). Never fall back to plaintext or to an "unprotected file" option (for example MSAL's `WithUnprotectedFile`).
- **No plaintext transports.** `TransportSecurity` has no plaintext value, and none may be added. Require TLS 1.2 or later, validate certificates and host names, never disable validation globally, and never auto-accept self-signed or expired certificates. Send no credentials before TLS is established.
- **OAuth:** authorization code with PKCE S256 only, system browser or platform broker, loopback redirect bound to the loopback interface only, `state` (and `nonce` where applicable) validated, no implicit, password (ROPC) or out-of-band flows, no embedded web views. Never collect Microsoft or Google passwords. Never reuse another application's OAuth client registration (including PopMan's).
- **Token audience guard.** An `AccessToken` is bound to one `OAuthResource`. Attach it only to requests whose host is in that resource's `AllowedHosts`. Never follow redirects to foreign hosts with an `Authorization` header.
- **Least privilege.** Request only the scopes listed in [docs/authentication/](docs/authentication/) for the selected `AccessMode`. No send scopes. Do not request `https://mail.google.com/` in standard mode.
- **Untrusted input.** Treat email content, headers, attachment names, server and API responses, PopMan imports, rule imports, presets and autoconfiguration responses as hostile. Apply size, depth, count and time limits, use regex timeouts, and validate file names against path traversal.
- **Safe preview.** Plain text by default; HTML only through the sanitizer and the isolated view of ADR 0017. No script execution, no remote fonts or styles, no automatic navigation. Remote images only when the user allowed them, through the downloader of ADR 0018. Show the real link target and allow only `http`/`https` after an explicit user action.
- **Logging.** Use `ILogger` with structured templates. Never log the items above, full email bodies, attachment contents, sensitive URL parameters, or real email addresses unless an explicit diagnostic option allows it. Redact at the source. `AccessToken.ToString()` is redacted; do not work around it.
- **Destructive mail operations.** Move to Trash by default. Permanent deletion is never a default. Never expunge messages you did not select. POP3 deletion is reported as confirmed only after a successful `QUIT`.
- Do not implement custom cryptography, OAuth, MIME or mail protocol code where an established library exists.

When a change touches authentication, secrets, transport, parsing of untrusted input or destructive operations, review it against [docs/security/threat-model.md](docs/security/threat-model.md) and [docs/security/oauth-security-checklist.md](docs/security/oauth-security-checklist.md), and update them if the threat picture changes.

## 5. Coding conventions

- C# `latest`, nullable reference types enabled, file-scoped namespaces, implicit usings (see [.editorconfig](.editorconfig) and [Directory.Build.props](Directory.Build.props)).
- **Zero warnings.** `TreatWarningsAsErrors=true` and `AnalysisLevel=latest-recommended`. Fix analyzer findings properly. Suppress only with a narrowly scoped `[SuppressMessage]` or `#pragma` and a comment that justifies it.
- **Async everywhere for I/O.** Every async API takes a `CancellationToken`. Use `ConfigureAwait(false)` in library projects (everything except `MailMonitor.Desktop` UI code). Never block on async code (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`). Never do network, file or database work on the UI thread.
- **Time:** inject `TimeProvider` for current time, timers and delays, so tests can use `FakeTimeProvider`. Do not call `DateTime.Now`, `DateTimeOffset.UtcNow` or `Task.Delay` without a `TimeProvider` in product code. Store timestamps in UTC and convert to local time only for display.
- **Network and long-running work** must support cancellation, timeouts and bounded retries with exponential backoff and jitter. Honour `Retry-After`. Never retry without a limit.
- **SQL:** parameterized statements only. Never build SQL from user, server or import data. Schema changes are versioned and migrated in transactions, with tests.
- **Configuration:** versioned JSON via `System.Text.Json`. JSON files never contain comments. Do not silently reset configuration. Refuse to overwrite configuration written by a newer schema version.
- **User-facing strings** go into localization resources (English and Czech), not into logic.
- **Product name:** use the `ProductName` MSBuild property or the value derived from it. Do not hard-code "MailMonitor" in new user-facing text, paths or identifiers.
- **Errors:** explicit error handling. Do not swallow exceptions; if one is intentionally ignored, log it at a suitable level with a reason. Keep exception messages free of secrets and message content.
- Full implementations only. No placeholder methods or `TODO` stubs for features reported as complete.
- Readable names. Comment only non-obvious decisions. Do not delete existing comments that are still accurate.

### Packages

- Package versions are managed centrally in [Directory.Packages.props](Directory.Packages.props). A project's `PackageReference` has no `Version` attribute.
- Do not add a package, or change a version, without updating [docs/architecture/dependencies.md](docs/architecture/dependencies.md) (version, license, advisories, reason). Write an ADR when the choice is material (new runtime dependency, new native component, security-relevant library, license impact).
- Use stable releases only. No previews, betas or release candidates without explicit approval.
- `NuGetAudit` runs on restore. A reported vulnerability is a build problem to resolve, not to suppress.

## 6. Testing requirements

- Test framework: xUnit v3 (`xunit.v3`) as self-hosted test executables on Microsoft.Testing.Platform, with NSubstitute and `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`). Headless UI tests use `Avalonia.Headless.XUnit`.
- Every behaviour change needs tests that cover the failure paths too: invalid input, cancellation, timeouts, unavailable secret store, provider errors, ambiguous outcomes, read-only rejection, cross-account isolation.
- Security-relevant code needs negative tests: secrets absent from logs, config and SQLite; TLS and downgrade rejection; malicious input; regex timeouts.
- Tests must be deterministic. Use `FakeTimeProvider`, no real network, no real mail accounts, no sleeping.
- Fixtures are synthetic only. Use reserved domains (`example.com`, `example.net`, `example.org`, `.invalid`). Never commit real PopMan configurations, real addresses, passwords or tokens.
- Real-provider tests, when they exist, use dedicated test accounts and never run destructive operations unattended against production mailboxes.
- All tests must pass before a change is considered done.

## 7. Build and test commands

Use the .NET SDK selected by [global.json](global.json) (10.0.405, `rollForward: latestFeature`). On machines with a localized OS, set `DOTNET_CLI_UI_LANGUAGE=en` to get English tool output.

```shell
dotnet restore MailMonitor.slnx
dotnet build MailMonitor.slnx
dotnet test --solution MailMonitor.slnx
dotnet test --project tests/MailMonitor.Core.Tests
dotnet run --project src/MailMonitor.Desktop
```

When several agents work in the same tree at the same time, give each its own output folder so builds do not collide: add `--artifacts-path <private-directory>` to `build`, `test` and `run`. Do not run `dotnet clean` on a shared tree and do not delete another project's `bin/` or `obj/`. A compile error in a file you do not own is probably someone else's work in progress: leave it alone and retry later.

Before you report a change as done, also check `dotnet build` output for zero warnings.

## 8. Documentation requirements

- Keep documentation in step with the code. When a feature changes state, update [docs/implementation-status.md](docs/implementation-status.md) (implemented, partially implemented, tested, not yet tested, blocked, deferred, not supported) and [docs/backlog.md](docs/backlog.md).
- Record architectural and dependency decisions as ADRs in `docs/adr/`, numbered `NNNN-short-title.md`, with context, decision, alternatives and consequences. Open decisions are listed in [docs/backlog.md](docs/backlog.md).
- Add user-visible changes to [CHANGELOG.md](CHANGELOG.md) under `[Unreleased]`.
- Mark facts you could not verify as **UNVERIFIED**. Do not claim a platform, provider or performance target works unless it was actually tested or measured, and say how.
- Never put secrets, real account data or PopMan credential algorithms in documentation.

## 9. Git and destructive actions

- Do not commit, amend, rebase, reset, clean, push, force-push, create branches, tag, or open, merge or comment on pull requests or issues unless the user explicitly asks for that action.
- Read-only inspection (`git status`, `git diff`, `git log`) is always fine.
- Never discard or overwrite changes you did not make.
- Never commit real PopMan configuration files (`PopMan.ini`, `Rules.txt`, black/white lists), real account data, mail content, tokens, passwords or OAuth client secrets. Local OAuth developer configuration (`*.local.json`, user-secrets) stays out of the repository.
- Do not run commands that affect remote systems, real mailboxes, published packages or releases without explicit authorization.

## 10. Definition of done

A single change is done when it builds with zero warnings, all tests pass, new behaviour has tests (including failure paths), the security rules above are respected, and the status, backlog and changelog documents are updated.

The **initial production release** is done only when all of these hold (spec §23):

- The application builds successfully and runs on supported Windows systems.
- Multiple POP3 and IMAP accounts can be configured.
- Microsoft accounts and Gmail accounts can authenticate with modern OAuth.
- Background monitoring operates reliably.
- Message metadata is retrieved without unnecessary full downloads.
- Safe plain-text preview works.
- Server-side deletion behaves correctly.
- Read-only accounts cannot perform destructive operations.
- System tray functionality works.
- New-message notifications are not duplicated.
- Basic rules work safely.
- Verified PopMan configurations can be imported without passwords.
- Credentials are stored securely.
- No secrets appear in standard configuration files or logs.
- Configuration survives application upgrades.
- Automated tests pass, and security-critical failure scenarios have been tested.
- Installation and portable distribution are available.
- Provider registration prerequisites and known limitations are documented.

Cross-platform release claims additionally need native execution and testing on each advertised operating system.
