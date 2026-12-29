# Google OAuth for MailMonitor (Desktop / Installed App)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: research baseline, verified against primary sources on 2026-12-09 unless marked **UNVERIFIED**. Implementation (`src/MailMonitor.Authentication.Google`, 2026-12-13): see [§11](#11-implementation-mailmonitorauthenticationgoogle); unit-tested with fakes only, **no live Google flow has been run**.
Scope: Google identity and authorization for Gmail / Google Workspace accounts. Gmail data access (API, IMAP, POP) is covered in [`docs/providers/gmail.md`](../providers/gmail.md).

Binding inputs: `Instructions.MD` §7.2 (Gmail), §10 (least privilege), §11 (secure credential storage), §13 (migration: fresh OAuth, never reuse PopMan credentials), plus the OAuth amendment (provider registry, three auth modes, no intermediary backend).

---

## 1. Summary for implementers

| Decision | Value | Source |
|---|---|---|
| Client type | Google Cloud OAuth client of type **Desktop app** (public client) | [native-app] |
| Flow | Authorization Code + **PKCE S256**, system browser, loopback redirect | [native-app] |
| Redirect URI | `http://127.0.0.1:{ephemeral-port}/` (IPv4 loopback literal). `http://[::1]:{port}` also allowed. `localhost` allowed but "may cause issues with client firewalls". | [native-app] |
| Custom URI schemes | Not used. Google: "Custom URI schemes are no longer supported due to the risk of app impersonation." | [native-app] |
| OOB / copy-paste code | Not used; Google: no longer supported. | [native-app] |
| Embedded WebView | Prohibited ("must not direct a Google OAuth 2.0 authorization request to an embedded user-agent"). | [policies] |
| Authorization endpoint | `https://accounts.google.com/o/oauth2/v2/auth` | [native-app], [discovery] |
| Token endpoint | `https://oauth2.googleapis.com/token` | [native-app], [discovery] |
| Revocation endpoint | `https://oauth2.googleapis.com/revoke` | [native-app], [discovery] |
| UserInfo endpoint | `https://openidconnect.googleapis.com/v1/userinfo` | [discovery] |
| Issuer / JWKS | `https://accounts.google.com` / `https://www.googleapis.com/oauth2/v3/certs` | [discovery] |
| PKCE methods advertised | `plain`, `S256` (use S256 only; `plain` is the server default if `code_challenge_method` is omitted, so always send it) | [discovery], [native-app] |
| Incremental authorization | **Not supported for installed apps.** Switching permission profile = new full authorization flow requesting the complete target scope set. | [native-app], [oidc] |
| Account identity key | ID token `sub` (never `email`) | [oidc] |
| Recommended .NET approach | Own small standards-based OAuth client in `MailMonitor.Auth` shared by all providers (see §6); `Google.Apis.Auth` acceptable only behind the auth abstraction with a custom `IDataStore` | §6 |

Endpoints above were read from the live discovery document `https://accounts.google.com/.well-known/openid-configuration` on 2026-12-09. The app should hard-code them in the provider registry (standard mode) and **not** fetch discovery at runtime for the standard profile, to avoid endpoint substitution; advanced mode may allow explicit user override (see §9).

---

## 2. Authorization request (desktop)

### 2.1 Parameters

| Parameter | Value used by MailMonitor | Notes / source |
|---|---|---|
| `client_id` | From provider registry (standard: app-owned; advanced: user-supplied) | |
| `redirect_uri` | `http://127.0.0.1:{port}/` with the port of the listener actually bound | [native-app] |
| `response_type` | `code` | [native-app] |
| `scope` | Profile scope set from §4 (space-delimited), always includes `openid email` | [oidc] |
| `code_challenge` / `code_challenge_method` | BASE64URL(SHA256(verifier)) / `S256` | [native-app]: "Always use PKCE" |
| `state` | 128-bit+ CSPRNG value, bound to the pending flow; mismatch = abort | [native-app]: state "Recommended", client "must prevent CSRF" |
| `nonce` | CSPRNG value; verify against `id_token.nonce` | [oidc] lists `nonce` as required for OIDC auth requests |
| `login_hint` | Account email or stored `sub` when re-authorizing an existing account | [native-app], [oidc] |
| `prompt` | `select_account` for "add account"; `consent` only when a new refresh token is required (e.g. profile change, lost refresh token, invalid_grant recovery) | [oidc] defines `none`, `consent`, `select_account` |
| `access_type` | **Always send `offline`.** Google's guides conflict: the native-app guide says "refresh tokens are always returned for installed applications" [native-app], but the OIDC guide (whose request shape MailMonitor uses: `openid email` + API scopes) says "the client does not receive a refresh token unless a value of `offline` is specified" and "you can only obtain a refresh token the first time that you perform the code exchange flow" [oidc]. Sending `offline` satisfies both. A missing `refresh_token` is still an error state (retry with `prompt=consent`, §10). | [native-app], [oidc] |
| `include_granted_scopes` | **Do not send.** OIDC guide: "Note that you cannot do incremental authorization with the Installed App flow." Native-app guide: "Incremental authorization is not supported for installed apps or devices." | [oidc], [native-app] |
| `hd` | Optional UX hint only for Workspace domains; never an access-control mechanism ("Don't rely on this UI optimization to control who can access your app") | [oidc] |

### 2.2 Loopback listener requirements

- Bind **only** to `IPAddress.Loopback` (127.0.0.1) and optionally `IPAddress.IPv6Loopback`; never `0.0.0.0` or `+`. On Windows, `HttpListener` with a `http://127.0.0.1:port/` prefix does not require URL ACL for loopback when running as the current user in practice; **UNVERIFIED** for all Windows configurations — prefer a minimal `TcpListener`/Kestrel-free socket handler to avoid HTTP.sys ACL issues.
- Bind first, then build the redirect URI from the bound port (avoid the bind/choose race documented in `Google.Apis.Auth` `LocalServerCodeReceiver`).
- Accept exactly one request on the redirect path; reject anything else; enforce a timeout (e.g. 5 min) and cancellation from UI.
- Validate `state` before using `code`. Handle `error=access_denied` (user cancelled) and other `error` values.
- **Mix-up defense (RFC 9207):** Google's discovery document advertises `"authorization_response_iss_parameter_supported": true` [discovery]. Per RFC 9207 §2.4, a client that knows the AS supports it must check the `iss` callback parameter: compare it (exact string) with the registry entry's expected issuer (`https://accounts.google.com`) **and** reject the response if `iss` is missing [rfc9207]. This matters because MailMonitor runs one loopback receiver for several providers and advanced-mode custom endpoints. The pending-flow record stores `{state, expectedIssuer, registryEntryId, codeVerifier, nonce}`. A mismatch aborts the flow without a token request. **UNVERIFIED by observation:** whether Google actually appends `iss` to loopback redirects of Desktop clients (no live flow was run). Confirm in developer testing before enabling "reject if missing" by default. The registry entry carries a `RequireIssParameter` flag.
- Respond with a static HTML page that contains no token/code and tells the user to return to the app. Close the listener immediately.

### 2.3 Token exchange

`POST https://oauth2.googleapis.com/token` (form-encoded): `code`, `client_id`, `client_secret` (see §2.4), `code_verifier`, `grant_type=authorization_code`, `redirect_uri` (identical string). [native-app]

Response fields to process [native-app]:

