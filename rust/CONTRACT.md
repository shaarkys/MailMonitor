# Working rules for the Rust port

- The .NET code under `../src` and its tests under `../tests` are the functional reference. Port behaviour and assertions, not C# patterns. The security rules of `../AGENTS.md` section 4 are non-negotiable.
- `crates/core` holds the shared contracts. Changing an existing contract needs the coordinator's agreement; adding is fine in files you own.
- Cancellation is an explicit `CancellationToken`; a cancelled call returns the `Cancelled` category. Time comes from `core::clock::Clock`; delays use `tokio::time` so tests can pause it.
- Blocking work (SQLite, files, DPAPI) runs in `spawn_blocking`.
- `unsafe` only for Windows interop, each block with a `// SAFETY:` comment.
- Log with `tracing`; never credentials, tokens, addresses, subjects or bodies.
- Tests: deterministic, synthetic data only (example.com, .invalid), no real network, no real mailboxes, never touch the real `%APPDATA%/MailMonitor` or `%LOCALAPPDATA%/MailMonitor`.
- `cargo clippy --all-targets -- -D warnings` and `cargo fmt` must be clean.
