# Dependencies

Versions as in [`rust/Cargo.lock`](../../rust/Cargo.lock) on 2026-12-29. The lock file is authoritative. Every package contains
`THIRD-PARTY-NOTICES.md` with all crates of the program and their licence texts, and each release has an SBOM (CycloneDX) for each architecture.
The reasons for the choices are in ADR [0019](../adr/0019-rust-version.md) to [0022](../adr/0022-rust-microsoft-sign-in.md).

## Direct dependencies

| Purpose | Crates |
|---|---|
| User interface | slint 1.19.1, tray-icon 0.29.0, tiny-skia 0.12.0 (tray image), rfd 0.18.0 (file dialogs), arboard 3.7.0 (clipboard) |
| Formatted view | webview2-com 0.39.1, which brings its own `windows` 0.62.2 |
| Windows | windows 0.101.0 |
| Network and sign-in | tokio 1.55.1, tokio-rustls 0.26.6, rustls 0.23.49, ring 0.17.14, hyper 1.13.1, oauth2 5.0.0, x509-parser 0.18.1; rustls-platform-verifier 0.7.1 outside Windows |
| Mail | imap-proto 0.17.0, mail-parser 1.1.2, stringprep 0.1.5, html5ever 0.40.1 |
| Data | rusqlite 0.44.0 with SQLite, serde 1.0.230, chrono 0.4.46, uuid 1.30.0, url 2.5.9 |
| Rules | regex 1.13.2, fancy-regex 0.22.0 |
| Other | tracing 0.1.45, zeroize 1.9.2, thiserror 2 |

The installer is made by `vpk` 1.2.161 (Velopack), a .NET tool that is used only while packaging. The program itself does not contain
the Velopack library.

## Rules

- Only stable releases from crates.io. `rust/deny.toml` lists the accepted licences and the reason for every exception.
- `cargo deny check` and `cargo audit` run in CI on every change. A reported vulnerability is fixed, not ignored.
- A new crate or a new major version needs an entry here, and an ADR when it matters for security, licences or the size of the program.
- `Cargo.lock` is committed, and all builds use `--locked`.

## Known state (2026-12-29)

`cargo audit` finds no vulnerability. It reports seven crates as unmaintained, without a known defect. Only `chrono` is part of the Windows
program; Slint depends on it too.

## Updating

1. `cargo update -p <crate>` in `rust/`, or change the version in `rust/Cargo.toml`.
2. Read the release notes of security-relevant crates (`rustls`, `ring`, `oauth2`, `mail-parser`, `imap-proto`, `html5ever`, `rusqlite`).
3. Run the checks from the [development guide](../development.md), then update the table above.
