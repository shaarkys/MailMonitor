# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project intends to use [Semantic Versioning](https://semver.org/spec/v2.0.0.html) once it has releases. No version has been released yet.

## [Unreleased]

### Added

#### Phase 0: research and architecture

- PopMan functional analysis, licensing assessment and research limitations ([docs/research/popman-analysis.md](docs/research/popman-analysis.md)).
- Feature parity matrix, PopMan 1.3.18 to MailMonitor ([docs/research/feature-parity-matrix.md](docs/research/feature-parity-matrix.md)).
- PopMan migration design and compatibility matrix ([docs/migration/](docs/migration/)).
- Provider research: IMAP/POP3 with MailKit, Microsoft Graph, Gmail, provider presets and account autoconfiguration ([docs/providers/](docs/providers/)).
- Authentication design for Microsoft (MSAL.NET, WAM, Entra registration) and Google (desktop OAuth, verification requirements) ([docs/authentication/](docs/authentication/)).
- Threat model, OAuth and transport security checklist, and credential storage design ([docs/security/](docs/security/)).
- Technology and dependency assessment with versions, licenses, advisories and open decisions ([docs/architecture/dependencies.md](docs/architecture/dependencies.md)).

#### Phase 1: application foundation (in progress)

- .NET 10 solution `MailMonitor.slnx` with `global.json` (SDK 10.0.405), shared build settings (nullable, warnings as errors, NuGet audit) and central package management.
- Configurable product name through the MSBuild property `ProductName` (default `MailMonitor`).
- Core domain model and contracts: accounts, messages, providers and capabilities, synchronization, message operations, OAuth registry and access tokens, secret store, rules, configuration and the local cache.
- Application service contracts: account service, sync coordinator, message operation service and provider registry.
- Projects for security services, infrastructure (configuration, SQLite cache, logging), a synthetic mock provider and the Avalonia desktop shell, with matching xUnit v3 test projects.
- Versioned JSON configuration store with atomic writes, backup restore and a shared write gate.
- SQLite metadata cache with migrations, notification ledger, retention cleanup and cache-backed sorting.
- Serilog file logging with redaction of credentials, cookies, session parameters and e-mail addresses (including internationalized addresses).
- Windows DPAPI secret store (macOS and Linux back ends untested); portable mode with owner-only directories.
- Synthetic mock mail provider with simulated failures.
- Application services: account service with localized validation and cleanup codes, provider registry, sync coordinator (backoff, clamped Retry-After, persisted backoff, per-scope initial-sync tracking), message operation service with truthful Failed/Ambiguous outcomes, notification coordinator.
- Avalonia desktop app: main window (navigation, message grid, preview, search, column chooser, layout persistence), accounts, settings and diagnostics windows, tray icon, in-app notifications, English and Czech localization, light/dark/system themes.
- [docs/implementation-status.md](docs/implementation-status.md) with the verified Phase 1 status.
- Repository documentation: README, AGENTS.md, CLAUDE.md, SECURITY.md, CONTRIBUTING.md, this changelog, backlog, privacy, data retention, development guide and deployment notes for Windows, Linux and macOS.

### Security

- Transport security has no plaintext option: IMAP and POP3 accounts can only use implicit TLS or mandatory STARTTLS.
- Portable mode fails closed: if its data folder cannot be restricted to the current user (for example on a FAT32 or exFAT USB drive), the application shows a localized error and does not start.
- Log redaction covers quoted cookie values, several cookies on one line, JSON cookie properties, and camelCase secret names (`accessToken`, `refreshToken`, `idToken`, `clientSecret`, `sessionId`, `apiKey`, `codeVerifier`) in `key=value`, `key: value` and JSON form.
- Avalonia diagnostics go to the redacting log file instead of the unredacted `Trace`/`OutputDebugString` channel.

### Fixed

- Overlapping account reloads in the main window could insert duplicate account nodes and then fail on every later reload; reloads are now serialized and coalesced.
- Disabling and re-enabling an account no longer discards the backoff, `Retry-After` or non-retryable delay of its last failure.
- A mail provider instance is no longer disposed while a sync cycle, operation, preview or capability check still uses it (provider leases).
- Configuration stores only opaque secret references; secret storage is designed to fail closed instead of falling back to plaintext.