| Field | Handling |
|---|---|
| `access_token`, `expires_in` | Memory only (never persisted, never logged). Refresh ~5 min before expiry. |
| `refresh_token` | Persist only in the OS secret store (§7). |
| `scope` | **Must be parsed and compared** with requested scopes. "The scopes of access granted by the access_token expressed as a list of space-delimited, case-sensitive strings." Users may uncheck scopes on the granular consent screen. |
| `id_token` | Present when `openid`/`email`/`profile` requested. Parse `sub`, `email`, `email_verified`, `hd`, verify `iss` ∈ {`https://accounts.google.com`, `accounts.google.com`}, `aud` == client_id, `nonce`, `exp`. Received directly over TLS from the token endpoint, so signature validation is optional per Google [oidc]; validating against JWKS is still recommended. |
| `refresh_token_expires_in` | Only present when the user granted **time-based access**. Store the expiry and surface it in the UI. [native-app] |
| `token_type` | `Bearer` |

### 2.4 Client secret of Desktop clients

- Google: installed apps get "a client ID and, in some cases, a client secret, which you embed in the source code of your application. (In this context, the client secret is obviously not treated as a secret.)" [oauth2-overview] and "Desktop apps are public clients and cannot keep secrets confidential." [native-app]
- The token-exchange table lists `client_secret` as **Optional** [native-app]. The Manage OAuth Clients page says public clients (native and JavaScript apps) "cannot securely store secrets, as they reside on user devices and as such do not use client secrets" [clients]. This is more evidence for a secret-less exchange, but it is still **UNVERIFIED** in practice: no live exchange without a secret was run, and historically Google required the secret. The live discovery document lists only `client_secret_post` and `client_secret_basic` under `token_endpoint_auth_methods_supported` (no `none`) [discovery]. Implementation: the registry entry has an optional `ClientSecret`; send it if present.
- Console behavior (2025+): the full secret is viewable/downloadable **only once at creation**; afterwards only the last 4 chars; max 2 secrets per client; rotation = add, ship, disable old, delete. [clients]
- Release builds embed the client ID and (if used) desktop secret as **non-confidential configuration**, not in source control (§8). Treat them as public identifiers; security must not depend on them (Instructions.MD §7.2).
- OAuth clients inactive for 6 months are auto-deleted (email warning 30 days ahead; usually recoverable ≥30 days). [clients], [policies]

### 2.5 Refresh and revoke

- Refresh: `POST /token` with `grant_type=refresh_token`, `refresh_token`, `client_id`, (`client_secret`). Response may contain a new `scope` – re-check it.
- Revocation scope (critical). Google: "Revocation removes all OAuth 2.0 scopes previously granted to a project, invalidating any issued access or refresh tokens for all clients registered under that project." Also: "it might take some time before the revocation has full effect." [native-app] The grant is per **Google user × Cloud project**, not per token or per client. Revoking any one token therefore kills:
  - every other refresh/access token MailMonitor holds for that Google user under that project, including a token obtained a moment ago;
  - tokens of every other OAuth client in the same project (for example other platform clients, if they share the project).
- Rules that follow:
  - Call `/revoke` **only** for an explicit user action: "Remove account" / "Disconnect Google access". Send `POST https://oauth2.googleapis.com/revoke` with `token=<refresh_token>` (form-encoded), then delete from the secret store. Warn the user in the UI if another stored MailMonitor account record has the same `sub` and the same registry entry/project, because it is revoked too.
  - **Never** revoke as part of re-consent, re-authorization, a profile switch or "add same account again". Overwrite the stored refresh token instead. Google caps tokens at 100 per account per client and silently invalidates the oldest [oauth2-overview], so superseded tokens age out.
  - Do not revoke on error paths during an add-account flow (for example a rejected `sub` or missing identity scope). Discard the received tokens locally instead.
- DPoP (optional, recommended by Google [native-app]):
  - Only the **refresh token** is DPoP-bound: "the refresh token Google returns will be DPoP-bound to your key, but access tokens won't be DPoP bound". `token_type` "is always `Bearer`, even when DPoP is used". Gmail API / IMAP / POP calls are therefore unchanged.
  - Once used, every token-endpoint request needs a fresh ES256 DPoP proof JWT ("generate a new, unique DPoP proof JWT for each request to the token endpoint"). That includes every refresh, and a refresh with a missing or wrong-key proof fails with HTTP 400 / `invalid_dpop_proof`.
  - For the **code exchange**, `jti` must be `BASE64URL(SHA256(authorization_code))`. For refresh it is a unique per-request ID.
  - The server returns a `DPoP-Nonce` header that must be cached and echoed in the `nonce` claim (required on refresh).
  - Google recommends keeping the private key non-exportable ("TPMs, Secure Enclaves, or other hardware-backed keystores"). Losing the key means `ReauthRequired`.
  - The live discovery document did **not** advertise `dpop_signing_alg_values_supported` on 2026-12-09 [discovery].
  - Out of scope for v1. When adopted, it needs per-OS hardware-backed key storage in `ISecretStore` (CNG/TPM on Windows, Secure Enclave on macOS; Linux has no uniform equivalent, so it stays **UNVERIFIED**).
- Cross-Account Protection (RISC) is server-side push; not applicable without a backend (spec forbids intermediary cloud backend). [native-app]

---

## 3. Identity & account association

- Identify the account with `sub` from the ID token; store `email` as display/IMAP username only. "Always use the sub field as it is unique to a Google Account even if the user changes their email address." [oidc]
- After authorization for an **existing** account (re-auth), require `sub` == stored `sub`; otherwise reject (user picked a different Google account in the browser) and do not overwrite tokens.
- For Gmail API, cross-check `users.getProfile.emailAddress` with the ID token email on first sync.
- `hd` claim absent ⇒ consumer account; present ⇒ Workspace domain. Use for UX/diagnostics only.
- Token-to-audience binding (amendment): each stored grant record = `{providerId: google, registryEntryId, clientId, sub, grantedScopes[], protocol(s) allowed}`. A Google access token may be attached **only** to requests whose host is in the allow-list derived from granted scopes:

| Granted scope | Allowed destinations |
|---|---|
| `gmail.readonly` / `gmail.modify` (or the granular `gmail.messages.*` / `gmail.labels.*` scopes, §4) | `https://gmail.googleapis.com/` (REST root, including the batch endpoint `https://gmail.googleapis.com/batch`) |
| `https://mail.google.com/` | above + `imap.gmail.com:993`, `pop.gmail.com:995` (XOAUTH2 over implicit TLS) |

Batch URI: the live Gmail discovery document (revision `20261201`) has `rootUrl` `https://gmail.googleapis.com/` and `batchPath` `batch` [gmail-discovery]. The generated .NET client hard-codes `BatchUri = "https://gmail.googleapis.com/batch"` [dotnet-gmail-cs]. The `/batch/api_name/api_version` form in Google's batch guide is a generic pattern. Match host and path prefix from the discovery values, not from `/batch/gmail/v1`.
| `openid email` | `https://openidconnect.googleapis.com/v1/userinfo` |
| (any) | `https://oauth2.googleapis.com/token`, `/revoke` (refresh token / revoke only) |

Never send a Google token to a user-configured generic IMAP/POP host, Microsoft endpoints, or any host not in the list, even if the user mis-configures the account.

---

## 4. Scopes per permission profile

Classifications from the Gmail scope table [gmail-scopes] and Restricted Scopes list [restricted]:

