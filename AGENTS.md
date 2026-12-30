# AGENTS.md: repository instructions for coding agents and contributors

These rules apply to every change in this repository, whether made by a person or by a coding agent. A nested `AGENTS.md` in a subdirectory may add rules for that subtree. Where a nested file conflicts with this one, the nested file wins for its subtree. [CLAUDE.md](CLAUDE.md) only adds tool-specific hints and must never contradict this file.

The product specification is [Instructions.MD](Instructions.MD). The research under [docs/](docs/) is authoritative for API facts, host names and OAuth scope strings; names of packages and types in it can refer to the earlier .NET version. Do not assume an API, package, option or provider capability exists: verify it in the source, the installed package, or current official documentation first.

## 1. Before you change anything

1. Read the parts of `Instructions.MD` and `docs/` that cover your change.
2. Read [docs/implementation-status.md](docs/implementation-status.md) and [docs/backlog.md](docs/backlog.md) to see what exists and what is planned.
3. Read the existing code and contracts you will touch. Reuse existing helpers instead of adding duplicates.
4. Preserve unrelated work. Other people or agents may be editing other projects at the same time. Never revert, reformat or overwrite files outside your task.

## 2. Architecture rules

The program is a Cargo workspace in `rust/` with one crate per layer. Dependencies point inward:

```text
desktop (composition, Slint windows)  -> all others
application                           -> core
infrastructure, providers, auth, setup, platform -> core, partly security
security                              -> core
core                                  -> nothing else in the workspace
```

- **core** holds the domain model, the settings model and the contracts (traits). No UI, database, network, file-system or platform-specific code.
- **application** holds use cases and orchestration (synchronization, operations, rules, notifications). No UI, SQLite, HTTP or OS APIs.
- **infrastructure** implements persistence (versioned JSON settings, SQLite cache), logging and paths. **security** implements secret storage, redaction, certificate checks, safe text extraction and safe links. **providers** implements IMAP, POP3 and the demo provider, **auth** the sign-ins, **setup** discovery and import, **platform** the tray, popup, autostart and single instance.
- **desktop** is the only crate that wires everything together (`composition.rs`, by hand, no container) and the only one that uses Slint.
- Where a platform feature is missing, degrade gracefully and tell the user.
- No mutable global state. Prefer a simple design; add a crate only when it clearly separates responsibilities.

More: [docs/architecture/overview.md](docs/architecture/overview.md) and the working rules in [rust/CONTRACT.md](rust/CONTRACT.md).

The earlier .NET version is on the branch `dotnet` as a backup. It is not built, and changes do not go there.

## 3. Contracts

The contracts are the traits and types in `rust/crates/core/src/`. Treat them as stable. Changing one needs a reason, an update of every implementation and test, and an ADR when the change is material.

Semantics that implementations must honour:

- A message is identified by `MessageKey` (account ID plus provider-unique ID). Never identify a message by its RFC `Message-ID` header alone, and never by an IMAP or POP3 sequence number.
- Optional state of a message means "unknown". Do not invent a value.
- A partial synchronization result never implies deletion. Only a complete snapshot or explicit removals remove cached messages. An invalid cursor triggers a controlled full resynchronization.
- A cursor advances only in the same transaction that applied its changes.
- An operation is `Confirmed` only after server confirmation. Use `Ambiguous` when the outcome is unknown, and never blindly retry a destructive operation with an unknown outcome.
- Operations never cross account boundaries. Read-only accounts reject every write locally.
- Unsupported capabilities are hidden or disabled, never emulated in a misleading way.
- File formats (settings, database, secrets, rule exports), the package id and the single-instance name are compatible with the versions already published. Existing user data must keep working.

## 4. Security rules (non-negotiable)

- **No secrets outside the secret store.** Passwords, app passwords, access and refresh tokens, authorization codes, PKCE verifiers and client secrets of confidential clients must never appear in configuration JSON, SQLite, INI files, logs, exception messages, crash reports, diagnostic exports, environment variables used as storage, source code, test fixtures or Git. Configuration holds only `SecretReference` values.
- **Fail closed.** If the OS vault is unavailable or locked, report it. Never fall back to plaintext or to an unprotected file.
- **No plaintext transports.** The transport setting has no plaintext value, and none may be added. Require TLS 1.2 or later, validate certificates and host names, never disable validation globally, and never auto-accept self-signed or expired certificates. Send no credentials before TLS is established.
- **OAuth:** authorization code with PKCE S256 only, system browser or platform broker, loopback redirect bound to the loopback interface only, `state` (and `nonce` where applicable) validated, no implicit, password (ROPC) or out-of-band flows, no embedded web views. Never collect Microsoft or Google passwords. Never reuse another application's OAuth client registration (including PopMan's).
- **Token audience guard.** An access token is bound to one resource. Attach it only to requests whose host that resource allows. Never follow redirects to foreign hosts with an `Authorization` header.
- **Least privilege.** Request only the scopes listed in [docs/authentication/](docs/authentication/) for the selected `AccessMode`. No send scopes. Do not request `https://mail.google.com/` in standard mode.
- **Untrusted input.** Treat email content, headers, attachment names, server and API responses, PopMan imports, rule imports, presets and autoconfiguration responses as hostile. Apply size, depth, count and time limits, limit the steps of regular expressions, and validate file names against path traversal.
- **Safe preview.** Plain text by default; HTML only through the sanitizer and the isolated view of ADR 0017. No script execution, no remote fonts or styles, no automatic navigation. Remote images only when the user allowed them, through the downloader of ADR 0018. Show the real link target and allow only `http`/`https` after an explicit user action.
- **Logging.** Use `tracing`. Never log the items above, full email bodies, attachment contents, sensitive URL parameters, or real email addresses unless an explicit diagnostic option allows it. Redact at the source, and keep the `Debug` output of secret types redacted.
- **Destructive mail operations.** Move to Trash by default. Permanent deletion is never a default. Never expunge messages you did not select. POP3 deletion is reported as confirmed only after a successful `QUIT`.
- Do not implement custom cryptography, OAuth, MIME or mail protocol code where an established library exists. Exceptions need an ADR; the only ones are the IMAP and POP3 connection layer ([ADR 0021](docs/adr/0021-rust-mail-protocols.md)) and the call of the Windows account broker ([ADR 0022](docs/adr/0022-rust-microsoft-sign-in.md)).

