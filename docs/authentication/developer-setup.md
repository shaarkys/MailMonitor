# Developer setup: your own Microsoft sign-in registration

Status: implemented for Microsoft (Phase 3, `MailMonitor.Authentication`). Verified 2026-12-13 against the Microsoft Learn
pages linked inline. Google: see [google.md](google.md).

Who needs this:

- **Developers and testers** who build MailMonitor from source. Source builds contain **no client ID**
  (`oauth-providers.json` ships `"clientId": null`; no Thunderbird, Outlook, PopMan or other third-party IDs are ever
  used). Without a registration, "Sign in with Microsoft" is unavailable and token requests fail with
  `TokenFailureKind.NotConfigured` and the message *"... Use a release build that ships the application's own
  registration, or switch the account to Advanced mode with your own client ID (see docs/authentication/developer-setup.md)."*
- **Advanced-mode users** who prefer their own Entra registration (for example, a company that wants the app under its
  own tenant's control).

End users of a release build with an application-owned registration do **not** need any of this.

Why OAuth is mandatory: Exchange Online (`outlook.office365.com`) and Outlook.com reject passwords and app passwords for
IMAP and POP ([microsoft.md §10](microsoft.md#10-legacy-password--app-password-status-for-microsoft)). The only way to
add such a mailbox is OAuth with SASL XOAUTH2.

## 1. Register the application in Microsoft Entra

Use https://entra.microsoft.com (any tenant you control; for publisher verification later, a work/school account in the
publisher's tenant is required — see §4).

1. **Entra ID → App registrations → New registration**
   - Name: e.g. `MailMonitor (dev – <your name>)`.
   - Supported account types: **Accounts in any organizational directory (Any Microsoft Entra ID tenant – Multitenant)
     and personal Microsoft accounts (e.g. Skype, Xbox)**. This is what the built-in `common` authority expects.
     If you choose a narrower audience, set the registration's `accountTypes`/`tenant` accordingly (§2.2), otherwise
     sign-in fails with AADSTS50194 / AADSTS500208 / AADSTS9002331.
   - Redirect URI: leave empty here.
2. **Authentication → Add a platform → Mobile and desktop applications.** Add exactly:

   | Redirect URI | Used by | Source |
   | --- | --- | --- |
   | `http://localhost` | System-browser loopback flow (macOS, Linux, Windows without WAM). MSAL listens on a random free port; Entra accepts any port for `http://localhost`. | [Using web browsers (MSAL.NET)](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers) ("System browser requires `http://localhost` redirect URI"; "MSAL.NET will find a random open port") |
   | `ms-appx-web://microsoft.aad.brokerplugin/<your client ID>` | Windows WAM broker. Must be in the **Mobile and desktop applications** section. | [Using MSAL.NET with WAM — Redirect URI](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam#redirect-uri) |

   Do not add `https://localhost`, `https://login.microsoftonline.com/common/oauth2/nativeclient` (embedded browsers;
   not used), a Web or SPA platform, or custom schemes. MailMonitor's registry validator rejects other redirect forms.
3. **Authentication → Advanced settings → Allow public client flows.** Microsoft documents this switch for device code,
   integrated Windows authentication and username/password flows
   ([Configure desktop apps](https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-configuration#enable-public-client-flow)),
   none of which MailMonitor uses. MailMonitor uses the authorization code flow with PKCE (browser) or WAM. Recommended:
   set it to **Yes** for development registrations — if token redemption fails with **AADSTS7000218** (*"must contain
   'client_assertion' or 'client_secret'"*), the registration is not treated as a public client and this switch is the
   documented fix ([microsoft.md §3](microsoft.md#3-app-registration-microsoft-entra-admin-center---step-by-step) step 3).
   Whether WAM/loopback strictly need it is **UNVERIFIED** (microsoft.md §11 item 2).
4. **Certificates & secrets: none.** A desktop app cannot keep a secret. MailMonitor refuses a `clientSecret` on MSAL
   registrations.
5. **API permissions → Add a permission → Microsoft Graph → Delegated permissions** (the Exchange IMAP/POP delegated
   permissions are listed under Microsoft Graph in the portal and in the
   [permissions reference](https://learn.microsoft.com/en-us/graph/permissions-reference)):

   | Permission | Needed for | Requested by MailMonitor as |
   | --- | --- | --- |
   | `IMAP.AccessAsUser.All` | IMAP accounts | `https://outlook.office.com/IMAP.AccessAsUser.All` |
   | `POP.AccessAsUser.All` | POP3 accounts | `https://outlook.office.com/POP.AccessAsUser.All` |
   | `offline_access` | refresh tokens (silent renewal) | added automatically by MSAL |
   | `openid`, `profile` | account identity (ID token) | added automatically by MSAL |

   Scope strings: [Authenticate an IMAP, POP or SMTP connection using OAuth](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth)
   (IMAP `https://outlook.office.com/IMAP.AccessAsUser.All`, POP `https://outlook.office.com/POP.AccessAsUser.All`;
   "available for both Microsoft 365 ... and Outlook.com users"). Do **not** add `SMTP.Send`, `Mail.Send`, `User.Read`
   or application permissions: MailMonitor never requests them, and its scope policy refuses send scopes and `/.default`
   even if a registry entry lists them. (`Mail.Read` / `Mail.ReadWrite` are only for the future Graph mode.)
6. Copy **Application (client) ID** from the Overview page. It is a public identifier, not a secret.

## 2. Give MailMonitor the client ID (no recompiling)

### 2.1 Developer file (standard mode with your ID)

Create `oauth-providers.local.json` in the **configuration directory** (`AppPaths.ConfigDirectory`; locations in
[configuration.md §2](../architecture/configuration.md#2-file-locations), e.g. `%APPDATA%\MailMonitor\` on Windows,
`~/.config/mailmonitor/` on Linux, `<exe dir>/Data/Config/` in portable mode). Strict JSON, no comments:

```json
{
  "providers": [
    {
      "id": "microsoft",
      "clientId": "00000000-0000-0000-0000-000000000000"
    }
  ]
}
```

Replace the placeholder GUID with your client ID. Effects: the built-in `microsoft` entry becomes configured, the WAM
redirect `ms-appx-web://microsoft.aad.brokerplugin/{clientId}` is filled in, and existing accounts with
`registrationId = "microsoft"` (standard mode) use your registration. Only `clientId`, `clientSecret` and `tenant` may be
overridden for built-ins; anything else rejects the override (logged as event 3000). Optionally add
`"tenant": "<tenant GUID or verified domain>"` to pin sign-in to one tenant.

Never commit this file.

### 2.2 Advanced mode (per account, user-defined registration)

Advanced registrations are stored in `settings.json` → `customOAuthRegistrations`
([configuration.md §3.8](../architecture/configuration.md#38-advanced-oauth-registrations)) and an account references
one through its existing binding — **no new account field is needed**:

```json
"authentication": {
  "kind": "OAuth2",
  "oAuth": { "registrationId": "my-entra-app", "mode": "Advanced", "providerAccountId": null }
}
```

with, at the top level of `settings.json`:

```json
"customOAuthRegistrations": [
  {
    "id": "my-entra-app",
    "displayName": "My Entra app (Microsoft)",
    "clientKind": "Msal",
    "clientId": "00000000-0000-0000-0000-000000000000",
    "authority": "https://login.microsoftonline.com/common",
    "tenant": null,
    "accountTypes": "Both",
    "redirectUris": [ "http://localhost", "ms-appx-web://microsoft.aad.brokerplugin/{clientId}" ],
    "resources": [
      {
        "id": "outlook-imap",
        "protocols": [ "Imap" ],
        "allowedHosts": [ "outlook.office365.com" ],
        "scopes": {
          "readOnly": [ "https://outlook.office.com/IMAP.AccessAsUser.All" ],
          "manage": [ "https://outlook.office.com/IMAP.AccessAsUser.All" ]
        }
      },
      {
        "id": "outlook-pop",
        "protocols": [ "Pop3" ],
        "allowedHosts": [ "outlook.office365.com" ],
        "scopes": {
          "readOnly": [ "https://outlook.office.com/POP.AccessAsUser.All" ],
          "manage": [ "https://outlook.office.com/POP.AccessAsUser.All" ]
        }
      }
    ],
    "emailDomains": []
  }
]
```

The same entry may instead be placed in `oauth-providers.local.json` (developer layer; it then cannot be edited from the
app). Validation (`OAuthRegistrationValidator`, `OAuthRegistrationInspector.ValidateCustom`):

- `authority` for `Msal` must be `https://login.microsoftonline.com/<tenant>` (Entra global cloud; one path segment:
  `common`, `organizations`, `consumers`, a tenant GUID or a verified domain). `tenant`, when set, replaces the segment.
  `accountTypes: "Personal"` turns `common` into `consumers`, `"WorkOrSchool"` into `organizations`.
- Endpoints https only; redirect URIs only the two forms above; no client secret; allowed hosts exact lower-case DNS names.
- **Genuine authorization server rule (checklist T3):** a non-built-in entry whose resources list a host of a built-in
  registration (here `outlook.office365.com`) must use the same client kind and authorization/token host as that
  built-in (`login.microsoftonline.com`). A custom server can therefore never obtain tokens that MailMonitor sends to
  Microsoft or Google.
- `id` must not collide with an existing registration (`microsoft`, `google`, developer entries).
- The UI shows the hosts that receive requests and tokens via `OAuthRegistrationInspector.DescribeRecipients`
  (authorization host, token host, revocation host, resource hosts) before the user confirms.

## 3. What happens at sign-in

- Windows: MSAL with the WAM broker (Windows account picker, Windows Hello, SSO); the desktop layer provides the parent
  window handle (`IParentWindowProvider`). WAM needs an interactive user session and the `ms-appx-web://...` redirect.
  "MSAL will automatically fallback to a browser if WAM cannot be used" ([WAM page](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam)).
- macOS/Linux: the system browser opens; MSAL listens on `http://localhost:<random port>`. The authorization code is
  protected by PKCE ("it cannot exchange it for a token because it needs a temporary secret that only your app knows, as
  described by the PKCE protocol", [Using web browsers](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers)).
  MSAL generates the PKCE verifier/challenge itself; MailMonitor does not configure it. That MSAL uses the `S256` method
  is stated in MSAL's source, not on that Learn page (**verify** in a spike by inspecting the authorization URL).
  MSAL cannot detect a closed browser tab, so sign-in is cancelled after 10 minutes (`MicrosoftAuthenticationOptions.InteractiveTimeout`).
- Outlook.com personal accounts: IMAP and POP are **off by default**; switch on "Let devices and apps use IMAP/POP" in
  Outlook.com settings first ([microsoft.md §6](microsoft.md#6-what-end-users-and-tenants-must-do-cannot-be-avoided-by-mailmonitor)).

## 4. What cannot be eliminated by app design

| Item | Who | Notes |
| --- | --- | --- |
| Consent screen on first sign-in | User | Lists IMAP/POP access and "maintain access" (offline_access). |
| Tenant admin consent | Work/school tenant admin | When user consent is disabled or limited to verified publishers (AADSTS65001 / 90094 / 90095), an admin must approve the app (Enterprise applications, admin-consent workflow, or the v2.0 admin-consent URL in [microsoft.md §6.2](microsoft.md#62-admin-consent-url-v20-endpoint)). |
| Publisher verification | Maintainers of a release registration | Requires a Microsoft AI Cloud Partner Program account and a verified publisher domain; registrations made with a personal Microsoft account cannot be verified. Unverified multitenant apps may be blocked by risk-based step-up consent in other tenants. [Publisher verification](https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview). |
| Conditional Access (MFA, compliant device, token protection, sign-in frequency) | User / admin | Satisfied in Microsoft's UI or not at all; device-bound policies generally need WAM (Windows). |
| IMAP/POP enabled for the mailbox | User (Outlook.com) / admin (Exchange Online) | A valid token still fails `AUTHENTICATE` otherwise. |

## 5. Revoking access

Microsoft offers no token revocation endpoint for public clients. "Disconnect" in MailMonitor removes the account from
the local MSAL cache (`IPublicClientApplication.RemoveAsync`). To revoke the consent itself, the user removes the app
in their Microsoft account's app permissions page (personal accounts) or in My Apps / by the admin in Enterprise
applications (work/school). The exact current URLs of those pages are **UNVERIFIED** (microsoft.md §11 item 6) and are
therefore not hard-coded in the app.

## 6. Troubleshooting quick reference

| Symptom / code | Cause | Fix |
| --- | --- | --- |
| "not available in this build ... no application registration" | No client ID | §2 |
| AADSTS50011 | Redirect URI missing | Add both URIs of §1 step 2 (the WAM one with your exact client ID) |
| AADSTS700016 | Wrong client ID or tenant | Check the ID / `tenant` |
| AADSTS7000218 | Not treated as public client | §1 step 3 |
| AADSTS50194 / 500208 / 9002331 | Account type mismatch | Make the registration multitenant + personal, or set `accountTypes`/`tenant` |
| AADSTS65001 / 90094 | Consent missing | Accept consent; admin consent in organizations |
| "Secure storage for Microsoft sign-in tokens is unavailable" | DPAPI/Keychain/Secret Service self-test failed | Fix the OS credential store (Linux: run and unlock GNOME Keyring/KWallet). There is no unprotected fallback. |
| `NO AUTHENTICATE failed` after a successful sign-in | IMAP/POP disabled for the mailbox | §3 last bullet |
