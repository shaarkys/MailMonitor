# Provider presets (IMAP/POP3)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: verified preset data and the preset-bundle design. Verified on **2026-12-09** against official provider pages, which are cited per row. Third-party sites were used only to find official pages. Mozilla ISPDB data (https://autoconfig.thunderbird.net/v1.1/<domain>) was compared as a **cross-check only**; it is not a source of truth for us.

Rules (spec §7.5):

- Ship only values verified from an official provider source. Mark any value without an official source as `verified: false`. An unverified value never auto-selects; the user must confirm it.
- A preset never implies that password authentication is allowed. Allowed auth methods are explicit per protocol.
- Security is implicit TLS (`SslOnConnect`) unless the provider documents only STARTTLS. STARTTLS fallbacks are stored but never auto-selected (see `imap-pop3.md` §2.1).
- Preset updates must not downgrade security (§4).

---

## 1. Preset matrix

Legend:

- Security: `TLS` = implicit TLS (MailKit `SslOnConnect`); `STARTTLS` = mandatory STARTTLS (`StartTls`).
- Auth: `OAuth2` (XOAUTH2 SASL), `AppPwd` = app-specific password, `Pwd` = normal account password.

| Provider | Domains (verified unless noted) | IMAP host:port:security | POP3 host:port:security | Auth methods allowed | OAuth for third-party desktop apps | App-password requirement | Source URL(s) | Verified |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| **Outlook.com** (Hotmail/Live/MSN, consumer MSA) | outlook.com, hotmail.com, live.com, msn.com + country variants (list: ISPDB cross-check, not an official MS list) | `outlook.office365.com:993:TLS` | `outlook.office365.com:995:TLS` | **OAuth2 only**. Basic auth stopped working 2024-09-16. | Yes. Entra app registration (personal accounts enabled). Scopes `https://outlook.office.com/IMAP.AccessAsUser.All` / `POP.AccessAsUser.All` + `offline_access` | Not applicable to IMAP/POP. The support page mentions app passwords only for devices; treat as **not usable** for IMAP/POP (**UNVERIFIED** whether app passwords still work at all) | https://support.microsoft.com/en-us/office/pop-imap-and-smtp-settings-for-outlook-com-d088b986-291d-42b8-9564-9c414e2aa040 ; https://support.microsoft.com/en-us/topic/c5d65390-9676-4763-b41f-d7986499a90d ; https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth | 2026-12-09 |
| **Microsoft 365 / Exchange Online** (work/school) | any custom domain. Detect via MX `*.mail.protection.outlook.com` / `*.mx.microsoft` (see autoconfig.md) | `outlook.office365.com:993:TLS` | `outlook.office365.com:995:TLS` | **OAuth2 only**. "Basic authentication is now disabled in all tenants … no one … can re-enable" it | Yes. Multi-tenant Entra app. Tenant admin consent may be required by tenant policy | No. App passwords are blocked by the basic-auth deprecation | https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4 ; https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-basic-authentication-exchange-online | 2026-12-09 |
| **Gmail** (consumer) | gmail.com, googlemail.com | `imap.gmail.com:993:TLS` | `pop.gmail.com:995:TLS` | OAuth2 (preferred); AppPwd (only with 2-Step Verification) | Yes. Google Cloud OAuth client. Scope `https://mail.google.com/` is **restricted** (verification / security assessment, see auth docs) | AppPwd needs 2SV. Google says app passwords are "not recommended" and may be unavailable (security-key-only 2SV, Advanced Protection, work/school accounts). Plain account password is **not** accepted | https://developers.google.com/workspace/gmail/imap/imap-smtp ; https://developers.google.com/workspace/gmail/imap/xoauth2-protocol ; https://support.google.com/mail/answer/7126229 ; https://support.google.com/mail/answer/7104828 ; https://support.google.com/accounts/answer/185833 | 2026-12-09 |
| **Google Workspace** | custom domains. Detect via MX `smtp.google.com` or legacy `aspmx.l.google.com` family | same as Gmail | same as Gmail | OAuth2; AppPwd only if the admin allows it | Yes, subject to Workspace admin API-access controls (third-party app access policy) | Admin-dependent (**UNVERIFIED** default) | https://knowledge.workspace.google.com/admin/domains/set-up-mx-records-for-google-workspace ; Gmail sources above | 2026-12-09 |
| **Yahoo Mail** | yahoo.com (+ country domains, ymail.com, rocketmail.com per ISPDB cross-check; official list **UNVERIFIED**) | `imap.mail.yahoo.com:993:TLS` | `pop.mail.yahoo.com:995:TLS` | AppPwd. OAuth2 only for approved apps | **Restricted**: Yahoo offers IMAP with OAuth2 "through standard interfaces", but mail scopes "are not available for self-served setup in the developer console". Commercial access requires an application form and approval | Yes. Official settings pages list "Password – Generate App Password" | https://help.yahoo.com/kb/SLN4075.html ; https://help.yahoo.com/kb/SLN4724.html ; https://senders.yahooinc.com/developer/developer-access | 2026-12-09 |
| **iCloud Mail** | icloud.com, me.com, mac.com (MX-verified to `mx0[12].mail.icloud.com`; official domain list **UNVERIFIED**) | `imap.mail.me.com:993:TLS` | **not supported** ("iCloud Mail does not support POP") | AppPwd (2FA required) | **Pilot only**: Apple Account authorization for "supported third-party apps" exists (support page, 2025-10-07). Developers can only "express interest" (pilot program, per Apple DTS, Oct 2026). Not available to us | Yes. App-specific password; requires 2FA; max 25 active; all revoked when the Apple Account password changes | https://support.apple.com/en-us/102525 ; https://support.apple.com/en-us/102654 ; https://support.apple.com/121539 ; https://developer.apple.com/forums/thread/825772 | 2026-12-09 |
| **GMX** (Germany/Austria/Switzerland) | gmx.net, gmx.de, gmx.at, gmx.ch (MX-verified to `mx0[01].emig.gmx.net`; further aliases per ISPDB **UNVERIFIED**) | `imap.gmx.net:993:TLS` (fallback 143 STARTTLS documented) | `pop.gmx.net:995:TLS` | Pwd; AppPwd when 2FA is enabled | **No official OAuth documentation found** (**UNVERIFIED**; treat as unavailable) | Required when 2FA is on. **POP3/IMAP must be enabled by the user in GMX settings** ("Um POP3 oder IMAP nutzen zu können, müssen Sie diese Funktion in den GMX Einstellungen einschalten") | https://hilfe.gmx.net/pop-imap/imap/imap-serverdaten.html ; https://hilfe.gmx.net/pop-imap/pop3/serverdaten.html | 2026-12-09 |
| **GMX.com** (international) | gmx.com (MX `mx0[01].gmx.net`); gmx.us, gmx.co.uk etc. per ISPDB **UNVERIFIED** | `imap.gmx.com:993:TLS` (143 STARTTLS fallback documented) | `pop.gmx.com:995:TLS` | Pwd; AppPwd with 2FA | **UNVERIFIED** (none documented) | Required with 2FA. With 2FA, POP3/IMAP access must be (re)activated and a one-time re-login is needed. Requires TLS 1.2/1.3 | https://support.gmx.com/pop-imap/imap/server.html ; https://support.gmx.com/pop-imap/pop3/serverdata.html ; https://support.gmx.com/security/2fa/index.html ; https://support.gmx.com/security/2fa/application-specific-passwords.html | 2026-12-09 |
| **Fastmail** | fastmail.com (+ many Fastmail-owned and custom domains; MX `in[12]-smtp.messagingengine.com`) | `imap.fastmail.com:993:TLS` ("Enabled, but not STARTTLS") | `pop.fastmail.com:995:TLS` ("Enabled, but not STARTTLS") | AppPwd; OAuth2 (see next column) | Yes for native clients without manual registration via the "OAuth Profile for Open Public Clients" (draft-ietf-mailmaint-oauth-public) or a Client ID Metadata Document. PKCE S256 required. Endpoints `https://api.fastmail.com/oauth/authorize`, `/oauth/refresh` (token), `/oauth/revoke`. "You can use OAuth with all of our supported protocols". **IMAP/POP scope string UNVERIFIED** (only JMAP scopes documented) | Yes: "You will need to get an app password … You cannot use your regular Fastmail password." | https://www.fastmail.help/hc/en-us/articles/1500000278342-Server-names-and-ports ; https://www.fastmail.com/dev/ | 2026-12-09 |
| **Seznam.cz / Email.cz / Post.cz** (also spoluzaci.cz) | seznam.cz, email.cz, post.cz, spoluzaci.cz all have MX `mx1/mx2.seznam.cz` (DNS-verified 2026-12-09). Seznam staff state that OAuth covers "@seznam.cz, @email.cz, @post.cz, and custom domains on its EmailProfi service" (Mozilla bug 2068548). No official Seznam help page lists the domains (**partially UNVERIFIED**) | `imap.seznam.cz:993:TLS` | `pop3.seznam.cz:995:TLS` | Pwd (without 2FA); AppPwd ("heslo pro aplikace") with 2FA; OAuth2 (IMAP) | Yes, **self-service**: register at https://vyvojari.seznam.cz/oauth/admin. Auth `https://login.seznam.cz/api/v1/oauth/auth`, token `https://login.seznam.cz/api/v1/oauth/token`, PKCE supported, `localhost` redirect allowed. Scope `email` = "XOAUTH2 … IMAP". **Scope separator:** the OAuth doc says `scope` takes words "oddělených čárkou" (comma-separated), while Seznam's own autoconfig shows space-separated `identity email calendar`; the registry entry must carry the separator (`,` per the OAuth doc; whether space is also accepted is **UNVERIFIED**). POP3 via OAuth: live `CAPA` on `pop3.seznam.cz:995` (2026-12-09) advertises `SASL PLAIN LOGIN OAUTHBEARER XOAUTH2`, but Seznam documents the `email` scope only for IMAP and no token was tested, so POP3 OAuth stays **UNVERIFIED** and disabled in the preset. POP3 advertises `LOGIN-DELAY 300` (≥ 5 min between POP3 logins) | Only when 2FA is enabled. Unencrypted 143/110/25 support is being phased out (no date given) | https://o-seznam.cz/napoveda/email/mohlo-by-se-hodit/postovni-programy-a-aplikace/ ; https://o-seznam.cz/napoveda/ucet/dvoufazove-overeni/postovni-programy/ ; https://o-seznam.cz/napoveda/email/mohlo-by-se-hodit/postovni-programy-a-aplikace/ukonceni-podpory-nezabezpeceneho-pripojeni/ ; https://vyvojari.seznam.cz/oauth/doc ; https://vyvojari.seznam.cz/oauth/scopes ; https://autoconfig.seznam.cz/mail/config-v1.1.xml | 2026-12-09 |
| **Custom hosted / self-hosted** | any | from autoconfig/SRV/user | from autoconfig/SRV/user | as advertised by server (`AuthenticationMechanisms`) and confirmed by user | Only via advanced (user-supplied) OAuth registration | n/a | see `autoconfig.md` | — |

