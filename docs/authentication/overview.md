# Authentication overview

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: architecture settled for Phase 1 (registry, audience guard, account binding); the shared token service and
"Sign in with Microsoft" are implemented in `MailMonitor.Authentication` (Phase 3, 2026-12-13); Google (Phase 4) is
in progress in `MailMonitor.Authentication.Google`. Date: 2026-12-13.
Developer / advanced-mode registration: [developer-setup.md](developer-setup.md).
Decision records: [ADR 0006](../adr/0006-authentication-architecture.md) (architecture),
[ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md) (Gmail IMAP/POP scope), [ADR 0005](../adr/0005-secret-storage.md)
(token storage). Provider-specific research: [microsoft.md](microsoft.md), [google.md](google.md). Security
requirements: [oauth-security-checklist.md](../security/oauth-security-checklist.md). Scopes:
[oauth-scope-inventory.md](../security/oauth-scope-inventory.md).

Code:

| Concern | Location | State |
| --- | --- | --- |
| Registry contract | `src/MailMonitor.Core/Authentication/OAuthProviderRegistration.cs`, `IOAuthProviderRegistry.cs` | Settled |
| Token contract | `src/MailMonitor.Core/Authentication/AccessToken.cs` (`AccessToken`, `IAccessTokenProvider`, `TokenAcquisitionException`) | Settled |
| Account binding | `src/MailMonitor.Core/Accounts/AccountSettings.cs` (`AuthenticationSettings`, `OAuthAccountSettings`), `AccountEnums.cs` | Settled |
| Built-in registry | `src/MailMonitor.Infrastructure/Resources/oauth-providers.json` (embedded resource) | Implemented |
| Registry loader, merge and validation | `src/MailMonitor.Infrastructure/OAuth/OAuthRegistryLoader.cs`, `OAuthRegistrationValidator.cs`, `OAuthProviderRegistry.cs` | Implemented |
| Token-audience guard | `src/MailMonitor.Security/Tokens/TokenAudienceGuard.cs` | Implemented |
| Composite token provider (`OAuthTokenService`), provider-client contract (`IOAuthProviderClient`), scope policy, DI (`AddMailMonitorAuthentication`) | `src/MailMonitor.Authentication/` | Implemented (section 12) |
| Microsoft MSAL flow (WAM / system browser), protected MSAL token cache | `src/MailMonitor.Authentication/Microsoft/` | Implemented; interactive flows not yet exercised against a real tenant ([microsoft.md §12](microsoft.md#12-implementation-phase-3)) |
| Google native-app flow | `src/MailMonitor.Authentication.Google/` | In progress (Phase 4) |
| Advanced-registration validation and host display for the UI | `src/MailMonitor.Infrastructure/OAuth/OAuthRegistrationInspector.cs` | Implemented |

## 1. End-user experience (acceptance criteria)

These criteria come from the binding authentication amendment and apply to release builds in **standard mode**.

1. The user types an e-mail address. The application detects the provider from verified presets, the registry's
   e-mail domains, MX records and autoconfiguration ([ADR 0015](../adr/0015-account-autoconfiguration.md),
   [autoconfig.md](../providers/autoconfig.md)) and offers **"Sign in with Microsoft"** or **"Sign in with Google"**.
   Detection results are always shown and confirmed; detection can never change OAuth endpoints, client IDs or
   token-allowed hosts (those come only from the registry).
2. The user never creates an Entra ID or Google Cloud registration. The application-owned registration shipped with
   the release is used.
3. Microsoft on Windows uses the **WAM** broker (OS account picker, Windows Hello, device SSO). Microsoft on macOS and
   Linux, Google everywhere and advanced providers use the **system browser** with a loopback redirect. Embedded web
   views are never used.
4. MFA, passkeys, security keys and Windows Hello happen entirely in the identity provider's UI. The application
   never sees or collects a Microsoft or Google password.
5. Authorization code flow with **PKCE S256** (`state` always; `nonce` when an ID token is requested). No implicit,
   password (ROPC) or out-of-band grants.
6. Tokens are stored securely and persistently ([section 9](#9-token-storage-and-lifecycle)); they survive restarts.
7. Background synchronization renews tokens **silently**. Interactive re-authentication is requested only when the
   identity provider requires it (expired/revoked grant, claims challenge, new consent) and only through a user
   action; background work never opens a browser or WAM prompt. The account shows
   `AuthenticationStatus.InteractionRequired` or `BlockedByPolicy` with an actionable message instead.
8. Several accounts per provider are supported. Each account remembers its provider identity
   (`OAuthAccountSettings.ProviderAccountId`: MSAL `HomeAccountId.Identifier` or Google `sub`), and every interactive
   result is checked against the expected identity; a mismatch discards the tokens.
9. The user can **disconnect** an account explicitly: tokens are removed locally and, where the provider supports it,
   the grant is revoked ([section 9](#9-token-storage-and-lifecycle)).
10. Authentication is **never silently downgraded**: no fallback from OAuth to password, from XOAUTH2 to
    `LOGIN`/`PLAIN`, from Graph/Gmail API to IMAP/POP, or from TLS to anything weaker. A protocol change is a user
    decision.

## 2. Modes and registrations

### 2.1 Three authentication modes

| Mode | Contract representation | Who provides the OAuth client | Availability |
| --- | --- | --- | --- |
| **Standard** (default for Microsoft and Google) | `AuthenticationKind.OAuth2` + `OAuthAccountSettings { RegistrationId = "microsoft" \| "google", Mode = Standard }` | Application-owned registration (built-in registry entry with a client ID from the release layer) | Release builds with production registrations; developer builds with a developer registration ([section 4](#4-registry-sources-and-merge-order)) |
| **Advanced** (opt-in, per account) | `AuthenticationKind.OAuth2` + `OAuthAccountSettings { RegistrationId = <custom id>, Mode = Advanced }`, registration stored in `settings.json` → `customOAuthRegistrations` | The user (own Entra app, own Google Cloud project, or any standards-based OAuth server for IMAP/POP) | Only through the optional advanced settings. The UI shows the authorization, token and resource hosts that will receive requests and tokens before sign-in. |
| **Legacy** (password / app password) | `AuthenticationKind.Password` or `AppPassword` + `PasswordReference` | No OAuth client; secret in `ISecretStore` | Generic IMAP/POP3 and presets that still allow it (for example Gmail with app password). **Never** for Microsoft-hosted mailboxes (`outlook.office365.com`, Outlook.com): basic authentication is disabled there ([microsoft.md §10](microsoft.md#10-legacy-password--app-password-status-for-microsoft)). |

`AuthenticationKind.None` exists only for the mock provider. The application validator
(`src/MailMonitor.Application/Accounts/AccountValidator.cs`) rejects OAuth accounts without a `RegistrationId` and
Graph/Gmail API accounts without OAuth.

### 2.2 Developer registrations versus end-user registrations

| | Maintainers / release | Developers and testers | End users |
| --- | --- | --- | --- |
| Creates a registration | Yes: one Entra multi-tenant + personal app, one Google Cloud project with a Desktop client per deployment tier ([microsoft.md §3](microsoft.md#3-app-registration-microsoft-entra-admin-center---step-by-step), [google.md §5](google.md#5-google-cloud-project--consent-screen-google-auth-platform-setup-per-audience)) | Yes, their own development registration (dev tenant; Google project in Testing or Personal audience) | **No** (standard mode). Optional in advanced mode only. |
| How the client ID reaches the app | `oauth-providers.json` next to the executable, generated by the release pipeline from repository variables (`build/Build-Installer.ps1`, [releasing.md §2](../deployment/releasing.md); not committed) | `oauth-providers.local.json` in the configuration directory (never committed) | — |
| Verification burden | Microsoft publisher verification; Google brand + restricted-scope verification and probably an annual security assessment ([section 8](#8-what-cannot-be-avoided-by-design)) | None (test users only; Google Testing tokens expire after 7 days) | None |

Rules that always apply:

- **Client IDs are public identifiers**, not secrets. A Google Desktop-client "secret", where Google's installed-app
  model requires one, is non-confidential configuration and never a security control
  ([google.md §2.4](google.md#24-client-secret-of-desktop-clients)).
- **No confidential server secrets** in the application and **no intermediary cloud backend**: every flow runs in
  the desktop process and talks only to the identity provider and the mail resource.
- **Never reuse** Thunderbird, Outlook, PopMan or any other application's client IDs, secrets or redirect URIs.
  Thunderbird's registry is studied only as a technical reference ([microsoft.md §9.2](microsoft.md#92-thunderbird-provider-registry-technical-reference-only)).

## 3. OAuth provider registry

`IOAuthProviderRegistry` exposes the merged list of `OAuthProviderRegistration` entries, `Find(registrationId)` (case
insensitive) and `FindByEmailDomain(emailAddress)` (exact, case-insensitive match of the address's domain after
removing one trailing dot; first match in merge order wins; no subdomain or suffix matching). The implementation
(`OAuthProviderRegistry`) holds an immutable snapshot; `Reload(AppConfiguration)` rebuilds it after the configuration
is loaded or saved, and readers always see either the previous or the new complete snapshot.

### 3.1 Registration fields

| Field (JSON name) | Type | Meaning |
| --- | --- | --- |
| `id` | string | Registry identifier, `^[a-z0-9][a-z0-9._-]{0,63}$`. Built-ins: `microsoft`, `google`. |
| `displayName` | string | Shown in the UI (max. 100 characters). Advanced entries must identify the provider that receives requests. |
| `clientKind` | `"Msal"` \| `"NativeAppPkce"` | Flow implementation: MSAL.NET public client (WAM on Windows, system browser elsewhere) or the RFC 8252 native-app flow (system browser, loopback, PKCE S256). |
| `clientId` | string \| null | Public client identifier. `null` means the build has no registration for this provider: `IsConfigured` is false and sign-in is unavailable. |
| `clientSecret` | string \| null | Only for providers whose installed-app model requires a non-confidential secret (Google Desktop clients). Forbidden for `Msal`. |
| `authority` | string \| null | MSAL authority, e.g. `https://login.microsoftonline.com/common`. Required for `Msal`. |
| `tenant` | string \| null | Tenant restriction for organizational registrations (tenant GUID or verified domain). |
| `accountTypes` | `"Personal"` \| `"WorkOrSchool"` \| `"Both"` | Account types the registration accepts (default `Both`). |
| `authorizationEndpoint`, `tokenEndpoint` | https URL \| null | Required for `NativeAppPkce`; MSAL derives them from the authority. |
| `revocationEndpoint` | https URL \| null | RFC 7009 revocation endpoint where the provider has one (Google). |
| `redirectUris` | array of URI | Registered redirect URIs. Loopback URIs get an ephemeral port at runtime; the WAM broker URI may contain the placeholder `{clientId}`, which is substituted (and the URI dropped when no client ID is configured). |
| `resources` | array of resource | Token audiences of the registration (section 3.2). |
| `emailDomains` | array of string | Consumer domains mapped to this provider for detection (built-ins: `outlook.com`, `hotmail.com`, `live.com`, `msn.com`; `gmail.com`, `googlemail.com`). Hosted domains (Microsoft 365, Google Workspace) are detected by MX, not listed here. |
| `isBuiltIn` (not in files) | bool | Set by the loader: true only for embedded entries (including their client-identity overrides). |
| `isConfigured` (computed, never serialized) | bool | `clientId` is non-empty. |

### 3.2 Resources

One `OAuthResource` per token audience. A token issued for a resource is sent only to that resource's hosts and used
only for that resource's protocols.

| Field | Meaning |
| --- | --- |
| `id` | Registry-unique resource ID, e.g. `graph`, `outlook-imap`, `outlook-pop`, `gmail-api`, `gmail-imap-pop`. Copied into `AccessToken.ResourceId`. |
| `protocols` | `MailProtocol` names (`Imap`, `Pop3`, `MicrosoftGraph`, `GmailApi`; never `Mock`). Within one registration each protocol is served by at most one resource, so `FindResource(protocol)` is unambiguous. |
| `allowedHosts` | Exact lower-case DNS host names that may receive the token (section 6). |
| `scopes.readOnly`, `scopes.manage` | Scope sets for `AccessMode.ReadOnly` and `AccessMode.Manage` (`OAuthScopeSets.For(mode)`). |
| `requiresBroadScope` | True when the only available scope grants more than the protocol needs (Gmail IMAP/POP: `https://mail.google.com/`). Such a resource is offered only in advanced mode, behind an explicit broad-access warning, unless a release explicitly approves it ([ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)). |

Identity scopes are not part of the resource scope sets: MSAL always adds `openid profile offline_access`, and the
native-app flow adds `openid email` (Google) to bind the account by ID-token `sub`. Scope details and justifications:
[oauth-scope-inventory.md](../security/oauth-scope-inventory.md).

## 4. Registry sources and merge order

`OAuthRegistryLoader.Load` builds the registry from four layers, in this order:

| # | Layer | Location | May do | May not do |
| --- | --- | --- | --- | --- |
| 1 | Embedded built-ins | Resource `MailMonitor.Infrastructure.Resources.oauth-providers.json` | Define `microsoft` and `google` completely (endpoints, redirect URIs, resources, hosts, scopes, e-mail domains). **No client IDs.** | — |
| 2 | Release overrides | `oauth-providers.json` **next to the executable** (`AppPaths.ReleaseOAuthOverridesPath`) | Set `clientId`, `clientSecret`, `tenant` of existing built-in entries. | Add entries; change anything else. |
| 3 | Developer overrides | `oauth-providers.local.json` **in the configuration directory** (`AppPaths.LocalOAuthOverridesPath`; locations in [configuration.md §2](../architecture/configuration.md#2-file-locations)) | Same client-identity overrides as layer 2 (applied after it, so they win); additionally **add complete new entries** (`isBuiltIn = false`). | Change endpoints, hosts, scopes or redirect URIs of built-ins; redefine an existing ID. |
| 4 | User advanced registrations | `settings.json` → `customOAuthRegistrations` ([configuration.md §3.8](../architecture/configuration.md#38-advanced-oauth-registrations)) | Add complete new entries (always `isBuiltIn = false`). | Reuse any existing ID (case-insensitive). |

Merge rules:

- An override entry for a built-in that sets anything besides `clientId`, `clientSecret` and `tenant` is rejected as a
  whole. An override that would make the built-in invalid is discarded and the built-in stays usable.
- Invalid entries and invalid files are skipped with a logged warning (event IDs 3000–3004; IDs are logged only when
  they match the ID pattern, never secret values). Loading never fails because of a bad override file; a missing or
  corrupt embedded resource is a build defect and fails startup.
- Override files are strict JSON: **no comments**, no trailing commas, camelCase names, enum values by name only,
  maximum 1 MiB, the same ID at most once per file.
- `clientSecret` values in `settings.json` are never written back (the configuration store drops them on save). The
  Google Desktop secret of an advanced registration entered in Settings > Advanced is kept in the OS-protected secret
  store (`ISecretStore`, reference derived from the registration ID) and merged into the registry in memory only
  (`OAuthRegistrationStore`, [configuration.md §3.8](../architecture/configuration.md#38-advanced-oauth-registrations));
  a developer can still supply it through `oauth-providers.local.json`.

### 4.1 Example `oauth-providers.local.json`

All identifiers below are deliberately fake placeholders. The first two entries give the built-ins a developer client
identity; the third adds a hypothetical standards-based OAuth provider for IMAP and POP3 at an example domain.

```json
{
  "providers": [
    {
      "id": "microsoft",
      "clientId": "00000000-0000-0000-0000-000000000000"
    },
    {
      "id": "google",
      "clientId": "000000000000-placeholder.apps.googleusercontent.com",
      "clientSecret": "placeholder-not-a-real-secret"
    },
    {
      "id": "example-mail",
      "displayName": "Example Mail (developer test server)",
      "clientKind": "NativeAppPkce",
      "clientId": "placeholder-client-id",
      "accountTypes": "Personal",
      "authorizationEndpoint": "https://auth.example.net/oauth2/authorize",
      "tokenEndpoint": "https://auth.example.net/oauth2/token",
      "revocationEndpoint": "https://auth.example.net/oauth2/revoke",
      "redirectUris": [ "http://127.0.0.1" ],
      "resources": [
        {
          "id": "example-imap",
          "protocols": [ "Imap" ],
          "allowedHosts": [ "imap.example.net" ],
          "scopes": {
            "readOnly": [ "mail.read" ],
            "manage": [ "mail.read", "mail.modify" ]
          }
        },
        {
          "id": "example-pop",
          "protocols": [ "Pop3" ],
          "allowedHosts": [ "pop.example.net" ],
          "scopes": {
            "readOnly": [ "mail.read" ],
            "manage": [ "mail.read", "mail.modify" ]
          }
        }
      ],
      "emailDomains": [ "example.net" ]
    }
  ]
}
```

A release `oauth-providers.json` has the same shape but may contain only the first two kinds of entry.

## 5. Validation rules

`OAuthRegistrationValidator.Validate` runs on every materialized entry of every layer (including built-ins). An entry
is rejected when any rule fails:

| Area | Rule |
| --- | --- |
| Identity | `id` matches `^[a-z0-9][a-z0-9._-]{0,63}$`; `displayName` non-empty, ≤ 100 characters; `clientKind` defined; `accountTypes` is `Personal`, `WorkOrSchool` or both. |
| Client ID / tenant | `clientId`, if set, matches `^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$`; `tenant`, if set, matches `^[A-Za-z0-9][A-Za-z0-9.-]{0,255}$`. |
| Endpoints | `authority`, `authorizationEndpoint`, `tokenEndpoint`, `revocationEndpoint`: absolute **https** URLs with a host, no user info, no fragment. |
| Client kind | `Msal`: `authority` required, `clientSecret` forbidden. `NativeAppPkce`: `authorizationEndpoint` and `tokenEndpoint` required. |
| Redirect URIs | At least one; every URI is either an **http loopback** URI (`127.0.0.1`, `[::1]` or `localhost`, root path only, no query, fragment, user info or `..`) or, for `Msal` only, exactly `ms-appx-web://microsoft.aad.brokerplugin/{clientId}`. At least one loopback URI is mandatory. Custom schemes and https redirects are rejected. |
| Resources | At least one; IDs valid and unique; each names ≥ 1 protocol, none is `Mock`, no protocol served twice; `allowedHosts` non-empty and each a lower-case DNS name with ≥ 2 labels, ≤ 253 characters, **no wildcards, IP literals or ports**; both scope sets non-empty, each scope ≤ 512 characters without whitespace or control characters. |
| E-mail domains | Lower-case DNS names, no wildcards. |

Additional rules owned by the (planned) advanced-settings UI and sign-in flow, not by the validator:

- Before an advanced sign-in, show the display name, the authorization/token endpoint hosts and every allowed host,
  and require confirmation; changing an advanced registration's hosts or endpoints invalidates its stored grants.
- A custom authorization server must never obtain tokens that are sent to Microsoft or Google resource hosts unless
  its endpoints are the genuine Microsoft/Google ones (checklist T3). **Enforced by the loader** since Phase 3
  (`OAuthRegistrationValidator.ValidateAgainstBuiltIns`): a non-built-in entry (developer file or
  `customOAuthRegistrations`) whose resources list any allowed host of a built-in registration must have the same
  client kind and the same authorization and token hosts as that built-in; otherwise it is rejected (event 3000).
- `Msal` entries must use the authority `https://login.microsoftonline.com/<tenant>` (Entra global cloud, one path
  segment). Other clouds and B2C/ADFS authorities are rejected.
- The advanced-settings UI validates entries with `OAuthRegistrationInspector.ValidateCustom(candidate, registry)` (same
  rules as the loader plus identifier uniqueness) and shows `OAuthRegistrationInspector.DescribeRecipients(...)`
  (authorization host, token host, revocation host, resource hosts) before sign-in.
- Resources with `requiresBroadScope` are refused in standard mode unless explicitly approved for the release.

## 6. Token-audience guard

Goal: a token for one provider or audience is never sent to another (amendment; checklist T1–T3).

1. **Resource selection by protocol.** The token provider resolves the account's registration
   (`OAuthAccountSettings.RegistrationId`) and selects `registration.FindResource(account.Protocol)`. A protocol
   without a resource cannot obtain a token (`TokenAcquisitionException(NotConfigured)`). Scopes come from
   `resource.Scopes.For(account.AccessMode)`; they are never stored per account.
2. **Tokens carry their audience.** `AccessToken` records `ResourceId`, `ExpiresOnUtc` and `GrantedScopes`; its
   `ToString()` is redacted (`value=[REDACTED]`).
3. **Host check before sending.** Immediately before a bearer token is attached to an HTTP request or a SASL
   XOAUTH2/OAUTHBEARER exchange, the transport calls `TokenAudienceGuard.EnsureHostAllowed(resource, host)` with the
   resource whose ID equals `token.ResourceId` and the actual destination host. The host is allowed only if it equals
   one of `resource.AllowedHosts` **exactly** (case-insensitive) after trimming, removal of one trailing dot and
   IDN-to-ASCII normalization (STD3 rules). There is no wildcard or suffix matching; IP literals match only an
   identical listed address (the registry validator does not allow IP literals at all).
4. **Fail closed.** A mismatch throws `TokenAudienceViolationException` (message contains only the resource ID and the
   escaped host, never token material), nothing is sent, and the provider reports
   `MailProviderException(ProviderErrorCategory.Configuration)`.
5. **Separate tokens per resource.** Microsoft issues one audience per request: Graph tokens and `outlook.office.com`
   tokens (IMAP or POP) are acquired separately and are never interchangeable
   ([microsoft.md §5](microsoft.md#5-scopes-and-token-audience-separation)).

Limits of the current guard (documented, not hidden):

- The guard binds tokens to **hosts**, not to ports. Checklist T1 describes a stricter (protocol, host, port)
  binding. Protocol separation is achieved through per-protocol resources (`outlook-imap` vs `outlook-pop` carry
  different scopes), and the IMAP/POP providers connect only to the account's configured endpoint, but Gmail's
  `gmail-imap-pop` resource intentionally serves both `imap.gmail.com` and `pop.gmail.com` with one
  `https://mail.google.com/` token.
- Redirects: HTTP clients for Graph/Gmail must not follow redirects automatically with the `Authorization` header to
  other hosts ([ADR 0008](../adr/0008-typed-http-clients-for-graph-and-gmail.md)); each redirect target would have
  to pass the guard again.

## 7. Protocol and resource matrix

| Combination | Mode | Registration / resource | Read-only scopes | Manage scopes | Allowed hosts | Mechanism |
| --- | --- | --- | --- | --- | --- | --- |
| Microsoft Graph + OAuth (default for Microsoft) | Standard, Advanced | `microsoft` / `graph` | `https://graph.microsoft.com/Mail.Read` | `https://graph.microsoft.com/Mail.ReadWrite` | `graph.microsoft.com` | `Authorization: Bearer` |
| Microsoft IMAP + OAuth | Standard, Advanced | `microsoft` / `outlook-imap` | `https://outlook.office.com/IMAP.AccessAsUser.All` | same (full mailbox; read-only enforced locally) | `outlook.office365.com` | SASL XOAUTH2, port 993 implicit TLS |
| Microsoft POP3 + OAuth | Standard, Advanced | `microsoft` / `outlook-pop` | `https://outlook.office.com/POP.AccessAsUser.All` | same | `outlook.office365.com` | SASL XOAUTH2, port 995 implicit TLS |
| Microsoft password / app password | — | — | — | — | — | **Not offered** (basic authentication disabled by Microsoft) |
| Gmail API + OAuth (default for Google) | Standard, Advanced | `google` / `gmail-api` | `https://www.googleapis.com/auth/gmail.readonly` | `https://www.googleapis.com/auth/gmail.modify` | `gmail.googleapis.com` | `Authorization: Bearer` |
| Gmail IMAP/POP + OAuth | **Advanced only** (proposed, [ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)); broad-access warning | `google` (or the user's own Google registration) / `gmail-imap-pop` (`requiresBroadScope`) | `https://mail.google.com/` | same | `imap.gmail.com`, `pop.gmail.com` | SASL XOAUTH2 (993 / 995 implicit TLS) |
| Gmail IMAP/POP + app password | Legacy | — | — | — | — | IMAP `LOGIN`/`AUTHENTICATE PLAIN`, POP `USER`/`PASS`/`AUTH PLAIN` over TLS ([gmail.md §6](../providers/gmail.md#6-app-passwords-legacy-mode)) |
| Generic IMAP/POP3 + password / app password | Legacy (the normal mode for generic servers) | — | — | — | — | Server-advertised SASL or `LOGIN`, only after TLS ([ADR 0016](../adr/0016-no-plaintext-protocols.md)) |
| Generic IMAP/POP3 + OAuth | Advanced (or a developer/release registry entry) | custom / per-protocol resource | provider-defined | provider-defined | the user-confirmed IMAP/POP hosts | SASL XOAUTH2 or OAUTHBEARER where the server advertises it |
| Mock | — | — | — | — | — | No credentials (`AuthenticationKind.None`) |

For every Microsoft and Google combination, MSAL or the native-app flow adds the identity scopes listed in
[section 3.2](#32-resources). Read-only accounts reject write operations locally for every combination; for IMAP/POP
OAuth this is the **only** protection because the scopes are full-mailbox (threat model RR-3).

## 8. What cannot be avoided by design

The application removes all registration work from end users in standard mode, but some steps belong to the identity
provider, the tenant or the maintainers and cannot be engineered away. They are documented in help texts and error
messages.

### 8.1 Microsoft

| Who | Requirement | Reference |
| --- | --- | --- |
| End user | Consent screen on first sign-in (and again for the read-only → management upgrade). | [microsoft.md §6](microsoft.md#6-what-end-users-and-tenants-must-do-cannot-be-avoided-by-mailmonitor) |
| Tenant admin | Admin consent when the tenant disables or restricts user consent (AADSTS65001 / 90094 / 90095), user assignment (AADSTS50105), Conditional Access (MFA, compliant device, location, sign-in frequency, token protection). | same |
| Tenant admin / user | IMAP/POP must be enabled for the mailbox (Exchange Online security defaults disable them; Outlook.com has both **off by default** and the user must switch them on before IMAP/POP + OAuth works). Not needed for Graph. | same; [microsoft-graph.md §9](../providers/microsoft-graph.md#9-alternative-outlook-imap--pop3-with-oauth-xoauth2) |
| User on macOS/Linux (v1) | Policies that require a broker-held device identity (token protection, compliant device) cannot be met because brokers are off in v1 (proposed, [ADR 0006](../adr/0006-authentication-architecture.md) item 8). | [microsoft.md §4.2](microsoft.md#42-non-windows) |
| Maintainers | Entra registration from a work/school account, publisher verification (Microsoft AI Cloud Partner Program account, verified publisher domain). Until then, other tenants may show "unverified" or block consent. | [microsoft.md §6.1](microsoft.md#61-publisher-verification-release-prerequisite) |

### 8.2 Google

| Who | Requirement | Reference |
| --- | --- | --- |
| End user | Google consent screen with granular checkboxes; the Gmail permission must stay checked. The `gmail.modify` consent text mentions sending mail although the application never sends; the application explains this before the management upgrade. | [google.md §4](google.md#4-scopes-per-permission-profile), [§5.4](google.md#54-what-the-end-user-cannot-avoid-document-in-uihelp) |
| End user | Re-authorization after a Google password change (Gmail-scoped refresh tokens are invalidated), after time-limited access expires, or after six months of inactivity. | [google.md §5.4](google.md#54-what-the-end-user-cannot-avoid-document-in-uihelp) |
| Workspace admin | May block or restrict the app or the Gmail service; the user must request approval (admin marks the app "Trusted"). | [google.md §5.5](google.md#55-google-workspace-admin-controls) |
| Maintainers | `gmail.readonly` and `gmail.modify` are **restricted** scopes: brand verification, restricted-scope verification (demo video, justification, privacy policy, Limited Use), and probably an annual CASA security assessment. Until verification completes, users see "Google hasn't verified this app" and the project is capped at 100 lifetime users. | [google.md §5.3](google.md#53-public-release-standard-mode-app-owned-client) |
| Developers | Testing-mode projects: refresh tokens expire after 7 days for test users; at most 100 test users. | [google.md §5.1](google.md#51-audiencepublishing-matrix) |
| Advanced-mode users | Their own Google Cloud project (recommended "Personal" audience), Gmail API enabled, Desktop client created; for IMAP/POP + OAuth they accept the full-mailbox scope. | [google.md §9](google.md#9-auth-modes-amendment-applied-to-google) |
| Legacy-mode users | App passwords require 2-Step Verification and are unavailable for security-key-only 2SV, Advanced Protection and many work/school accounts. | [gmail.md §6](../providers/gmail.md#6-app-passwords-legacy-mode) |

## 9. Token storage and lifecycle

| Item | Where it lives | Notes |
| --- | --- | --- |
| Microsoft refresh/access tokens | MSAL token cache persisted through `MsalCacheHelper` with MSAL.Extensions `Storage` (DPAPI on Windows, Keychain on macOS, libsecret on Linux), one cache per client registration; with WAM the refresh tokens stay in the Windows broker | Never extracted from MSAL. Fail closed: no unprotected-file fallback ([ADR 0005](../adr/0005-secret-storage.md)). |
| Google and advanced-provider refresh tokens | `ISecretStore` (same OS-protected storage), one secret per account grant | The newest refresh token replaces the old one atomically. Google's `FileDataStore` is never used. |
| Access tokens | Memory only | Refreshed silently before expiry; refreshes are serialized per account (single flight). |
| Provider identity | `settings.json` → `authentication.oAuth.providerAccountId` | `HomeAccountId.Identifier` or Google `sub`; an identifier, not a secret. |
| Client IDs / Google Desktop secret | Registry layers ([section 4](#4-registry-sources-and-merge-order)) | Public / non-confidential configuration. |

Lifecycle rules:

- **Silent first.** `IAccessTokenProvider.GetTokenSilentAsync(account)` is the only token path for providers and
  background sync. It throws `TokenAcquisitionException` with `TokenFailureKind` (`InteractionRequired`,
  `ConsentRequired`, `PolicyBlocked`, `Revoked`, `NotConfigured`, `Network`, `Cancelled`, `Unknown`); the sync
  coordinator maps these to `AuthenticationStatus` and stops polling the account until the user acts. No retry loops
  on `invalid_grant` / `MsalUiRequiredException`.
- **Interactive only on user action.** `SignInInteractiveAsync(OAuthSignInRequest)` takes the registration ID,
  protocol, access mode, optional login hint and parent window handle (required for WAM).
- **Escalation is explicit.** Read-only → management runs a new interactive authorization with the management scope
  set (Google installed apps have no incremental authorization).
- **Disconnect.** `SignOutAsync(account)` removes the account's tokens locally. Microsoft: `RemoveAsync` on the MSAL
  account (Microsoft offers no RFC 7009 revocation for public clients; the user can revoke consent in the account or
  My Apps portal). Google: `POST https://oauth2.googleapis.com/revoke` **only** on explicit "Disconnect" or "Remove
  account", with a warning when another configured account shares the same Google `sub` and project, because Google
  revokes the whole user × project grant ([google.md §2.5](google.md#25-refresh-and-revoke)). Account removal also
  deletes the account's secrets ([ADR 0005](../adr/0005-secret-storage.md) item 7).

## 10. Missing registrations and degradation

A build without a production registration still works:

| Situation | Behaviour |
| --- | --- |
| Built-in entry has no `clientId` (`IsConfigured == false`) | The account wizard's sign-in page does not offer a sign-in button for that registration; it explains that this build contains no application registration (client ID) for the provider and links to Settings > Advanced: OAuth registrations, where the user can add one ([developer-setup.md](developer-setup.md)). Password/app-password IMAP and POP3 stay available. Token requests fail with `TokenFailureKind.NotConfigured`; affected existing accounts report `ProviderErrorCategory.Configuration` without retry. |
| Generic IMAP/POP3 with password or app password | Unaffected. |
| Mock provider, unit and integration tests | Unaffected: tests use synthetic data, NSubstitute fakes of `IAccessTokenProvider`/`IOAuthProviderRegistry`, and scripted transcripts ([ADR 0010](../adr/0010-testing-strategy.md)). |
| Developer wants real sign-in | Adds a client ID through `oauth-providers.local.json` ([section 4.1](#41-example-oauth-providerslocaljson)). |
| Override file invalid | Ignored with a logged reason; the built-in entries remain (unconfigured). |

## 11. Open items

| Item | Owner / phase |
| --- | --- |
| DPoP-bound Google refresh tokens (the Google flow itself is decided: D3 = own registry-driven RFC 6749/7636/8252 engine in `MailMonitor.Authentication.Google`, no `Google.Apis.Auth`; see [dependencies.md](../architecture/dependencies.md) D3) | Later ([ADR 0006](../adr/0006-authentication-architecture.md) item 12) |
| Gmail IMAP/POP + OAuth restricted to advanced mode | Owner approval ([ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)) |
| macOS/Linux brokers off in v1 | Owner approval ([ADR 0006](../adr/0006-authentication-architecture.md) item 8) |
| ~~Enforce `requiresBroadScope` → advanced-only at sign-in~~ Done: `OAuthSignInService` offers a broad-scope resource only for Advanced-mode registrations, and the wizard requires an explicit full-mailbox confirmation before sign-in (`AccountWizardViewModel`) | Done (2026-12-13) |
| ~~Persistent storage for an advanced registration's Google Desktop secret~~ Done without a schema change: the secret lives in `ISecretStore` under a reference derived from the registration ID (`OAuthRegistrationStore`) | Done (2026-12-13) |
| Port-level binding of tokens (checklist T1) beyond the host-level guard | Phase 2–4 transport implementations |
| Production registrations, Microsoft publisher verification, Google verification | Maintainers (external blocker) |

## 12. Token service implementation (Phase 3)

`OAuthTokenService` (`src/MailMonitor.Authentication/OAuthTokenService.cs`) is the application's `IAccessTokenProvider`
(registered by `services.AddMailMonitorAuthentication()`). For every call it:

1. requires `AuthenticationKind.OAuth2` with a `RegistrationId`, resolves the registration in `IOAuthProviderRegistry`,
   and fails with `NotConfigured` when the registration is missing, has no client ID (`IsConfigured == false`; the
   message names both fixes: a release build with the application's own registration, or Advanced mode with an own
   client ID per [developer-setup.md](developer-setup.md)), has no resource for the protocol, or no
   `IOAuthProviderClient` handles its `ClientKind`;
2. selects the resource with `FindResource(protocol)` and the scopes with `Scopes.For(accessMode)` — exactly the
   registry's list — and refuses the set (`NotConfigured`) when `OAuthScopePolicy` finds a scope the application never
   needs (`Mail.Send`, `SMTP.Send`, `gmail.send`, `gmail.compose`, any `/.default`) or no resource scope at all;
3. requires a bound `ProviderAccountId` for silent acquisition (`InteractionRequired` otherwise);
4. serializes token operations per `AccountId` (one `SemaphoreSlim` per account: single-flight refresh; different
   accounts run in parallel) and interactive sign-ins globally (one provider UI at a time);
5. verifies the returned `AccessToken.ResourceId` equals the selected resource ID and that the token is not expired;
   otherwise the token is discarded (`Unknown`);
6. on interactive sign-in, rejects a result whose provider identity differs from
   `OAuthSignInRequest.ExpectedProviderAccountId` (new init-only property; null for new accounts, where the caller must
   reject an identity already bound to another account).

Provider clients implement `IOAuthProviderClient` (`CanHandle`, `GetTokenSilentAsync`, `SignInInteractiveAsync`,
`SignOutAsync`) and are registered with
`services.TryAddEnumerable(ServiceDescriptor.Singleton<IOAuthProviderClient, TClient>())`. They receive prepared
`OAuthTokenRequest` / `OAuthProviderSignInRequest` objects (resource, access mode, scopes, login hint, parent window,
expected identity). Event IDs: 4000–4099 token service, 4100–4199 Microsoft.