| Scope | Class | Notes |
|---|---|---|
| `openid`, `email` (OIDC) | non-sensitive | identity; with only name/email/profile scopes the app is exempt from the testing 7-day expiry [audience] |
| `https://www.googleapis.com/auth/gmail.readonly` | **Restricted** | "View your email messages and settings." |
| `https://www.googleapis.com/auth/gmail.modify` | **Restricted** | Scope-table/consent description: "**Read, compose, and send** emails from your Gmail account. This scope does not allow immediate, permanent deletion of threads and messages, …" [gmail-scopes]; same text in discovery [gmail-discovery]. The **consent screen will tell users MailMonitor can send mail**, which conflicts with the spec's no-send rule (MailMonitor still never calls send; local enforcement). |
| `https://www.googleapis.com/auth/gmail.metadata` | **Restricted** | labels+headers, no body; `q` unsupported; `format=full/raw` unsupported [gmail-format], [gmail-list] |
| `https://www.googleapis.com/auth/gmail.labels` | non-sensitive | label CRUD only, no message access |
| `https://mail.google.com/` | **Restricted** | full access incl. permanent delete; "includes any use of IMAP, SMTP, and POP3" [restricted]; Google: only request if you must permanently delete bypassing trash [gmail-scopes] |
| `gmail.send`, `gmail.compose`, `gmail.insert`, `gmail.settings.*` | sensitive/restricted | **never requested** (spec: no send) |

Note: `https://www.googleapis.com/auth/gmail.modify.restricted` appears in the `messages.modify` / `messages.batchModify` descriptions only for administrators using a **service account with domain-wide delegation** ("…to impersonate users with the `…gmail.modify.restricted` scope") [gmail-discovery], [gmail-modify]. It is not in the discovery scope list. Not applicable to MailMonitor; do not use.

### Granular Gmail scopes (new; classification UNVERIFIED)

The live Gmail discovery document (revision `20261201`) [gmail-discovery] and `Google.Apis.Gmail.v1` 1.79.0.4352 define scopes that are **absent** from the public scope table [gmail-scopes] and the restricted-scopes list [restricted]. Their sensitive/restricted classification and verification treatment are therefore **UNVERIFIED**. The descriptions below are the discovery texts, which are presumably the consent-screen strings (**UNVERIFIED**).

| Scope (`https://www.googleapis.com/auth/…`) | Discovery description |
|---|---|
| `gmail.messages.readonly` | "Read your emails" |
| `gmail.messages.modify` | "Update but not delete your emails" |
| `gmail.messages.delete` | "Permanently delete all your emails" |
| `gmail.messages` | "Read, update, and permanently delete all your emails" |
| `gmail.labels.readonly` | "Read your email labels" |
| `gmail.labels.create` | "Create new email labels" |
| `gmail.drafts`, `gmail.drafts.readonly`, `gmail.drafts.create` | drafts (not used) |
| `gmail.send.self` | "Send email to yourself" (not used) |
| `gmail.settings.filters`, `gmail.settings.filters.readonly` | filters (not used) |

Method → accepted scopes, from discovery (relevant subset):

| Method | Accepted scopes |
|---|---|
| `users.getProfile` | `mail.google.com`, `gmail.compose`, `gmail.metadata`, `gmail.modify`, `gmail.readonly`. **No granular scope.** |
| `messages.list`, `messages.get`, `history.list` | `mail.google.com`, `gmail.messages`, `gmail.messages.readonly`, `gmail.metadata`, `gmail.modify`, `gmail.readonly` (plus add-on scopes on `get`) |
| `messages.modify`, `messages.batchModify` | `mail.google.com`, `gmail.messages`, `gmail.messages.delete`, `gmail.messages.modify`, `gmail.modify` |
| `messages.trash`, `messages.untrash`, `threads.trash` | `mail.google.com`, `gmail.messages`, `gmail.messages.delete`, `gmail.modify`. **Not** `gmail.messages.modify`. |
| `messages.delete`, `messages.batchDelete` | `mail.google.com`, `gmail.messages`, `gmail.messages.delete` |
| `labels.list`, `labels.get` | `mail.google.com`, `gmail.labels`, `gmail.labels.readonly`, `gmail.metadata`, `gmail.modify`, `gmail.readonly` |
| `settings.getImap`, `settings.getPop` | `mail.google.com`, `gmail.modify`, `gmail.readonly`, `gmail.settings.basic` |

Evaluation for MailMonitor:

- **Read-only candidate:** `gmail.messages.readonly` + `gmail.labels.readonly` instead of `gmail.readonly`. It covers list, get, history and labels. It does **not** cover `users.getProfile`, so sync must take the initial `historyId` from the newest message's `historyId` (sync-guide alternative, see gmail.md §3.2) and cannot read IMAP/POP settings. Whether `format=raw`/`full` is allowed under `gmail.messages.readonly` is **UNVERIFIED**.
- **Manage candidate:** `gmail.messages.readonly` + `gmail.messages.modify` + `gmail.labels.readonly`. This avoids the "send" wording of `gmail.modify` and any permanent-delete wording. It cannot call `messages.trash`. Trashing would have to rely on `modify` adding the `TRASH` label, and its equivalence to `trash` is **UNVERIFIED** (gmail.md open item). The alternatives are worse: `gmail.messages.delete` / `gmail.messages` both grant **permanent delete** and must not be requested.
- **Decision for v1:** keep `gmail.readonly` / `gmail.modify` as the documented baseline (their classification is documented). Track the granular profiles as **candidates** (`GmailApi.ReadOnly.Granular`, `GmailApi.Manage.Granular`). Adopt them only after (a) Google documents their classification and verification treatment, and (b) a developer test confirms `modify`+`TRASH` and `format=raw` behavior.

### Profiles

| MailMonitor profile | Protocol | Scopes requested | Restricted? |
|---|---|---|---|
| `GmailApi.ReadOnly` | Gmail API | `openid email https://www.googleapis.com/auth/gmail.readonly` | yes |
| `GmailApi.Manage` | Gmail API | `openid email https://www.googleapis.com/auth/gmail.modify` | yes |
| `GmailImapPop.OAuth` | IMAP / POP XOAUTH2 | `openid email https://mail.google.com/` | yes (broadest) |
| `GmailImapPop.AppPassword` | IMAP / POP LOGIN/PLAIN | none (app password in secret store) | n/a |

`gmail.modify` is a superset of read for our purposes; do not request `readonly` + `modify` together. `gmail.metadata` is not used: it is equally restricted, gives no verification benefit and prevents previews/`q` filters.

### Granted-scope evaluation (granular consent)

Users may uncheck individual scopes [native-app], [granular]. After every token response:

| Granted set | Result |
|---|---|
| contains target Gmail scope | OK |
| `Manage` requested, only `gmail.readonly` granted | **UNVERIFIED** whether consent screen allows this (different scopes) — treat generically: degrade to read-only only after explicit user confirmation, else re-prompt |
| no Gmail scope granted | account state `ConsentIncomplete`; UI: "Gmail access was not granted"; offer retry with `prompt=consent` |
| `openid`/`email` missing | Cannot bind identity ⇒ reject the grant, **discard** the tokens locally (do not revoke: revocation is project-wide for that user and would also kill an existing stored grant, §2.5), explain |

Policy constraints on asking for scopes [policies]:

- "Where possible, you must ask for scopes in context with incremental authorization and provide a justification to the user before you request authorization."
- "If a user doesn't grant a requested scope, you may only request a new authorization after the user clearly indicates an intent to use the feature or functionality provided by the scope." The app must also disable that functionality and "not make any related API calls that will fail".