### 1.1 Provider-specific notes (end-user-unavoidable steps)

| Provider | What the user must do (we cannot automate) | Source |
| --- | --- | --- |
| Outlook.com | POP and IMAP are "disabled by default". Enable them in Outlook.com Settings → Mail → Forwarding and IMAP. | Outlook.com settings page above |
| Microsoft 365 | Tenant may have disabled POP/IMAP per user, and *security defaults* disable POP3/IMAP4 automatically. The tenant may require admin consent for our multi-tenant app. Conditional Access may block. | pop3-and-imap4 Learn page above |
| Gmail | IMAP is always on (since Jan 2025, users cannot toggle it). POP must be enabled in Gmail settings. Gmail-specific IMAP/POP behaviours (auto-expunge, POP "what to do after download") are Gmail web settings. | https://support.google.com/mail/answer/7126229 ; https://support.google.com/mail/answer/7104828 |
| Yahoo | Generate a third-party app password in Yahoo account security. | Yahoo pages above |
| iCloud | Enable 2FA and create an app-specific password. Username for IMAP is usually the address local part ("johnappleseed, not johnappleseed@icloud.com"); if that fails, the full address. | https://support.apple.com/en-us/102525 |
| GMX | Enable POP3/IMAP in GMX e-mail settings. With 2FA: create an application-specific password, re-activate POP3/IMAP and log in again once. | GMX pages above |
| Fastmail | Create an app password (unless OAuth is used). | Fastmail page above |
| Seznam | With 2FA: create "Heslo pro aplikace" (must differ from the account password). Username = full e-mail address. POP3: server-enforced `LOGIN-DELAY 300` means POP3 checks at most every 5 min, and deletion confirmation (verify reconnect) arrives ≥ 5 min later; prefer IMAP. | Seznam pages above; live CAPA 2026-12-09 |
| Microsoft (Outlook.com / M365) | Nothing extra for auth method: Exchange Online IMAP advertises `LOGINDISABLED` and only `AUTH=XOAUTH2` pre-auth (live CAPABILITY on `outlook.office365.com:993`, 2026-12-09), so password/app-password IMAP is impossible at protocol level. | live CAPABILITY 2026-12-09 |

