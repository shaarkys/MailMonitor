# Architecture Decision Records

Format: MADR-lite (see [0000-template.md](0000-template.md)). Status values: **Accepted** (in force), **Proposed —
owner approval required** (recommended, not yet binding), **Proposed — deferred** (options recorded, decided in a later
phase), **Superseded**.

| ADR | Title | Status |
|---|---|---|
| [0001](0001-technology-stack.md) | Technology stack | Accepted |
| [0002](0002-modular-monolith-and-project-layout.md) | Modular monolith and project layout | Accepted |
| [0003](0003-provider-contract-and-message-identity.md) | Provider contract and message identity | Accepted |
| [0004](0004-local-storage.md) | Local storage: versioned JSON configuration and SQLite metadata cache | Accepted |
| [0005](0005-secret-storage.md) | Secret storage | Accepted (OS store); portable vault Proposed — owner approval required |
| [0006](0006-authentication-architecture.md) | Authentication architecture | Accepted; macOS/Linux brokers off Proposed; Google flow (D3) open until Phase 4 |
| [0007](0007-gmail-imap-pop-oauth-scope.md) | Gmail IMAP/POP OAuth requires `https://mail.google.com/` — advanced mode only | Proposed — owner approval required |
| [0008](0008-typed-http-clients-for-graph-and-gmail.md) | Typed HTTP clients for Microsoft Graph and the Gmail API | Accepted |
| [0009](0009-message-list-control.md) | Message list control: Avalonia DataGrid behind the view layer | Accepted |
| [0010](0010-testing-strategy.md) | Testing strategy | Accepted |
| [0011](0011-logging-and-redaction.md) | Logging and redaction | Accepted |
| [0012](0012-popman-migration-policy.md) | PopMan migration policy | Accepted; password migration Proposed — owner approval required |
| [0013](0013-packaging-and-updates.md) | Packaging and updates | Accepted: installer, portable ZIP, SignPath signing; updater deferred |
| [0014](0014-windows-notifications.md) | Windows notifications | Accepted: own popup window; native OS notifications later |
| [0015](0015-account-autoconfiguration.md) | Account autoconfiguration | Proposed — owner approval required |
| [0016](0016-no-plaintext-protocols.md) | Plaintext mail protocols are not supported | Accepted |

Open owner decisions collected from the ADRs:

1. ADR 0005 — portable vault (Argon2id via Geralt/libsodium + AesGcm).
2. ADR 0006 item 8 — macOS and Linux MSAL brokers off in v1.
3. ADR 0007 — Gmail IMAP/POP OAuth only in advanced mode (spec §7.2 vs amendment).
4. ADR 0012 item 8 — PopMan password migration (also needs legal review and fixture verification).
5. ADR 0013 — decided; the application to SignPath Foundation is still to be made by the owner.
6. ADR 0015 — autoconfiguration pipeline, ISPDB opt-in, `emailaddress=` parameter, probing default.
