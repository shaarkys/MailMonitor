# Development guide

The engineering rules are in [AGENTS.md](../AGENTS.md).

## Requirements

- Windows 10 or 11 with Visual Studio 2022 or later (or its Build Tools), the C++ tools and a Windows SDK
- [rustup](https://rustup.rs/). The version of Rust comes from [`rust/rust-toolchain.toml`](../rust/rust-toolchain.toml) and is installed by itself.

## Build, test and run

```powershell
cd rust
cargo build                       # target/debug/MailMonitor.exe
cargo test --workspace
cargo clippy --workspace --all-targets -- -D warnings
cargo fmt --all --check
cargo deny check                  # advisories, licences, sources (cargo install --locked cargo-deny)
cargo audit                       # cargo install --locked cargo-audit
```

Several people or agents working in the same tree give each build its own folder with `--target-dir <folder>`.

## Try it without touching your own data

Put `MailMonitor.exe` into an empty folder together with an empty file named `portable.flag`, and start it with `--demo`. Settings, cache
and logs then stay in that folder, and the demo accounts make no network connections. Without `portable.flag` the program uses
your real settings.

Only one copy runs at a time, so close an installed MailMonitor first. Debug builds can run beside it: set the environment variable
`MAILMONITOR_TEST_INSTANCE` to any short name.

## Where things are

| Path | Content |
| --- | --- |
| `rust/crates/` | The program, one crate per layer ([overview](architecture/overview.md)) |
| `rust/crates/desktop/ui/` | Windows (Slint) |
| `rust/crates/desktop/resources/` | English and Czech texts, application icon |
| `rust/crates/setup/resources/provider-presets.json` | Built-in server settings |
| `rust/CONTRACT.md` | Working rules for the code |
| `build/` | Packaging and release scripts (PowerShell 7.4) |

## Microsoft and Google sign-in

Builds from source contain no client ID. Register your own and enter it in Settings > Advanced; see
[developer setup](authentication/developer-setup.md). Never commit registrations, secrets, tokens or passwords, and use test accounts for
everything that changes a mailbox.

## Packages

They additionally need PowerShell 7.4, the .NET SDK (only for the packaging tool `vpk`), and
`cargo install --locked cargo-about --features cli` and `cargo install --locked cargo-cyclonedx`.

```powershell
./build/Build-Installer.ps1 -Version 0.2.0-local.1 -Runtime win-x64 -OutputDirectory ./artifacts/release -UnreleasedNotes
```

ARM64 needs the ARM64 C++ tools of Visual Studio and `clang` on `PATH`. Without them, `-Toolchain gnullvm` with
[llvm-mingw](https://github.com/mstorsjo/llvm-mingw) works as well. How versions are published: [releasing](deployment/releasing.md).

## The earlier .NET version

Versions up to 0.1.0-beta.6 were written in C#. That code is on the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet) as a
backup; nothing is built from it.
