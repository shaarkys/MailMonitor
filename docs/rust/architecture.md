# Architecture of the Rust version

The decisions and their reasons are in ADR [0019](../adr/0019-rust-version.md) to [0022](../adr/0022-rust-microsoft-sign-in.md). What
works and what does not is in [status.md](status.md). The documents about the .NET version
([overview](../architecture/overview.md), [provider contract](../architecture/provider-contract.md), [rules](../architecture/rules.md),
[configuration](../architecture/configuration.md)) describe behavior that is the same here unless this page says otherwise.

## Crates

| Crate (`rust/crates/…`) | Responsibility | Counterpart |
|---|---|---|
| `core` | Domain model, settings model, contracts (traits). No input or output. | `MailMonitor.Core` |
| `application` | Accounts, synchronization, message operations, rules, notifications | `MailMonitor.Application` |
| `security` | Secret store, redaction, TLS certificate check, link inspection, text extraction and HTML clean-up | `MailMonitor.Security` |
| `infrastructure` | Paths, settings files, SQLite cache, logging, update check, picture download | `MailMonitor.Infrastructure` |
| `providers` | IMAP, POP3 and demo provider | `MailMonitor.Provider.*` |
| `auth` | Microsoft (Windows account broker, browser) and Google sign-in, token service | `MailMonitor.Authentication.*` |
| `setup` | Account discovery; import from PopMan and Thunderbird | parts of `Infrastructure` |
| `platform` | Tray, popup window, autostart, single instance, Do not disturb, installer hooks, launcher | parts of `Desktop` |
| `desktop` | Windows (Slint), composition, program entry | `MailMonitor.Desktop` |

`core` depends on nothing else in the workspace, `application` only on `core`. The other libraries depend on `core` and partly on
`security`. Only `desktop` knows all of them; services are connected by hand in `composition.rs`, without a container.

The texts of the user interface are read at build time from `src/MailMonitor.Desktop/Resources/*.resx`, so both versions share them.

## Direct dependencies

Versions as in `rust/Cargo.lock` on 2026-12-29. The complete list with licences is `THIRD-PARTY-NOTICES.md` in every package; the SBOM beside
the packages names every crate. `cargo deny check` accepts only licences compatible with MIT and crates from crates.io.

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

## Files

Same folders as the .NET version. The formatted view keeps its browser profile in `FormattedView` inside the data folder; nothing of a message
is stored there on purpose, and it can be deleted while the program is closed.

## Threads

- The main thread runs the windows, the tray and the popup.
- Two Tokio worker threads run the network and background work; SQLite, DPAPI and file access run on blocking threads.
- `desktop/src/ui.rs` is the only bridge: background results come back to the main thread through it.
- The program sleeps while nothing happens; there is no polling loop ([measurement](benchmarks.md)).

## Security

| Rule | Where |
|---|---|
| TLS 1.2 or newer before any credential, no bypass for certificates | `security::server_chain`, `providers` transport |
| Certificate chain with online revocation from Windows; unknown status fails | `security::server_chain` |
| Secrets only in DPAPI files, bound to their reference; no plaintext fallback | `security::secrets` |
| Every log line is redacted before it is written | `security::redaction`, `infrastructure::logging` |
| HTML of messages is cleaned before the formatted view sees it; scripts, forms, frames and remote content never pass | `security::content` |
| The formatted view shows a local document only and blocks every navigation and request | `desktop::webview` |
| Pictures from the internet only on request, HTTPS, public addresses, size limits | `infrastructure::pictures` |
| Tokens go only to the service they were issued for | `auth`, `providers` |
| Permanent deletion needs a separate confirmation; read-only accounts refuse every change | `application::operations` |
| Only selected and verified messages are removed on the server | `providers` ([ADR 0021](../adr/0021-rust-mail-protocols.md)) |

`unsafe` is allowed only for calls into Windows. Each block has a `SAFETY` comment; `core`, `application` and `providers` contain none.

## Differences in behavior

- Rules: regular expressions stop after 1,000,000 backtracking steps instead of 100 ms. Balancing groups and conditionals of .NET are
  not supported; such a rule is reported as invalid and never matches.
- Account discovery asks the resolver of Windows and does not use a proxy. The update check and the token requests do not use a proxy
  either.
- The certificate of a server is checked by Windows as before, but the TLS connection itself is made by rustls. Windows policies for
  cipher suites and client certificates do not apply.
- Copies of secrets in buffers of libraries (HTTP client, Windows Runtime strings) cannot be wiped.
