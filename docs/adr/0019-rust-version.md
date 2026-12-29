# ADR 0019: Rust version of the application

- **Status:** Accepted (owner, 2026-12-29). On the same day the owner decided that the
  Rust version replaces the .NET version from 0.2.0-beta.1 on. The .NET code is kept on the branch `dotnet` and is not built.
- **Date:** 2026-12-29
- **Related:** [implementation status](../implementation-status.md), [architecture](../architecture/overview.md), [benchmarks](../benchmarks.md)

## Context

The .NET version carries its runtime and Avalonia in every package and keeps them in memory while it waits in the tray. The goal is
the same application with much less memory, a smaller download and a faster start, with the same data files and no weaker security.

## Decision

A Cargo workspace in `rust/` with one crate per layer, following the module boundaries of ADR 0002. Stable Rust and released crates
only. Versions are those in `rust/Cargo.lock` on the date above.

| Part | .NET version | Proposed in the task | Used | Why |
|---|---|---|---|---|
| User interface | Avalonia | Slint or Iced | Slint 1.19.1, software renderer | [ADR 0020](0020-rust-user-interface.md) |
| IMAP, POP3 | MailKit | async-imap, async-pop | own bounded connection layer with imap-proto 0.17.0 | [ADR 0021](0021-rust-mail-protocols.md) |
| MIME | MimeKit | mail-parser | mail-parser 1.1.2 | as proposed |
| Microsoft sign-in | MSAL.NET | WAM through windows-rs | WAM through windows 0.101.0 | [ADR 0022](0022-rust-microsoft-sign-in.md) |
| Google sign-in | own PKCE client | oauth2 | oauth2 5.0.0 | as proposed |
| SQLite | Microsoft.Data.Sqlite | rusqlite | rusqlite 0.44.0, bundled SQLite | as proposed; opens the existing database |
| JSON | System.Text.Json | serde | serde 1, serde_json 1 | as proposed |
| Background work | hosted services | Tokio | Tokio 1.55.1 | as proposed |
| Logging | Serilog | tracing | tracing 0.1 with an own redacting file writer | same file names, limits and redaction |
| Secrets | DPAPI | windows-rs | DPAPI through windows 0.101.0 | reads and writes the files of the .NET version |
| DNS | own client | hickory-resolver | `DnsQuery_W` of Windows | uses the resolver, VPN and policy settings of the system and adds no dependency |
| Tray | Avalonia | tray-icon | tray-icon 0.29.0 | as proposed |
| HTML clean-up | own clean-up on HtmlKit | ammonia | own clean-up on html5ever 0.40.1; ammonia as cross-check in tests | the existing rules are stricter than what ammonia can express (style values, link rewriting, picture placeholders) |
| TLS | SChannel | – | rustls 0.23 with `ring` and the certificate check of Windows | no OpenSSL; TLS 1.2 and 1.3 only |
| Installer | Velopack | Velopack SDK | Velopack 1.2.161 packages, without its library | see below |

### Velopack without its library

The application needs one thing at run time: to answer the calls of the installer (`--veloapp-install` and three others). The
Velopack crate also brings a complete updater, and with it `zip` 8.6.0, for which `cargo audit` lists eight advisories. The
application downloads and unpacks nothing, so the four arguments are answered in `platform::installer`. When an in-app updater comes
(ADR 0013), this has to be decided again.

## Consequences

- Rust and .NET versions share settings, database, secrets, single-instance name, autostart entry and installer package id. One can
  replace the other in both directions.
- The workspace has its own dependency checks (`cargo deny`, `cargo audit`), licence bundle and SBOM.
- `cargo audit` finds no vulnerability (2026-12-29). It reports seven crates as unmaintained, without a known defect. Only `chrono` is part of
  the Windows program; `pin-utils` is used while building, and `bincode`, `ttf-parser`, `zbus_names`, `zvariant` and `zvariant_derive` only on
  other systems. Slint depends on `chrono` too, so replacing it in our code would not remove it.
- `ring` was chosen over `aws-lc-rs` because it builds without extra tools and is smaller. It has no post-quantum key exchange.
