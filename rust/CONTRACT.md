# Working rules for the Rust port

- The .NET code under `../src` and its tests under `../tests` are the functional reference. Port behaviour and assertions, not C# patterns. The security rules of `../AGENTS.md` section 4 are non-negotiable.
- `crates/core` holds the shared contracts. Changing an existing contract needs the coordinator's agreement; adding is fine in files you own.
- Cancellation is an explicit `CancellationToken`; a cancelled call returns the `Cancelled` category. Time comes from `core::clock::Clock`; delays use `tokio::time` so tests can pause it.
- Blocking work (SQLite, files, DPAPI) runs in `spawn_blocking`.
- `unsafe` only for Windows interop, each block with a `// SAFETY:` comment.
- Log with `tracing`; never credentials, tokens, addresses, subjects or bodies.
- Tests: deterministic, synthetic data only (example.com, .invalid), no real network, no real mailboxes, never touch the real `%APPDATA%/MailMonitor` or `%LOCALAPPDATA%/MailMonitor`.
- `cargo clippy --all-targets -- -D warnings` and `cargo fmt` must be clean.

## Desktop crate

- `ui/*.slint` holds the layout, `src/*.rs` the view logic. One window = one `.slint` file plus one Rust module. `ui/app.slint` exports everything Rust uses; a window module calls `ui::app_windows!(TheWindow)` once.
- Texts come only from `src/MailMonitor.Desktop/Resources/*.resx`: `strings::{tr, trf, count}` in Rust, `Tr.t("Key")` in Slint. Do not add or change keys.
- Look: use the building blocks of `ui/common.slint` (`Theme`, `Icon`, `Label`, `Line`, `Heading`, `Hint`, `Banner`, `FlatButton`, `Selectable`, `FormRow`, `Separator`) and the widgets of `std-widgets.slint`. Give every control an accessible label; never convey something only by colour.
- The UI runs on the main thread, which has entered the Tokio runtime: `ui::spawn(async move { … })` may await services directly. CPU-heavy work goes through `tokio::task::spawn_blocking`. Never block the UI thread; never hold a `RefCell` borrow across an `await` or while calling into Slint.
- The registry in `windows.rs` owns the strong handle of a window. View code keeps weak handles (`as_weak`) and closures must not capture strong ones, so that a closed window is freed. No polling timers.
- Keep the decisions of a window in plain Rust types that are tested without a window; the Slint part only shows their state.