Reconciliation, since installed apps have no incremental authorization [native-app]:

- Default to the least-privileged profile (`GmailApi.ReadOnly`) at account creation.
- Offer management actions (trash, mark read, label) as an explicit **"Enable mail management"** step. That step shows an in-app justification screen (what the extra permission does, that the consent screen will mention sending although MailMonitor never sends, and that permanent delete is not requested), then runs a new full flow for the Manage scope set. This is the installed-app equivalent of "in context".
- If the user declines or unchecks the scope, keep the account read-only, hide or disable management actions, and do not re-prompt automatically. Re-prompt only when the user explicitly clicks "Enable mail management" again.

Switching profile:

- **Upgrade** (ReadOnly → Manage): run a **new full flow** with the complete new scope set and `login_hint=<email>`, `prompt=consent`, `access_type=offline`. Verify `sub` and the granted `scope`. Then atomically **overwrite** the stored refresh token. **Do not revoke the old token:** revocation invalidates the whole user×project grant including the new token [native-app] (§2.5). The superseded token ages out under the 100-token limit.
- **Downgrade** (Manage → ReadOnly): local enforcement switches immediately. Because the grant is per user×project, a new flow requesting only `gmail.readonly` probably does not remove the previously granted `gmail.modify` from the grant (**UNVERIFIED**). If the user wants Google-side removal, offer "Revoke and re-authorize": revoke first, then run a fresh read-only flow. Warn that revocation can take time to take full effect [native-app] and affects other MailMonitor accounts with the same `sub` under the same client/project.

---

## 5. Google Cloud project & consent-screen ("Google Auth Platform") setup per audience

### 5.1 Audience/publishing matrix

