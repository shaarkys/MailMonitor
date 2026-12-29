# OAuth scope inventory

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: Phase 1 inventory, 2026-12-09. The scope sets are defined in the built-in registry
`src/MailMonitor.Infrastructure/Resources/oauth-providers.json` (`resources[].scopes.readOnly` / `.manage`) and
selected per account with `OAuthScopeSets.For(AccessMode)`. Architecture: [authentication/overview.md](../authentication/overview.md),
[ADR 0006](../adr/0006-authentication-architecture.md), [ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md).
Evidence: [microsoft.md §3, §5](../authentication/microsoft.md#5-scopes-and-token-audience-separation),
[google.md §4, §5](../authentication/google.md#4-scopes-per-permission-profile), [gmail.md §7](../providers/gmail.md#7-scope-implications-summary).

Principles (spec §7.1, §7.2, §10 "Least privilege"):

- Delegated user permissions only; no application permissions, no admin-only scopes.
- Two profiles per resource: **read-only** (default for new accounts) and **management**. Escalation is an explicit
  user action that runs a new interactive authorization; nothing is requested "just in case".
- One resource (token audience) per request; scopes of different resources are never combined into one token.
- No sending, calendars, contacts, files or other unrelated data.
- Read-only is additionally enforced locally for every protocol; for IMAP/POP OAuth (full-mailbox scopes) the local
  check is the only enforcement (threat model RR-3).

Any change to this inventory requires an ADR update and, for Google, re-verification of the application-owned client.

## 1. Microsoft (registration `microsoft`, MSAL public client)

| Resource (`id`) | Profile | Scope requested | Classification | Consent | Justification |
| --- | --- | --- | --- | --- | --- |
| `graph` | Read-only | `https://graph.microsoft.com/Mail.Read` | Delegated, user-consentable ("Admin consent required: No"), personal accounts supported | User, unless the tenant restricts user consent (then admin) | Message delta, headers, `bodyPreview`, `$value` for explicit preview/export. `Mail.ReadBasic` is insufficient (excludes body, preview and extended properties). |
| `graph` | Management | `https://graph.microsoft.com/Mail.ReadWrite` | Same | Same; new interactive authorization on upgrade | Mark read, flag, move to Deleted Items, restore, archive, report junk, opt-in permanent delete. Contains no send right. |
| `outlook-imap` | Read-only and management | `https://outlook.office.com/IMAP.AccessAsUser.All` | Same | Same | IMAP XOAUTH2. Full mailbox access over IMAP; no narrower IMAP scope exists. |
| `outlook-pop` | Read-only and management | `https://outlook.office.com/POP.AccessAsUser.All` | Same | Same | POP3 XOAUTH2. Full POP access; no narrower scope exists. |
| (all) | Both | `openid`, `profile`, `offline_access` | Standard OIDC scopes, user-consentable | Shown on the same consent screen | Added automatically by MSAL (reserved scopes, never passed explicitly): ID token for the account identity (`HomeAccountId`, `preferred_username`) and refresh tokens for background monitoring. |

Notes:

- `email` is not requested; the address comes from `preferred_username` / user confirmation
  ([microsoft.md §5.3](../authentication/microsoft.md#53-identity-of-the-signed-in-user-no-userread)).
- The app registration lists the delegated permissions statically (for admin-consent URLs); MSAL still requests only
  the scopes of the selected resource and profile at runtime.
- Downgrading management → read-only takes effect locally at once; removing the consented `Mail.ReadWrite` grant is a
  user/admin action in the account consent page or Enterprise applications.

## 2. Google (registration `google`, native-app PKCE client)

| Resource (`id`) | Profile | Scope requested | Google classification | Consent / verification | Justification |
| --- | --- | --- | --- | --- | --- |
| `gmail-api` | Read-only (`GmailApi.ReadOnly`) | `https://www.googleapis.com/auth/gmail.readonly` | **Restricted** | User consent (granular checkbox); app-owned client needs restricted-scope verification and probably an annual security assessment | `users.getProfile` (initial `historyId`), `messages.list/get`, `history.list`, `labels.list`, `format=raw` for explicit preview/export. `gmail.metadata` is equally restricted and blocks previews and `q` filters. |
| `gmail-api` | Management (`GmailApi.Manage`) | `https://www.googleapis.com/auth/gmail.modify` | **Restricted** | Same; new full authorization on upgrade (installed apps have no incremental authorization) | Trash/untrash, mark read, star, archive, report spam. Does not allow immediate permanent deletion. Its consent text says "Read, compose, and send" although the application never sends; the in-app justification screen says so before the upgrade. Not combined with `gmail.readonly` (superset). |
| `gmail-imap-pop` | Read-only and management (`GmailImapPop.OAuth`) | `https://mail.google.com/` | **Restricted**, broadest Gmail scope (includes permanent deletion and all IMAP/POP/SMTP use) | **Advanced mode only** with the user's own client, explicit broad-access warning (proposed, [ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)); `requiresBroadScope = true` | Gmail IMAP and POP XOAUTH2 accept no other scope (`gmail.imap_admin` works only with Workspace domain-wide delegation). Permanent deletion is still never offered through Gmail IMAP/POP. |
| (all) | Both | `openid`, `email` | Non-sensitive (OIDC) | Shown on the consent screen | Bind the account to the ID-token `sub` and display the address. A grant without them is rejected and the tokens are discarded locally. Added by the sign-in flow, not stored in the resource scope sets. |

Request parameters that affect consent (from [google.md §2.1](../authentication/google.md#21-parameters)):
`access_type=offline` always; `include_granted_scopes` never (no incremental authorization for installed apps);
`prompt=consent` only when a new refresh token is required. After every token response the granted `scope` is
re-checked; a missing Gmail scope leaves the account without that capability and is not re-prompted automatically.

Candidates tracked but not adopted (classification unverified): granular `gmail.messages.readonly`,
`gmail.messages.modify`, `gmail.labels.readonly` ([google.md §4](../authentication/google.md#4-scopes-per-permission-profile)).

## 3. Generic and advanced providers

| Case | Scopes | Rule |
| --- | --- | --- |
| Advanced Microsoft registration (user's own Entra app) | Same strings as section 1 | Same resource hosts; the registration's endpoints and hosts are shown before sign-in. |
| Advanced Google registration (user's own project) | Same strings as section 2, plus `https://mail.google.com/` for IMAP/POP | The user's project carries its own verification exposure (Personal audience recommended). |
| Generic OAuth IMAP/POP server (developer or advanced registry entry) | Provider-defined, entered per resource and profile | Must be the minimum the server documents for IMAP/POP access. Tokens go only to the user-confirmed `allowedHosts`. |
| Password / app-password accounts | None | Secret in `ISecretStore` only. |

## 4. Explicitly not requested

| Scope | Provider | Reason |
| --- | --- | --- |
| `Mail.Send`, `https://outlook.office.com/SMTP.Send` | Microsoft | Sending is out of scope (spec §7.1). |
| `User.Read` | Microsoft | Not needed: identity and address come from the ID token MSAL already receives; no `GET /me` call is required ([microsoft.md §5.3](../authentication/microsoft.md#53-identity-of-the-signed-in-user-no-userread)). |
| `Mail.ReadBasic` | Microsoft | Insufficient for previews and size. |
| `Mail.Read.Shared`, `Mail.ReadWrite.Shared` | Microsoft | Shared/delegated mailboxes are a later feature with its own ADR. |
| `email` (Microsoft), `Calendars.*`, `Contacts.*`, `Files.*`, `People.*`, `Tasks.*` | Microsoft | Unrelated data (spec §10). |
| Any application permission, `.default` in normal sign-in | Microsoft | Delegated, dynamic, least privilege; `.default` would consent to every static permission at once. |
| `gmail.send`, `gmail.compose`, `gmail.insert`, `gmail.send.self`, `gmail.drafts*` | Google | No sending or drafting. |
| `gmail.settings.basic`, `gmail.settings.sharing`, `gmail.settings.filters*` | Google | Settings are not managed by the application. |
| `gmail.metadata` | Google | Equally restricted, blocks previews and search. |
| `gmail.messages`, `gmail.messages.delete` | Google | Grant permanent deletion. |
| `https://mail.google.com/` in standard mode | Google | Broadest restricted scope; only in advanced mode for IMAP/POP ([ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)). |
| `gmail.modify.restricted`, `gmail.imap_admin` | Google | Service-account / domain-wide delegation only. |
| `profile`, Calendar, Contacts, Drive, People and other Google APIs | Google | Unrelated data. |

## 5. Verification checklist for changes

1. The new scope is required by a concrete, user-visible feature and no narrower scope works (cite the method
   reference).
2. The scope belongs to exactly one registry resource with exact `allowedHosts`.
3. Read-only and management profiles stay separate; the read-only profile gets no write scope.
4. The Google classification (non-sensitive / sensitive / restricted) and its verification impact are recorded here.
5. Consent text that overstates what the application does is explained in the UI before consent.
6. ADR 0006/0007 and this document are updated in the same change.
