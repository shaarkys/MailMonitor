# ADR 0007: Gmail IMAP/POP over OAuth requires `https://mail.google.com/` — advanced mode only

- **Status:** Proposed — owner approval required (conflict between spec §7.2 and the authentication amendment)
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §7.2, §10 (least privilege); authentication amendment (protocol combinations)
- **Related decisions:** [ADR 0006](0006-authentication-architecture.md)

## Context

- `Instructions.MD` §7.2: standard Gmail profiles are `gmail.readonly` and `gmail.modify`; "Do not request
  `https://mail.google.com/` unless a separately approved feature genuinely requires it."
- The authentication amendment lists "Gmail IMAP/POP + OAuth" as a supported protocol combination.
- Fact: Gmail IMAP and POP XOAUTH2 accept only `https://mail.google.com/`. The narrower `gmail.imap_admin` scope works
  only with Workspace domain-wide delegation and service accounts
  ([google.md §9](../authentication/google.md#9-auth-modes-amendment-applied-to-google),
  [gmail.md §5](../providers/gmail.md#5-gmail-imap--pop-with-oauth-advanced-mode)).
- `https://mail.google.com/` is a **restricted** scope granting full access including permanent deletion. Google
  advises requesting it only if permanent deletion bypassing Trash is required, which makes it the hardest scope to
  justify in restricted-scope verification.

The two requirements therefore conflict for the application-owned (standard) registration.

## Decision (proposed)

1. **Standard mode never requests `https://mail.google.com/`.** Gmail and Google Workspace accounts default to the
   **Gmail API** with `gmail.readonly` (read-only) or `gmail.modify` (management), plus `openid email`.
2. **Gmail IMAP/POP + OAuth is offered only in advanced mode** with a user-supplied registration (the user's own Google
   Cloud project, recommended "Personal" audience). The registry marks these resources with
   `OAuthResource.RequiresBroadScope = true`; such resources are restricted to advanced mode unless a release
   explicitly approves them.
3. Before sign-in the UI shows an explicit broad-access warning: "This grants full mailbox access, including permanent
   deletion. Prefer the Gmail API profile." The user must confirm.
4. Local enforcement still applies: read-only accounts reject every write operation, and permanent deletion is never
   offered through Gmail IMAP/POP. *Changed by the owner on 2027-01-01:* over IMAP it is offered as an explicit action,
   through the Trash ([gmail.md §5.2](../providers/gmail.md#52-gmail-imap-deletion-semantics)); over POP it is not.
5. Gmail IMAP/POP with an **app password** (legacy mode) remains available where Google allows app passwords.
6. Adding `https://mail.google.com/` to the application-owned client is possible later only as a separately approved
   feature with its own ADR, accepting the harder verification.

## Consequences

- The standard registration's verification covers only `gmail.readonly`/`gmail.modify` (still restricted scopes:
  verification and possibly a security assessment remain required).
- PopMan users who relied on Gmail POP with OAuth must either switch to the Gmail API profile (recommended; preserves
  monitoring semantics), use an app password, or configure an advanced registration.
- `gmail.modify`'s consent text mentions sending mail although the application never sends; the UI explains this
  before the management upgrade ([oauth-scope-inventory.md](../security/oauth-scope-inventory.md)).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Request `https://mail.google.com/` in standard mode | Violates spec §7.2 least privilege; hardest verification case; grants permanent delete to every install. |
| Drop Gmail IMAP/POP OAuth entirely | Violates the amendment's protocol matrix; advanced users lose an option. |
| Use `gmail.imap_admin` | Works only with Workspace domain-wide delegation and service accounts. |

## References

- [Google authentication §4, §5, §9](../authentication/google.md)
- [Gmail provider §5–§7](../providers/gmail.md)
- [OAuth scope inventory](../security/oauth-scope-inventory.md)
- Code: `OAuthResource.RequiresBroadScope` in `src/MailMonitor.Core/Authentication/OAuthProviderRegistration.cs`
