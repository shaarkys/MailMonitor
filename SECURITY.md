# Security policy

MailMonitor is a desktop application that holds mail credentials and reads mailbox metadata. Security is a primary design goal. This document explains which versions receive fixes, how to report a vulnerability, and how the application is designed to protect your data.

## Supported versions

| Version | Supported |
| --- | --- |
| Any build (pre-release, `0.x`) | Only the newest version. The project is in beta. |

Fixes are published as a new version; older versions are not patched. This table will list supported release lines once there is a stable release.

## Reporting a vulnerability

Please report vulnerabilities **privately**. Do not open a public issue, discussion or pull request for a security problem.

Use GitHub's private vulnerability reporting: open the repository's **Security** tab and choose **Report a vulnerability**, or go to
<https://github.com/shaarkys/MailMonitor/security/advisories/new>. Only the maintainer can read the report. There is no e-mail contact.

Please include:

- a description of the problem and its impact;
- the affected version or build and the operating system;
- steps to reproduce, or a proof of concept;
- any known mitigation.

Do **not** send real passwords, tokens, mailbox content or personal data. Use synthetic data in reports and proofs of concept.

What you can expect (targets):

- an acknowledgement within 7 days;
- an assessment and a planned fix or mitigation, kept confidential until a fix is available;
- credit in the release notes if you want it.

## Scope

In scope:

- the MailMonitor application code in this repository (all projects under `src/`);
- its handling of credentials, OAuth flows, tokens, TLS, configuration, the local cache, logs and diagnostic exports;
- parsing of untrusted input: email content and headers, server and API responses, PopMan imports, rule imports, provider presets and autoconfiguration responses;
- build, packaging, code signing and (future) update mechanisms published by this project.

Out of scope:

- vulnerabilities in third-party dependencies that are already publicly known (report them upstream; we track advisories through NuGet audit and the procedure in [docs/architecture/dependencies.md](docs/architecture/dependencies.md) §8). A report that MailMonitor *uses* a vulnerable component in an exploitable way is in scope.
- mail servers, Microsoft and Google identity services, and operating-system credential vaults themselves;
- attacks that need full control of the user's logged-in session or administrator rights on the device (see the residual risks in the threat model);
- other mail programs, including those whose settings can be imported.

## Security architecture summary

| Topic | Design | Details |
| --- | --- | --- |
| Threat model | STRIDE analysis with trust boundaries (network, loopback callback, OS vault, user profile, imports, updates, email content) and an accepted residual-risk register | [docs/security/threat-model.md](docs/security/threat-model.md) |
| Credentials | Secrets live only in the OS vault (Windows Credential Manager / DPAPI CurrentUser, macOS Keychain, Linux Secret Service) or an explicitly unlocked encrypted vault (Argon2id + AES-256-GCM). Configuration holds opaque `SecretReference` values. No plaintext fallback: storage fails closed. | [docs/security/credential-storage.md](docs/security/credential-storage.md) |
| OAuth | Authorization code + PKCE S256, system browser or Windows broker (WAM), loopback redirect, `state`/`nonce` validation, no implicit, password or out-of-band flows, MSAL token cache for Microsoft | [docs/security/oauth-security-checklist.md](docs/security/oauth-security-checklist.md), [docs/authentication/microsoft.md](docs/authentication/microsoft.md), [docs/authentication/google.md](docs/authentication/google.md) |
| Least privilege | Separate read-only and management profiles. No send scopes. Read-only is also enforced locally. | [docs/authentication/](docs/authentication/) |
| Token audience | Each access token is bound to one resource and attached only to that resource's allowed hosts | [docs/security/oauth-security-checklist.md](docs/security/oauth-security-checklist.md) |
| Transport | IMAP/POP3 only over implicit TLS or mandatory STARTTLS, TLS 1.2+, full certificate and host-name validation. There is no plaintext option. | [docs/providers/imap-pop3.md](docs/providers/imap-pop3.md) |
| Untrusted content | Plain-text preview, no remote content or scripts, size/depth/time limits on MIME and HTML, regex timeouts, safe link handling, path-traversal checks | [docs/security/threat-model.md](docs/security/threat-model.md) §2.2 |
| Logging | Structured logging with redaction at the source. No secrets, no bodies, no raw auth exchanges. | [docs/security/oauth-security-checklist.md](docs/security/oauth-security-checklist.md) §7 |
| Local data | Versioned JSON configuration and an unencrypted SQLite metadata cache in the user profile. Subjects and senders are sensitive even without bodies. | [docs/privacy.md](docs/privacy.md), [docs/security/data-retention.md](docs/security/data-retention.md) |
| Migration | PopMan import is settings-only. Legacy passwords and OAuth tokens are never imported or decoded. | [docs/migration/popman.md](docs/migration/popman.md) |
| Supply chain | Central package management, transitive pinning, NuGet audit on restore, stable releases only | [docs/architecture/dependencies.md](docs/architecture/dependencies.md) |
| Updates | Not implemented. Any future updater must verify signed metadata and artifacts and reject downgrades. | [docs/deployment/windows.md](docs/deployment/windows.md) |

Known limits that no design can remove (same-user malware, unencrypted SQLite metadata, managed strings that cannot be zeroed, full-mailbox IMAP/POP OAuth scopes) are listed in the threat model's residual-risk register.