### 1.2 Cross-check against Mozilla ISPDB (informational, 2026-12-09)

| Domain | ISPDB says | Difference from our verified preset |
| --- | --- | --- |
| seznam.cz | IMAP 993 SSL, POP3 995 SSL, `password-cleartext`; domains seznam.cz, email.cz, post.cz, spoluzaci.cz | Seznam's *own* autoconfig (`autoconfig.seznam.cz`) adds OAuth2 (scope `identity email calendar`), omits POP3, and lists only `seznam.cz` |
| gmx.net / gmx.com | also lists 143/110 STARTTLS | We store them as non-default fallbacks only |
| yahoo.com | OAuth2 + password, scope `mail-w`, also `export.imap.mail.yahoo.com` | Yahoo OAuth requires an approved client; we do not ship OAuth for Yahoo unless approved. `export.imap.mail.yahoo.com` has no official doc found, so it is not shipped |
| outlook.com | OAuth2 only | matches |
| gmail.com | OAuth2 + password | "password" there means app password; matches |
| icloud.com | IMAP only, username `%EMAILLOCALPART%` | matches Apple |
| fastmail.com | ISPDB 404. Fastmail's own `autoconfig.fastmail.com` lists OAuth2 for IMAP/POP/SMTP | matches the OAuth-capable statement |