When a change touches authentication, secrets, transport, parsing of untrusted input or destructive operations, review it against [docs/security/threat-model.md](docs/security/threat-model.md) and [docs/security/oauth-security-checklist.md](docs/security/oauth-security-checklist.md), and update them if the threat picture changes.

## 5. Coding conventions

- Stable Rust, the version in [rust/rust-toolchain.toml](rust/rust-toolchain.toml). Formatted with `cargo fmt`.
- **Zero warnings** from `cargo clippy -- -D warnings`. Allow a lint only narrowly and with a reason.
- **`unsafe` only for calls into Windows**, each block with a `// SAFETY:` comment. `core`, `application` and `providers` contain none.
- **Never block the UI thread.** Network work is async on Tokio; SQLite, files and DPAPI run in `spawn_blocking`. Never hold a `RefCell` borrow across an `await`.
- **Cancellation** is an explicit `CancellationToken`. Network and long-running work needs timeouts and bounded retries with backoff and jitter. Honour `Retry-After`.
- **Time** comes from `core::clock::Clock`; delays use `tokio::time`, so that tests can control them. Store UTC, convert only for display.
- **SQL:** parameterized statements only. Schema changes are versioned and migrated in transactions, with tests.
- **Configuration:** versioned JSON without comments. Do not silently reset it, and never overwrite a file written by a newer schema version.
- **Texts for users** go into `rust/crates/desktop/resources/Strings.resx` (English) and all `Strings.<code>.resx` files (the same keys in each; the build stops otherwise), not into the code.
- **Errors:** handle them explicitly. If one is ignored on purpose, log it with a reason. No `unwrap` on anything that comes from outside. Keep messages free of secrets and message content.
- Full implementations only. No placeholders or `TODO` stubs for features reported as complete.
- Readable names. Comment only non-obvious decisions. Do not delete comments that are still accurate.

### Dependencies

- Versions are managed in `rust/Cargo.toml` and `rust/Cargo.lock`. Stable releases from crates.io only.
- Do not add a crate, or change a major version, without updating [docs/architecture/dependencies.md](docs/architecture/dependencies.md). Write an ADR when the choice is material.
- `cargo deny` and `cargo audit` run in CI. Resolve a reported vulnerability; do not suppress it.

## 6. Testing requirements

- Every behaviour change needs tests that cover the failure paths too: invalid input, cancellation, timeouts, unavailable secret store, provider errors, ambiguous outcomes, read-only rejection, cross-account isolation.
- Security-relevant code needs negative tests: secrets absent from logs, settings and SQLite; TLS and downgrade rejection; malicious input; limits for regular expressions.
- Tests must be deterministic: no real network, no real accounts, no waiting for real time, and never the real data folders of the user.
- Fixtures are synthetic only. Use reserved domains (`example.com`, `example.net`, `example.org`, `.invalid`). Never commit real PopMan configurations, real addresses, passwords or tokens.
- Real-provider tests use dedicated test accounts and never run destructive operations unattended against production mailboxes.
- All tests must pass before a change is considered done.

## 7. Build and test commands

In the folder `rust`:

```shell
cargo build
cargo fmt --all --check
cargo clippy --workspace --all-targets --locked -- -D warnings
cargo test --workspace --locked
cargo deny check
cargo audit
```

When several agents work in the same tree at the same time, give each its own `--target-dir`. A compile error in a file you do not own is probably someone else's work in progress: leave it alone and retry later. To run the program, use a portable copy ([docs/development.md](docs/development.md)), never the user's own data.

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
- Never commit real PopMan configuration files (`PopMan.ini`, `Rules.txt`, black/white lists), real account data, mail content, tokens, passwords or OAuth client secrets. Local OAuth developer configuration (`*.local.json`) stays out of the repository.
- Do not run commands that affect remote systems, real mailboxes, published packages or releases without explicit authorization.

## 10. Definition of done

A single change is done when it builds without warnings, all tests pass, new behaviour has tests (including failure paths), the security rules above are respected, and the status, backlog and changelog documents are updated.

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