| Audience | Who can authorize | Verification | Refresh-token lifetime caveat | User cap | Unverified-app screen | Fit for MailMonitor |
|---|---|---|---|---|---|---|
| **Personal** (user type) | Only the Google Account that created the project; others get `client_user_mismatch` | Not required | Not subject to 7-day test-user expiry | Not subject to OAuth user cap | Not shown | **Best for Advanced mode** (end user's own client). Irreversible: cannot be changed to External/Internal and vice versa. Workspace admin restrictions still apply. [audience], [no-verif] |
| **Internal** | Members of the Cloud Organization (Workspace / Cloud Identity) owning the project; others get `org_internal` | Not required; "use of restricted or sensitive scopes doesn't require further review by Google" | Normal | None | Not shown | Workspace admins deploying MailMonitor in-house (Advanced mode with org-owned client) [audience], [no-verif], [consent-ws] |
| **External – Testing** | ≤100 listed test users | Not required | **Authorizations by test users expire 7 days after consent** (refresh token dies) unless only name/email/profile scopes are requested | 100 test users | Shown | Developer builds only. Never ship. [audience] |
| **External – In production, unverified** | Anyone (after clicking through warning) | Pending/none | Normal | **100 new users over project lifetime, cannot be reset** | Shown | Not acceptable for public release; acceptable only for small known groups ("fewer than 100 users") [audience], [faq], [no-verif] |
| **External – In production, verified** | Anyone | Brand + restricted-scope verification + annual security assessment (see §5.3) | Normal | None | Not shown | **Required for Standard mode public release** with app-owned client |

Workspace admins can additionally block or restrict any app regardless of verification (§5.5).

### 5.2 Developer setup (Testing, for contributors)

1. Create a dedicated Google Cloud project per deployment tier ("you must create separate projects in the Google Cloud Console for each deployment tier, such as development, staging, and production") and a separate client per platform ("You must create a separate OAuth client for each platform on which your app will run, such as a web server, an Android app, an iOS app, or a limited-input device") [policies]. The policy's examples are client *types*. It does not say whether Windows, macOS and Linux desktop builds count as separate "platforms". Using **one Desktop-app client for all three desktop OSes** is the working assumption (same client type, same loopback flow), but it is **UNVERIFIED**; confirm during verification. Note that separate clients in **one** project share one revocation domain (§2.5).
2. Enable **Gmail API** in the project.
3. Google Auth Platform → Branding: app name (provisional "MailMonitor"), support email, developer contact. Do **not** use PopMan / Thunderbird / Outlook names or logos (Instructions.MD §2).
4. Audience: External, Testing; add your own test accounts (≤100).
5. Data Access: add `openid`, `email`, `gmail.readonly`, `gmail.modify`, and (only if testing IMAP/POP OAuth) `https://mail.google.com/`.
6. Clients → Create client → **Desktop app**. Record client ID; download the secret immediately (shown once). [clients]
7. Put credentials in local developer configuration (§8). Expect re-consent every 7 days.

Solo developers may instead create a **Personal** audience project to avoid the 7-day expiry. [audience]

### 5.3 Public release (Standard mode, app-owned client)

Required because `gmail.readonly`/`gmail.modify` are restricted:

| Step | Requirement | Source |
|---|---|---|
| Brand verification | Verified homepage domain (Search Console ownership), public homepage (not behind login), privacy policy link on same domain, accurate app identity; ~2–3 business days | [verif-req], [rsv], [faq] |
| Privacy policy | Must "disclose the manner in which your application accesses, uses, stores, or shares Google user data"; must comply with Google API Services User Data Policy incl. Limited Use | [rsv], [udp] |
| Scope justification | Explain per scope why narrower scopes are insufficient (Manage: trash/labels/mark read ⇒ `gmail.modify`; ReadOnly ⇒ `gmail.readonly`; IMAP/POP ⇒ `mail.google.com`, hardest to justify) | [rsv] |
| Demo video | Show how the user initiates and grants access to the scopes and how each scope is used | [rsv] |
| Restricted-scope review | "about 6 weeks", not guaranteed | [faq] |
| Security assessment | "Every app that requests access to Google users' restricted data and has the ability to access data from or through a third-party server must go through a security assessment" — CASA (App Defense Alliance, OWASP ASVS based), assurance levels AL1/AL2, Letter of Validation, **revalidated every year**; Google charges no fee, the assessor does | [rsv], [casa], [faq] |
| Limited Use | Use data only for user-facing features; no transfers except listed exceptions; no human reading except listed exceptions; no ads/credit use | [udp] |
| Annual | Reverification + security assessment at least every 12 months | [rsv] |

**Security assessment applicability for a backend-less desktop client – UNVERIFIED.** The Gmail scopes page has the most direct primary-source trigger: "If you store restricted scope data on servers (or transmit), then you must go through a security assessment." [gmail-scopes] The restricted-scope verification page phrases it as apps that can access data "from or through a third-party server" [rsv]. MailMonitor stores mail data only on the user's device. The "(or transmit)" wording is ambiguous: our interpretation (not confirmed by Google) is that it means transmitting to the developer's/third-party servers, not the client's own TLS traffic to Google. MailMonitor talks directly from the user's device to Google with no intermediary backend, which arguably falls outside that trigger, but Google's FAQ states the tier depends on data sensitivity, user counts and internal risk signals, and no primary source explicitly exempts local-only clients. Treat as: **plan for CASA; confirm with Google Trust & Safety during verification.** Any future feature that uploads mail data (telemetry with content, cloud sync, AI services) definitely brings the app into scope.

Assessment cost: Google says it charges nothing; assessor pricing is between developer and assessor [faq]. Third-party reports of ~USD 500–4,500/yr are **UNVERIFIED**.

### 5.4 What the end user cannot avoid (document in UI/help)

| Situation | What the user sees / must do |
|---|---|
| Standard mode, verified app | Google sign-in (incl. their own 2SV/passkey), consent screen listing Gmail permissions with checkboxes (granular consent); must leave Gmail permission checked |
| Standard mode before verification completes | "Google hasn't verified this app" warning; app capped at 100 lifetime users |
| Advanced mode with Personal project | Must create their own Cloud project, enable Gmail API, create Desktop client, paste client ID/secret; only the creating account can sign in |
| Advanced mode with External-Testing project | Must re-authorize every 7 days |
| Workspace account | Admin may block/restrict the app or Gmail service; user must request admin approval (admin can mark app "Trusted") |
| Under-18 / Education accounts | Admin rules may differ by age group [ws-apps] |
| Time-based access | User may grant time-limited access; re-auth when it expires [native-app] |
| Password change | Gmail-scoped refresh tokens are invalidated; re-auth required [oauth2-overview] |
| App passwords (legacy mode) | Requires 2SV; unavailable for security-key-only 2SV, Advanced Protection, and many work/school accounts [app-pw] |

### 5.5 Google Workspace admin controls

Admin console → API controls → Manage App Access: app access levels **Trusted** (all services incl. restricted), **Specific Google data**, **Limited** (unrestricted services only), **Blocked**. Unconfigured third-party apps: allow (default) / basic sign-in info only / block all. Admin can mark **Gmail** as a **Restricted** service: only Trusted / Specific-data apps can use it; restricting revokes existing tokens of untrusted apps. [ws-apps]
Additional: session control / session length may invalidate refresh tokens (`invalid_grant`); admin restricting a service in our scopes yields `admin_policy_enforced`. [oauth2-overview]

Admin deployment guidance to ship in docs: give admins the client ID of the standard build so they can configure it as Trusted.

---

## 6. .NET implementation options

Versions from NuGet flat-container API on 2026-12-09: `Google.Apis.Auth` **1.79.0**, `Google.Apis.Gmail.v1` **1.79.0.4352** (https://api.nuget.org/v3-flatcontainer/google.apis.auth/index.json, …/google.apis.gmail.v1/index.json). Package metadata (nuspec): both packages target `net462`, `net6.0` and `netstandard2.0`, and both are licensed `Apache-2.0` [nuspec-auth], [nuspec-gmail]. A .NET 10 project resolves the `net6.0` asset under standard NuGet nearest-framework rules, so .NET 10 compatibility is resolved at the metadata level. Runtime testing is still pending.

Findings from `googleapis/google-api-dotnet-client` `main` source (read 2026-12-09):

| Aspect | Finding | Source |
|---|---|---|
| PKCE | `PkceGoogleAuthorizationCodeFlow` uses `S256` (falls back to `plain` only if SHA-256 instantiation fails on old .NET Framework); 96 CSPRNG bytes → 128-char base64url verifier | `Src/Support/Google.Apis.Auth/OAuth2/Flows/PkceGoogleAuthorizationCodeFlow.cs` |
| Broker default | `GoogleWebAuthorizationBroker.AuthorizeAsync` overloads without `usePkce` pass `usePkce: true` | `Src/Support/Google.Apis.Auth/OAuth2/GoogleWebAuthorizationBroker.cs` |
| Default data store | `new FileDataStore("Google.Apis.Auth")` — **plaintext JSON** via `File.WriteAllText` under `%APPDATA%` (Windows) or `$XDG_DATA_HOME`/`~/.local/share/google-filedatastore` (Unix) | `GoogleWebAuthorizationBroker.cs`, `Src/Support/Google.Apis/Util/Store/FileDataStore.cs` |
| Code receiver | `LocalServerCodeReceiver`: `HttpListener`, `CallbackUriChooserStrategy` = `Default` (127.0.0.1 first, fallback `localhost`) / `ForceLoopbackIp` / `ForceLocalhost`; random port chosen then released (acknowledged race); path `/authorize/` | `Src/Support/Google.Apis.Auth/OAuth2/LocalServerCodeReceiver.cs` |
| `state` | Not generated/validated in `AuthorizationCodeInstalledApp` / `LocalServerCodeReceiver` (not found in those files) | `AuthorizationCodeInstalledApp.cs` |
| `login_hint`, `prompt`, `nonce`, granted-scope check, `sub` binding | Not provided by the broker path | same |

**Recommendation:** implement the installed-app flow in `MailMonitor.Auth` as a small, provider-agnostic RFC 6749/7636/8252 client (authorization URL builder, loopback receiver, token/refresh/revoke HTTP calls, ID-token parsing) driven by the provider registry. Reasons: amendment requires one registry for Microsoft-non-MSAL/Google/generic providers with user-supplied endpoints; need `state`+`nonce`+`login_hint`+`sub` binding+granted-scope enforcement+host allow-list; avoids plaintext `FileDataStore`. Use `Google.Apis.Gmail.v1` (or plain `HttpClient`) for the Gmail REST calls with a custom `IConfigurableHttpClientInitializer`/`ICredential` adapter that pulls access tokens from `MailMonitor.Auth`.
If `Google.Apis.Auth` is used anyway: always pass a custom `IDataStore` backed by `ISecretStore`, `LocalServerCodeReceiver(closePage, CallbackUriChooserStrategy.ForceLoopbackIp)`, `PkceGoogleAuthorizationCodeFlow`, and add `state`/`sub` validation in a custom `ICodeReceiver`. Do not use `GoogleWebAuthorizationBroker` with defaults.

Do not implement custom crypto: use `System.Security.Cryptography.RandomNumberGenerator`, `SHA256`; JWT parsing via an established library (e.g. `Microsoft.IdentityModel.JsonWebTokens`, version **UNVERIFIED** here — owned by the dependency doc).

---

## 7. Token storage requirements

- Refresh tokens and app passwords: `ISecretStore` only (Windows DPAPI CurrentUser / Credential Manager; macOS Keychain; Linux Secret Service). Key = `google:{registryEntryId}:{sub}`. Never in JSON/SQLite/INI/logs/env/crash reports/backups (Instructions.MD §11).
- Access tokens: memory only.
- Persist non-secret metadata in normal config: `sub`, email, `hd`, granted scopes, profile, client ID fingerprint (not secret), `refresh_token_expires_in`-derived expiry, last successful refresh time (to warn before the 6-month inactivity expiry).
- One refresh token per account per client; Google limits **100 refresh tokens per Google Account per OAuth client ID**; the oldest is silently invalidated [oauth2-overview]. Never perform a fresh consent flow on every app start; reuse the stored token. Repeated "add same account" (same `sub`, same registry entry) must **overwrite** the stored token in the existing record, without revoking it (revocation would kill the new token too, §2.5).
- Two accounts must never share token records. Re-auth of account A in the browser while signed into B must fail closed (sub mismatch).
- On "remove account": revoke, then delete secret, then delete metadata. Log only outcome + error code. If another record shares the same `sub` and registry entry/project, warn first: revocation invalidates it too (§2.5).
- Clear-text logging bans: tokens, codes, verifiers, `client_secret`, `Authorization` header, XOAUTH2 SASL payload (contains bearer token in base64).

---

## 8. Developer local configuration

- Release: app-owned client ID (+desktop secret) injected at build time from CI secrets into a generated, non-committed resource; documented as public identifier.
- Development: `dotnet user-secrets` (keys e.g. `OAuth:Google:ClientId`, `OAuth:Google:ClientSecret`) or an untracked `appsettings.Development.local.json`; repo contains only a `*.sample.json` with placeholders. Add patterns to `.gitignore`. (User-secrets stores plaintext in the user profile — acceptable for dev client IDs, not for tokens.)
- Mocked provider path for tests without registrations (Instructions.MD: synthetic data).
- If no client ID is configured, Google "Sign in" is disabled with a clear message pointing to Advanced mode setup.

---

## 9. Auth modes (amendment) applied to Google

| Mode | Client | Allowed profiles | Notes |
|---|---|---|---|
| Standard | App-owned Desktop client shipped in release build (verified External production project) | `GmailApi.ReadOnly`, `GmailApi.Manage` | `mail.google.com` **not** requested (spec §7.2) unless a separate approval/verification is obtained |
| Advanced | User-supplied client ID (+secret), optional endpoint override, per account | all API profiles + `GmailImapPop.OAuth` | Recommended user setup: Personal audience project. UI must show the warnings in §5.4 and the scope breadth of `mail.google.com`. Endpoint overrides: require `https`, warn on non-Google hosts, and the token host allow-list (§3) still applies to standard Google endpoints only — custom endpoints create a separate "generic OAuth" provider, never mixed with Google tokens. |
| Legacy | App password over IMAP/POP | `GmailImapPop.AppPassword` | See gmail.md §6 |

### Spec conflict: `https://mail.google.com/` vs "Gmail IMAP/POP with OAuth"

- Facts: IMAP/POP/SMTP XOAUTH2 require `https://mail.google.com/`; the only narrower scope (`gmail.imap_admin`) works only with Workspace domain-wide delegation/service accounts and "doesn't work for other uses". [xoauth2]
- Instructions.MD §7.2: "Do not request `https://mail.google.com/` unless a separately approved feature genuinely requires it." Amendment: support Gmail IMAP+OAuth and POP3+OAuth.
- **Proposed resolution (needs project-owner approval):** (1) Standard mode never requests `mail.google.com`; Gmail accounts default to Gmail API. (2) Gmail IMAP/POP + OAuth is available only in **Advanced mode with a user-supplied client** (their project, their verification exposure), behind an explicit warning: "This grants full mailbox access including permanent deletion. Prefer the Gmail API profile." (3) Local enforcement still applies read-only / no-permanent-delete policies. (4) Revisit adding `mail.google.com` to the app-owned client only as a separately approved feature, accepting a harder restricted-scope justification (Google: request only if permanent deletion bypassing trash is required [gmail-scopes]).

---

## 10. Error matrix

| Where | Error | Meaning | MailMonitor handling |
|---|---|---|---|
| Browser redirect | `error=access_denied` | User cancelled/denied | Abort quietly; account unchanged |
| Browser | `redirect_uri_mismatch` | Wrong client type / URI | Config error: client must be **Desktop app** [clients] |
| Browser | `org_internal` | Internal app, user outside org | Explain; use the org's own account/client [audience] |
| Browser | `client_user_mismatch` | Personal project used by another account | Explain Personal mode limits [audience] |
| Browser | `admin_policy_enforced` | Workspace admin restricts a service in scopes | Show "your administrator blocked access"; no fallback to password [oauth2-overview] |
| Browser | `disallowed_useragent` | Embedded webview | Must not occur (system browser only) [policies] |
| Browser | unverified-app warning / user cap reached | Unverified External app | Document; Advanced mode alternative |
| Callback | state mismatch / missing code / timeout | CSRF or abandoned flow | Abort, log event (no values) |
| Callback | `iss` ≠ expected issuer (or missing when `RequireIssParameter`) | Possible mix-up attack / wrong provider | Abort before the token request; do not attribute an `error` response to Google [rfc9207] |
| Token | `invalid_dpop_proof` / 400 on DPoP | Only if DPoP is adopted later | Key lost ⇒ `ReauthRequired` [native-app] |
| Token | `invalid_client` | Wrong/deleted client or secret (e.g. client auto-deleted after 6 months, secret rotated) | Config error; Advanced: prompt to fix client |
| Token | `invalid_grant` (code exchange) | Code reused/expired, verifier or redirect mismatch | Restart flow |
| Token | `invalid_grant` (refresh) | Revoked, 6 months unused, password change with Gmail scopes, >100 tokens, testing 7-day expiry, admin session length, time-based access expired [oauth2-overview] | Delete refresh token, state `ReauthRequired`, non-blocking notification; monitoring for this account pauses; never loop |
| Token | `invalid_scope` | Scope not enabled/allowed for client | Config error |
| Token response | Gmail scope missing from `scope` | Granular consent unchecked | §4 table |
| Token response | no `refresh_token` | Unexpected | Treat as failed auth; retry with `prompt=consent` |
| ID token | `sub` ≠ stored | Different Google account | Reject; do not store |
| Gmail API | 401 | Access token expired/insufficient | Refresh once; then `ReauthRequired` [gmail-errors] |
| Gmail API | 403 `insufficientPermissions` / `ACCESS_TOKEN_SCOPE_INSUFFICIENT` | Scope lacks operation | Disable operation in UI; offer profile upgrade (error reason names **UNVERIFIED** — map on HTTP 403 + error reason generically) |
| Gmail API | 403 `domainPolicy` | "The domain administrators have disabled Gmail apps." | Explain admin action [gmail-errors] |
| IMAP/POP | XOAUTH2 failure challenge (base64 JSON `{"status":"401","schemes":"bearer","scope":"https://mail.google.com/"}`) | Token invalid/insufficient | Send empty response, refresh once, then `ReauthRequired` [xoauth2] |

---

## 11. Implementation (`MailMonitor.Authentication.Google`)

Added 2026-12-13. Code: `src/MailMonitor.Authentication.Google/`, tests: `tests/MailMonitor.Authentication.Google.Tests/`.
No NuGet package was added: the flow is a small own RFC 6749/7636/8252 client on `HttpClient`
(`IHttpClientFactory`) and `System.Net.Sockets`, as recommended in §6. `Google.Apis.Auth` is not used (plaintext
`FileDataStore` default, no `state`/`nonce`/`sub` binding, bind/choose port race; §6).

### 11.1 Components

| Type | Role |
| --- | --- |
| `GoogleOAuthClient : IOAuthProviderClient` | The flow. Registered for `OAuthTokenService` by `AddGoogleAuthentication()`. |
| `GoogleRefreshTokenStore` | Refresh tokens in `ISecretStore` only. |
| `GoogleBroadScopeConsent` | ADR 0007 gate for `https://mail.google.com/` (§11.4). |
| `IBrowserLauncher` / `ExternalLauncherBrowserLauncher` | Opens the authorization URL in the system browser (https only) through the platform `IExternalLauncher`; the desktop layer may replace it. |
| `GoogleOAuthOptions` | Limits and the text of the browser completion page (§11.6). |
| `Internal/LoopbackRedirectListener` | One-shot loopback HTTP receiver. |
| `Internal/GoogleTokenClient`, `Internal/GoogleIdTokenReader`, `Internal/PkceGenerator` | Token/refresh/revoke calls, ID-token claims, CSPRNG values. |

`CanHandle` is true only for `NativeAppPkce` registrations whose authorization endpoint is
`https://accounts.google.com/...`, token endpoint `https://oauth2.googleapis.com/...` (default port, no user info) and
revocation endpoint absent or on `oauth2.googleapis.com`. That covers the built-in `google` entry and advanced
registrations with the user's own Google client; registrations with other endpoints are a generic OAuth provider and
never get Google handling (§9).

### 11.2 Interactive sign-in

1. Refuses registrations without a client ID or with non-https endpoints (`NotConfigured`) and broad-scope resources
   without the acknowledgement (§11.4), **before** anything is opened.
2. Scopes: `openid email` + exactly `OAuthProviderSignInRequest.Scopes` (registry scope set for the access mode).
   `include_granted_scopes` is never sent.
3. `state`, `nonce` and the PKCE verifier are 32 CSPRNG bytes each (base64url, 43 characters); challenge
   `BASE64URL(SHA256(verifier))`, `code_challenge_method=S256`. They live only in memory for the duration of the call.
4. Listener: TCP socket bound to `127.0.0.1` port 0 (fallback `[::1]` only if the IPv4 bind fails), `ExclusiveAddressUse`
   on Windows, `SO_REUSEADDR` cleared after bind on Linux/macOS (failure logged as the accepted deviation of checklist
   R4). Redirect URI `http://127.0.0.1:{port}/` (path-less, per Google's documented loopback form; checklist R1 path
   variant not used).
5. Authorization URL parameters: `client_id`, `redirect_uri`, `response_type=code`, `scope`, `state`, `nonce`,
   `code_challenge(_method)`, `access_type=offline`, `prompt=select_account consent`, `login_hint` (when given).
   `prompt=consent` is always sent so Google reliably returns a refresh token (§2.1, §10 "no refresh_token"); sign-in
   runs only on explicit user action, so the extra consent screen is acceptable.
6. The listener accepts at most 8 concurrent connections, reads at most 8 KiB of request head within 5 s per
   connection, and accepts only `GET /` with `Host` equal to the bound `127.0.0.1:{port}`, a single `state` equal to the
   pending value (constant-time comparison), strict percent-encoding, no duplicate parameters, and a `code` or `error`.
   Anything else gets 400/404/405/431 and **does not consume** the pending flow; after 20 invalid requests the flow is
   aborted. Browser pre-connects that never send a request are dropped silently. The valid request gets a static HTML
   page (no scripts, no external resources, `Content-Security-Policy: default-src 'none'`, `no-store`,
   `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`) and the socket is closed when the call returns.
7. Timeout: `InteractiveTimeout` (default 10 min, via `TimeProvider`) → `TokenAcquisitionException(Cancelled)`.
   Cancellation of the caller's token → `OperationCanceledException`. Browser not started → `Unknown`.
8. RFC 9207: a present `iss` must equal `https://accounts.google.com` (else discarded before any token request). A
   missing `iss` is accepted unless `GoogleOAuthOptions.RequireIssuerParameter` is set (default **off**, because Google's
   behavior for Desktop loopback redirects is UNVERIFIED, §2.2 / open item 10). Turn it on after developer testing.
9. Code exchange (form POST, `client_secret` sent only when the registration has one), then:
   ID-token claims (§11.3); `sub` must equal `ExpectedProviderAccountId` when set (re-authentication), else
   `InteractionRequired`; the returned `scope` must contain every requested resource scope, else `ConsentRequired`
   (granular consent unchecked); `refresh_token` must be present, else `InteractionRequired`. Every rejection only
   **discards** the tokens locally; nothing is revoked on error paths (§2.5).
10. The refresh token is written to the secret store (an unavailable store throws `SecretStoreException`, nothing is
    kept: fail closed); the access token is cached in memory; the result is `(sub, email, granted scopes)`.

### 11.3 ID token

Read from the token-endpoint response only. Checked: `iss` ∈ {`https://accounts.google.com`, `accounts.google.com`},
`aud` contains the client ID (with several audiences, or when present, `azp` must equal it), `exp` (5 min skew), `iat`
not in the future, `nonce` equal to the request's, `sub` and `email` present. Payload at most 16 KiB, JSON depth 8.
**The signature is not verified**: the token arrives directly from Google's token endpoint over validated TLS, which
OIDC Core §3.1.3.7 item 6 and Google's OpenID Connect guide [oidc] accept instead of signature validation. This is a
deliberate deviation from checklist M5 ("signature via JWKS"), which would need a JWKS fetch and cache; the ID token is
never sent anywhere or used as a credential. The userinfo endpoint is not used.

### 11.4 `https://mail.google.com/` (ADR 0007)

A resource is "broad" when `RequiresBroadScope` is true **or** any of its scope sets contains `https://mail.google.com/`
(an entry that forgot the flag is still treated as broad).

- `GoogleBroadScopeConsent.GetRequirement(registration, protocol)` tells the UI whether the broad-access warning is
  needed (`AdvancedModeAndAcknowledgementRequired` for the `gmail-imap-pop` resource).
- Interactive: the UI shows the warning ("This grants full mailbox access, including permanent deletion. Prefer the
  Gmail API profile.") and, after the user confirms, calls
  `using (consent.Acknowledge(registrationId, resourceId, account.Mode)) await tokenProvider.SignInInteractiveAsync(...)`.
  The acknowledgement is single-use, valid for 15 minutes and withdrawn on dispose. Without it, or with
  `Mode = Standard`, the sign-in fails with `ConsentRequired` before the browser opens.
- Silent: a broad resource is refused with `NotConfigured` unless `OAuthAccountSettings.Mode == Advanced`.

The acknowledgement is a side channel because neither `OAuthSignInRequest` (Core) nor `OAuthProviderSignInRequest`
(`MailMonitor.Authentication`) has a field for it. **Proposed contract change** (not made, files not owned): add
`bool BroadScopeAcknowledged` and the account's `OAuthConfigurationMode` to both requests; the side channel can then be
removed.

### 11.5 Silent refresh, sign-out, storage

- Access tokens: memory cache per (registration, `sub`, resource, scope set); renewed 5 minutes before expiry. The
  refresh request does not send `scope`; the returned `scope` must contain the request's scope set (Manage requested
  but only read-only granted → `ConsentRequired`). A rotated refresh token is stored.
- Refresh tokens: `ISecretStore` under `GoogleRefreshTokenStore.GetReference(registrationId, sub)`, a deterministic
  `secret:<guid>` derived from SHA-256 of `mailmonitor/google-refresh-token/v1`, the lower-case registration ID and the
  case-sensitive `sub` (google.md §7 key `google:{registryEntryId}:{sub}`). No reference is persisted in
  `settings.json`; the account's existing `OAuthAccountSettings.ProviderAccountId` is enough. Several Google accounts
  (different `sub`) are independent; two local accounts with the same `sub` and registration share one grant, exactly
  as Google does (§2.5).
- Error mapping (refresh): `invalid_grant` → `Revoked`, the dead refresh token is deleted, no retry;
  `admin_policy_enforced`/`org_internal` → `PolicyBlocked`; `invalid_client`/`unauthorized_client`/`invalid_scope`/
  `invalid_request` → `NotConfigured`; network errors, timeouts, 5xx without OAuth error, redirects, oversized or
  malformed bodies → `Network`. Secret-store failures propagate as `SecretStoreException` (the sync coordinator maps
  them to `CredentialStoreUnavailable`) and no request is sent.
- Error mapping (authorization callback): `access_denied` → `Cancelled`; `admin_policy_enforced`, `org_internal`,
  `client_user_mismatch` → `PolicyBlocked`; `consent_required` → `ConsentRequired`; configuration errors →
  `NotConfigured`; `server_error`/`temporarily_unavailable` → `Network`. Messages are generic and never repeat
  `error_description` (checklist M4). Code exchange `invalid_grant` → `InteractionRequired`, `access_denied` →
  `ConsentRequired`.
- Sign-out (`SignOutAsync`, or `SignOutWithOutcomeAsync` for the outcome): removes cached access tokens, POSTs
  `token=<refresh token>` to the revocation endpoint (best effort; `invalid_token` counts as revoked), then deletes the
  secret. Outcome `Revoked`, `NoStoredGrant` or `RevocationFailed` (local deletion still done, logged as a warning).
  A secret-store failure throws `SecretStoreException` before anything is revoked. Callers must warn first when
  another account shares the same `sub` and registration (§2.5).
- HTTP: named client `MailMonitor.Authentication.Google`: no redirects (a 3xx is a failure), no cookies, no automatic
  decompression, TLS 1.2/1.3 with default certificate validation, `HttpClientFactory` request logging removed,
  per-request timeout 30 s via `TimeProvider`, response bodies limited to 64 KiB, JSON depth 8, strict field types.
- Logging: event IDs 4400–4426. Only registration ID, resource ID, outcome category and sanitized OAuth error codes are
  logged; never codes, tokens, state, nonce, verifier, client secret, e-mail address or provider text. A canary test
  checks this.

### 11.6 Integration notes (for the desktop layer)

- Call `services.AddGoogleAuthentication(o => { o.CallbackPageTitle = ...; o.CallbackPageMessage = ...; })` with
  localized texts from `Strings.resx` (defaults are English). An `ISecretStore` and an `IExternalLauncher` (or a custom
  `IBrowserLauncher`) must be registered.
- Show the §11.4 warning and acknowledgement for Gmail IMAP/POP + OAuth; offer it only in Advanced mode.
- `TokenFailureKind.Cancelled` covers both "user denied in the browser" and "timed out".

### 11.7 Not implemented / deviations

- **DPoP** for Google refresh tokens (checklist T8 says "adopt"; §2.5 says out of scope for v1): not implemented.
  Refresh tokens are bearer tokens protected only by the OS secret store.
- ID-token signature validation (§11.3).
- The "reject when `iss` is missing" default (§11.2 item 8).
- Warning when another account shares the `sub` (caller's responsibility).
- `refresh_token_expires_in` (time-based access) is parsed and logged as a flag but not persisted or shown.

### 11.8 Verification status

Unit tests (`tests/MailMonitor.Authentication.Google.Tests`, no network except the test's own loopback connections to
the listener, fake `HttpMessageHandler`, fake browser that performs the redirect, `FakeTimeProvider`): happy path with
PKCE/redirect/secret checks, state mismatch and other invalid callbacks, error mapping (callback, code exchange,
refresh), timeout and cancellation (port closed afterwards), refresh caching and rotation, `invalid_grant`, revocation
outcomes, secret store unavailable (fail closed), broad-scope refusal and acknowledgement, multiple accounts, ID-token
claim validation, strict JSON parsing, log canaries, DI registration. **UNVERIFIED:** a real sign-in against Google
(needs a developer client, §5.2), the Linux/macOS `SO_REUSEADDR` clearing, and IPv6 fallback (not exercised).

## Sources

- [native-app] https://developers.google.com/identity/protocols/oauth2/native-app
- [oauth2-overview] https://developers.google.com/identity/protocols/oauth2 (refresh token expiration; installed-app secret)
- [oidc] https://developers.google.com/identity/openid-connect/openid-connect
- [discovery] https://accounts.google.com/.well-known/openid-configuration (fetched 2026-12-09)
- [policies] https://developers.google.com/identity/protocols/oauth2/policies
- [granular] https://developers.google.com/identity/protocols/oauth2/resources/granular-permissions (referenced; content not separately fetched)
- [gmail-scopes] https://developers.google.com/workspace/gmail/api/auth/scopes
- [restricted] https://support.google.com/cloud/answer/13464325
- [gmail-modify] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/modify
- [gmail-format] https://developers.google.com/workspace/gmail/api/reference/rest/v1/Format
- [gmail-list] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/list
- [gmail-errors] https://developers.google.com/workspace/gmail/api/guides/handle-errors
- [xoauth2] https://developers.google.com/workspace/gmail/imap/xoauth2-protocol
- [audience] https://support.google.com/cloud/answer/15549945 (Manage App Audience)
- [clients] https://support.google.com/cloud/answer/15549257 (Manage OAuth Clients)
- [no-verif] https://support.google.com/cloud/answer/13464323 (When is verification not needed)
- [verif-req] https://support.google.com/cloud/answer/13464321 (Verification requirements)
- [rsv] https://developers.google.com/identity/protocols/oauth2/production-readiness/restricted-scope-verification
- [casa] https://support.google.com/cloud/answer/13465431 (Security Assessment)
- [faq] https://support.google.com/cloud/answer/13463817 (Verification FAQ)
- [udp] https://developers.google.com/terms/api-services-user-data-policy
- [consent-ws] https://developers.google.com/workspace/guides/configure-oauth-consent
- [ws-apps] https://knowledge.workspace.google.com/admin/apps/control-which-apps-access-google-workspace-data
- [app-pw] https://support.google.com/accounts/answer/185833
- .NET source: https://github.com/googleapis/google-api-dotnet-client (files listed in §6, `main` branch, 2026-12-09)
- [gmail-discovery] https://gmail.googleapis.com/$discovery/rest?version=v1 (revision `20261201`, fetched 2026-12-09)
- [dotnet-gmail-cs] https://raw.githubusercontent.com/googleapis/google-api-dotnet-client/main/Src/Generated/Google.Apis.Gmail.v1/Google.Apis.Gmail.v1.cs
- [nuspec-auth] https://api.nuget.org/v3-flatcontainer/google.apis.auth/1.79.0/google.apis.auth.nuspec
- [nuspec-gmail] https://api.nuget.org/v3-flatcontainer/google.apis.gmail.v1/1.79.0.4352/google.apis.gmail.v1.nuspec
- [rfc9207] https://www.rfc-editor.org/rfc/rfc9207 (OAuth 2.0 Authorization Server Issuer Identification)
- [batch] https://developers.google.com/workspace/gmail/api/guides/batch

## Open items / UNVERIFIED

1. Whether Desktop-client token exchange works without `client_secret` today (the [clients] page says public clients "do not use client secrets"; discovery lists no `none` auth method; not tested).
2. Whether CASA applies to a backend-less desktop client (the [gmail-scopes] "(or transmit)" wording is ambiguous; confirm with Google during verification).
3. CASA cost figures (third-party only).
4. ~~Status of `gmail.modify.restricted`~~ Resolved: admin/service-account domain-wide delegation only [gmail-discovery].
5. Exact Gmail API 403 error `reason` strings for insufficient scope.
6. DPoP rollout for Google installed apps (documented in [native-app]; not advertised in discovery).
7. Exact consent-screen behavior when `gmail.modify` is unchecked (whether any partial read grant remains).
8. Console click-paths for creating a Personal-audience project (feature documented; UI path not walked through).
9. Classification (sensitive/restricted) and verification treatment of the granular `gmail.messages.*` / `gmail.labels.*` scopes (§4).
10. Whether Google appends `iss` to Desktop loopback redirects in practice (§2.2).
11. Whether one Desktop client may serve Windows, macOS and Linux builds under the "separate client per platform" policy (§5.2).
12. Whether a narrower re-authorization (downgrade) removes previously granted scopes from the user×project grant (§4).