---

## 2. Preset data model (shipped JSON)

JSON, no comments (repo rule). One file per bundle, embedded as a resource and optionally updatable (§4).

```json
{
  "schemaVersion": 1,
  "bundleVersion": 20261209,
  "minAppVersion": "1.0.0",
  "providers": [
    {
      "id": "seznam",
      "displayName": "Seznam.cz / Email.cz / Post.cz",
      "domains": ["seznam.cz", "email.cz", "post.cz", "spoluzaci.cz"],
      "mxSuffixes": [".seznam.cz"],
      "incoming": [
        { "protocol": "imap", "host": "imap.seznam.cz", "port": 993, "security": "tls",
          "auth": ["oauth2", "app-password", "password"], "username": "%EMAILADDRESS%", "default": true },
        { "protocol": "pop3", "host": "pop3.seznam.cz", "port": 995, "security": "tls",
          "auth": ["app-password", "password"], "username": "%EMAILADDRESS%", "default": false,
          "minPollSeconds": 300 }
      ],
      "oauthProviderId": "seznam",
      "userActions": ["seznam.app-password-if-2fa"],
      "sources": ["https://o-seznam.cz/napoveda/email/mohlo-by-se-hodit/postovni-programy-a-aplikace/"],
      "verifiedOn": "2026-12-09",
      "verified": true
    }
  ]
}
```

Field rules:

- `security` ∈ {`tls`, `starttls`}. There is no `none` or `auto` in the schema; the validator rejects them.
- `auth` lists only methods the provider documents. Order = preference. `oauth2` requires `oauthProviderId` to resolve in the OAuth provider registry (auth subsystem). The registry, not the preset, holds client IDs, endpoints and scopes.
- `host` must be a DNS name (no IP literals) and must end with one of the provider's `allowedHostSuffixes`, defined in code per provider id. This prevents a tampered bundle from redirecting credentials.
- `minPollSeconds` (optional, integer seconds): provider minimum between logins for that protocol, e.g. Seznam POP3 `LOGIN-DELAY 300` observed 2026-12-09. The runtime uses `max(user interval, minPollSeconds, server-advertised LoginDelay)`; the server value read after login always wins if larger (`imap-pop3.md` section 4). It also delays the POP3 deletion verify reconnect.
- OAuth scope strings and the scope separator are **not** preset fields; they live in the OAuth provider registry. The registry must store a per-provider `scopeSeparator` (RFC 6749 §3.3 defines a space-delimited list, https://www.rfc-editor.org/rfc/rfc6749#section-3.3; Seznam documents comma, https://vyvojari.seznam.cz/oauth/doc).
- `username` placeholders: `%EMAILADDRESS%`, `%EMAILLOCALPART%` (same tokens as Thunderbird's autoconfig format for compatibility).

## 3. Lookup order for presets

1. Exact domain match in the preset bundle → preset.
2. MX suffix match (`mxSuffixes`) → preset (marks "hosted at <provider>"). This covers custom domains at Google Workspace, Microsoft 365, Fastmail, Seznam Email Profi, iCloud+ custom domains (**UNVERIFIED** MX for iCloud+ custom domains) and GMX.
3. Else run the autoconfig pipeline (`autoconfig.md`).

## 4. Integrity and update policy

Spec §7.5: "independent of application releases where practical, while protecting their integrity and preventing insecure authentication downgrades".

| Concern | Design |
| --- | --- |
| Baseline | The bundle is compiled in as an embedded resource. It is covered by Authenticode/notarization of the app binary (release pipeline). |
| Out-of-band updates (optional, off by default until an update host exists; no intermediary cloud backend for auth) | Fetch the bundle over HTTPS from a project-controlled static URL (e.g. GitHub release asset). Verify a detached **ECDSA P-256 / SHA-256** signature (`System.Security.Cryptography.ECDsa`, .NET built-in) against a public key compiled into the app. Reject the bundle if the signature fails, if `bundleVersion` ≤ installed, or if `minAppVersion` > current. |
| Anti-downgrade | When an updated bundle changes an existing provider: (a) `security` may not go from `tls` to `starttls`; (b) `oauth2` may not be removed while `password` is added; (c) `host` must stay within code-defined `allowedHostSuffixes`; (d) new `password` auth for a provider currently OAuth-only requires an app release. A violating provider entry is dropped and the embedded version is kept. Log at Warning. |
| Existing accounts | Preset changes never silently rewrite a configured account. Show "provider settings changed" with a diff and require user confirmation. Security-increasing changes may be suggested prominently. |
| Re-verification cadence | Before each release, re-verify every row in §1 against the cited sources and bump `verifiedOn`. Rows older than 12 months get flagged in CI (simple date check). |

## 5. Open items

- Outlook.com app passwords for IMAP/POP: whether they still work is **UNVERIFIED**. Treat as unsupported.
- Yahoo OAuth: requires a commercial access application. Decide whether to apply. Until then, Yahoo = app password only.
- Apple OAuth pilot: register interest (https://developer.apple.com/contact/request/icloud-oauth2/) if desired. Until then, iCloud = app password only.
- GMX OAuth: no official documentation found. Re-check periodically.
- Fastmail IMAP/POP OAuth scope string: not documented on https://www.fastmail.com/dev/. Needs testing or Fastmail confirmation before we enable Fastmail OAuth.
- Seznam POP3 + OAuth: not documented by Seznam, but the POP3 server advertises `OAUTHBEARER XOAUTH2` (live CAPA 2026-12-09). Test with a real `email`-scope token before enabling; until then IMAP only for OAuth.
- Seznam scope separator: test whether the authorize endpoint also accepts space-separated scopes (the doc says comma).

## 6. Implementation status (Phase 2, 2026-12-10)

- The bundle is `src/MailMonitor.Infrastructure/Resources/provider-presets.json` (embedded resource, `schemaVersion` 1), loaded by `ProviderPresetCatalog`. It contains only rows of §1 with an official source: `outlook-com`, `microsoft-365` (MX suffixes only), `gmail`, `google-workspace` (MX suffixes only), `yahoo` (domain `yahoo.com` only; country domains are **UNVERIFIED** and omitted), `icloud` (IMAP only), `gmx`, `gmx-com` (`gmx.com` only), `fastmail` (`fastmail.com` only, app password only; OAuth scope **UNVERIFIED**), `seznam`. STARTTLS fallbacks (GMX 143) are not shipped. Yahoo, Fastmail and GMX OAuth are not shipped (§5).
- **No remote preset updates in Phase 2.** Integrity relies on the signed application binary. The signed-update design of §4 is not implemented.
- The code-defined `allowedHostSuffixes` (§2) live in `ProviderPresetCatalog`; an entry with an unknown id, a host outside its suffixes, an IP literal, `security` other than `tls`/`starttls`, `oauth2` without `oauthRegistrationId`, unknown note keys or non-https source URLs is dropped and logged at Warning. Invalid JSON, comments, unknown properties or an unsupported schema version fail closed.
- `oauth2` in a preset is offered only if the OAuth registry has the referenced entry and that entry allows the host. The built-in registry has no `seznam` entry yet, so Seznam OAuth is currently not offered.
- Presets with `"verified": false` are supported by the loader; their proposals carry the `UnverifiedPreset` note and are never recommended or auto-applied. The shipped bundle currently has none.
- Notes are localization keys (`MailMonitor.Core.AccountSetup.DiscoveryNoteKeys`), localized in the Desktop `Strings.resx`/`Strings.cs.resx` (`Discovery_Note_*`) and shown on the wizard's results page (`AccountWizardViewModel`).
- Hosts of verified presets whose servers allow only OAuth 2.0 (`outlook-com`/`microsoft-365`: `outlook.office365.com`) never get a password: autoconfig/ISPDB `password-cleartext` entries for them are dropped (discovery step detail `password-refused-oauth-only-host`) and the wizard refuses a manual password for them (`ProviderPresetCatalogExtensions.IsOAuthOnlyHost`).
