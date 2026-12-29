# Microsoft authentication (MSAL.NET, WAM, Entra registration)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: research baseline, verified 2026-12-09 against primary sources (links inline). Items marked **UNVERIFIED** could not be confirmed from a primary source and must be validated in a spike before being relied upon.

Scope: personal Microsoft accounts (outlook.com, hotmail.com, live.com, msn.com) and Microsoft Entra ID work/school accounts (Microsoft 365 / Exchange Online), for:

- Microsoft Graph v1.0 mail (preferred, see `docs/providers/microsoft-graph.md`)
- Outlook IMAP + OAuth (SASL XOAUTH2)
- Outlook POP3 + OAuth (SASL XOAUTH2)

No intermediary backend. All flows are OAuth 2.0 authorization code + PKCE run by MSAL.NET in the desktop process (public client). We never collect Microsoft passwords, never use ROPC, never bypass MFA/Conditional Access (spec section 7.1).

---

## 1. Package baseline

| Package | Latest stable (NuGet flat container, 2026-12-09) | Purpose |
| --- | --- | --- |
| `Microsoft.Identity.Client` | 4.93.0 | MSAL core, system-browser flow |
| `Microsoft.Identity.Client.Broker` | 4.93.0 | `WithBroker(BrokerOptions)` (WAM on Windows; also Linux/macOS brokers) |
| `Microsoft.Identity.Client.Extensions.Msal` | 4.93.0 | Cross-platform persistent token cache (`MsalCacheHelper`) |
| `Microsoft.Graph` (optional; typed HTTP client also acceptable) | 6.12.0 | Graph SDK |

Sources: `https://api.nuget.org/v3-flatcontainer/{id}/index.json` for each id; MSAL.NET GitHub releases list 4.93.0 published 2026-12-01 (https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/releases). Keep the three MSAL packages on the same version.

Do **not** reference `Microsoft.Identity.Client.Desktop` (embedded WebView2 browser): not needed, "not recommended" for .NET 6+ per the WAM package table (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam#package-availability), and RFC 8252 prefers external user agents.

---

## 2. Account types, authority, and one registration for everything

### 2.1 Authority choices

From https://learn.microsoft.com/en-us/entra/identity-platform/msal-client-application-configuration#authority:

| Authority | Accounts accepted |
| --- | --- |
| `https://login.microsoftonline.com/common/` | Work/school **and** personal MSA |
| `https://login.microsoftonline.com/organizations/` | Work/school only |
| `https://login.microsoftonline.com/consumers/` | Personal MSA only |
| `https://login.microsoftonline.com/{tenant-guid-or-domain}/` | Users of that tenant only (single-tenant / tenant-pinned) |

"The effective audience for your application will be the minimum (if there's an intersection) of the audience you set in your app and the audience that's specified in the app registration" (same page).

### 2.2 MailMonitor policy

- **Standard mode (app-owned registration):** register once with *Supported account types* = "Accounts in any organizational directory (Any Microsoft Entra ID tenant - Multitenant) and personal Microsoft accounts" (`signInAudience = AzureADandPersonalMicrosoftAccount`).
- **Interactive sign-in for a new account:** use `/common` (lets WAM show the OS account picker that includes MSA and work accounts; see section 4.1).
- **After sign-in, pin the authority to the account's home tenant** for all later silent/interactive calls of that account: `WithTenantId(account.HomeAccountId.TenantId)` on the request builder, or keep `/common` and pass the `IAccount` (MSAL routes by home account). Personal MSA accounts have home tenant `9188040d-6c67-4c5b-b112-36a304b66dad` (the MSA tenant). **UNVERIFIED** whether pinning is required for correctness; it is recommended because guest accounts in multiple tenants otherwise produce ambiguous tokens. Store `HomeAccountId.Identifier` (`{oid}.{tid}`) as the binding key.
- **Advanced mode (user-supplied registration):** the user enters client ID + tenant/authority (and optionally overrides endpoints) per account. Allowed authorities: `common`, `organizations`, `consumers`, tenant GUID, or verified domain. MailMonitor must surface AADSTS50194 / AADSTS500208 / AADSTS9002331 (section 8) as "your registration's supported account types do not match this account".
- Never infer "personal vs. work" from the email domain. Read it from the token result: `AuthenticationResult.TenantId` (MSA tenant GUID above = personal) and `Account.HomeAccountId.TenantId`.

---

## 3. App registration (Microsoft Entra admin center) - step by step

Prerequisite: an Entra tenant controlled by the publisher (MailMonitor project). Publisher verification requires that the app be registered with a **work or school account**; "Apps that are registered by using a Microsoft account can't be publisher verified" (https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview#requirements).

1. https://entra.microsoft.com -> Entra ID -> App registrations -> New registration.
   - Name: `MailMonitor` (provisional; final product name).
   - Supported account types: **Accounts in any organizational directory and personal Microsoft accounts**.
   - Redirect URI: skip here (added in step 2).
2. Authentication -> Add a platform -> **Mobile and desktop applications**. Add exactly:

   | Redirect URI | Used by | Source |
   |---|---|---|
   | `http://localhost` | MSAL system-browser loopback flow (MSAL picks a random free port; Entra accepts any port for `http://localhost`) | https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers#how-to-use-the-default-system-browser |
   | `ms-appx-web://microsoft.aad.brokerplugin/{client_id}` | Windows WAM broker (and WSL broker); must be in the "Mobile and desktop applications" section | https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam#redirect-uri |
   | `https://login.microsoftonline.com/common/oauth2/nativeclient` | Only if the Linux Microsoft SSO broker is enabled (optional; "MUST be enabled" for Linux broker) | https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/linux-dotnet-sdk#update-application-definition |
   | `msauth.com.msauth.unsignedapp://auth` or `msauth.<bundle-id>://auth` | Only if the macOS Company Portal broker is enabled (optional; not in v1) | Linux broker page table (`enable_broker_on_mac` row); MSAL Node macOS broker page https://learn.microsoft.com/en-us/entra/msal/javascript/node/brokering-macos |

   Do **not** add a "Web" or "SPA" platform. Do **not** add `https://localhost` (MSAL cannot listen on 443; same browser page).
   Embedded browser redirect URIs are not used.
3. Authentication -> Advanced settings -> **Allow public client flows**: leave **No** unless device-code flow is added later. MSAL docs tie this switch to device code / IWA / username-password flows (https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-configuration#enable-public-client-flow). If token redemption fails with **AADSTS7000218** ("The request body must contain the following parameter: 'client_assertion' or 'client_secret'", https://learn.microsoft.com/en-us/entra/identity-platform/reference-error-codes), the registration is not being treated as a public client; the documented mitigation is `allowPublicClient = true` / "Allow public client flows" (https://learn.microsoft.com/en-us/entra/msal/dotnet/advanced/exceptions/msal-error-handling#common-net-exceptions - note: that MSAL page still pairs this text with the older code 70002). **AADSTS70002** is a different error on the current Entra reference: "InvalidClient - Error validating the credentials. The specified client_secret does not match the expected value for this client" (same error-codes page); for a public client it means a secret was sent or the app is configured as confidential - treat as registration/config bug. **UNVERIFIED:** whether WAM/loopback flows need the switch with a Mobile-and-desktop platform present; verify in spike.
4. Certificates & secrets: **none**. A desktop client cannot keep a secret; MSAL public client needs none.
5. API permissions -> Add a permission -> Microsoft Graph -> **Delegated** permissions:

   | Permission (scope string) | Profile | Admin consent required (delegated) | Personal MSA | Delegated permission ID |
   |---|---|---|---|---|
   | `Mail.Read` | read-only monitoring | No | Yes | `570282fd-fa5c-430d-a7fd-fc8dc98a9dca` |
   | `Mail.ReadWrite` | mailbox management | No | Yes | `024d486e-b451-40bb-833d-3e66d98c5c73` |
   | `offline_access` | both (refresh tokens) | No | Yes in practice (standard OIDC scope); **not stated** on the permissions page | `7427e0e9-2fba-42fe-b0c0-848c9e6a8182` |
   | `openid` | both (ID token; MSAL adds automatically) | No | Yes in practice (standard OIDC scope); **not stated** on the permissions page | `37f7f235-527c-4136-accd-4a02d197296e` |
   | `profile` | both (ID token; MSAL adds automatically) | No | Yes (stated) | `14dad69e-099b-42c9-810b-d002981feec1` |
   | `email` | optional | No | Yes in practice (standard OIDC scope); **not stated** on the permissions page | `64a6cdd6-aab1-4aaf-94b8-3cc8405e90d0` |
   | `IMAP.AccessAsUser.All` (request as `https://outlook.office.com/IMAP.AccessAsUser.All`) | IMAP mode only | No | Yes | `652390e4-393a-48de-9484-05f9b1212954` |
   | `POP.AccessAsUser.All` (request as `https://outlook.office.com/POP.AccessAsUser.All`) | POP mode only | No | Yes | `d7b7f2d9-0f45-4ea1-9d42-e50810c06991` |

   Source for all rows: https://learn.microsoft.com/en-us/graph/permissions-reference (page updated 2026-12-03; every entry above states "AdminConsentRequired: No" for delegated. Only `Mail.Read`, `Mail.ReadWrite`, `profile`, `IMAP.AccessAsUser.All` and `POP.AccessAsUser.All` carry the sentence "The ... delegated permission is available for consent in personal Microsoft accounts"; the `offline_access`, `openid` and `email` entries do not - re-checked 2026-12-09). IMAP/POP scope strings: https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth.

   Not requested: `User.Read` (not needed, see 5.3), `Mail.Send`, `SMTP.Send` (sending is out of scope), `Mail.ReadBasic` (insufficient: excludes body, attachments and extended properties, https://learn.microsoft.com/en-us/graph/permissions-reference), `*.Shared` (shared mailboxes are a later feature), any Application permission.
   Listing permissions here is "static" configuration for admin-consent URLs; MSAL still requests scopes dynamically per call.
6. Branding & properties: set Publisher domain (DNS-verified, not `*.onmicrosoft.com` for verification), homepage, terms of service URL, privacy statement URL, logo (original artwork only).
7. Publisher verification (section 6).
8. Record: Application (client) ID. This GUID is **not a secret**; it ships in release builds (standard mode).

### 3.1 Developer local configuration

- Developers create their own registration (steps 1-5) in a dev tenant; never reuse Thunderbird, Outlook, PopMan or other third-party client IDs (binding amendment; spec section 2).
- Provide the client ID via user-secrets or environment variable at build/run time (e.g. `MAILMONITOR_MS_CLIENT_ID`) and/or the advanced-mode account dialog. Release builds embed the project's own client ID via the provider registry (see 9).
- Until publisher verification is done, users in other tenants may see an "unverified" warning or be blocked by risk-based step-up consent (section 6).

---

## 4. MSAL.NET public client construction

```csharp
// one IPublicClientApplication per (clientId, authority-family); reuse for app lifetime
var builder = PublicClientApplicationBuilder.Create(clientId)
    .WithAuthority("https://login.microsoftonline.com/common/")   // standard mode
    .WithRedirectUri("http://localhost")                          // system browser loopback
    .WithClientCapabilities(new[] { "cp1" })                     // CAE / claims challenges (section 7)
    .WithLogging(MsalLogBridge, LogLevel.Info, enablePiiLogging: false, enableDefaultPlatformLogging: false);

if (OperatingSystem.IsWindows())
{
    builder = builder
        .WithParentActivityOrWindow(() => mainWindowHwnd)          // REQUIRED for WAM
        .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows)
        {
            Title = "MailMonitor",
            ListOperatingSystemAccounts = false                     // do not enumerate all OS accounts by default
        });
}
IPublicClientApplication pca = builder.Build();
```

API facts (verified in source, `main` branch):

- `BrokerOptions.OperatingSystems` is a `[Flags]` enum: `None = 0`, `Windows = 1`, `Linux = 2`, `OSX = 4`; properties `Title`, `ListOperatingSystemAccounts`, `MsaPassthrough` (hidden, first-party only - **do not use**). https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client/ApiConfig/BrokerOptions.cs
- `WithParentActivityOrWindow(Func<IntPtr>)` exists for `NETFRAMEWORK || NET_CORE || NETSTANDARD` targets. https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client/AppConfig/PublicClientApplicationBuilder.cs
- `WithBroker(BrokerOptions)` is the extension in `Microsoft.Identity.Client.Broker` (`using Microsoft.Identity.Client.Broker;`). WAM requires MSAL.NET >= 4.52.0 (WAM page).
- `WithClientCapabilities(IEnumerable<string>)` is on `AbstractApplicationBuilder<T>`.
- MSAL always adds the reserved scopes `openid`, `profile`, `offline_access` (`OAuth2Value.ReservedScopes` in `OAuthConstants.cs`); do not pass them explicitly.

### 4.1 WAM (Windows)

Facts from https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam (updated 2026-11-02):

- Available on Windows 10 1703+ and Windows Server 2019+. "MSAL will automatically fallback to a browser if WAM cannot be used." On Mac, Linux and Windows < 10 / Server 2019 MSAL falls back to a browser.
- With an authority that includes personal accounts (`/common`) the user first sees the **Windows account picker**; with a tenant-specific authority or an audience that excludes MSA, a generic Microsoft prompt is shown instead.
- Parent window handle is **required** ("it is now required to provide the window handle").
- Must run in an interactive user session; WAM fails by design in a Windows service, Task Scheduler (unless running as the logged-in user) or `runas`.
- Silent sign-in with the Windows session account: `AcquireTokenSilent(scopes, PublicClientApplication.OperatingSystemAccount)` - MailMonitor uses this only when the user explicitly picks "Use my Windows account".
- Token protection: "WAM ensures that the refresh tokens are device bound" (WAM page). Caching consequence (verified in source, `TokenCache.ITokenCacheInternal.cs` on `main`, https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client/TokenCache.ITokenCacheInternal.cs): `ShouldCacheAccessToken` returns `msalAccessTokenCacheItem != null && tokenSource != TokenSource.Broker` on every target except iOS, i.e. **MSAL does not cache access tokens that came from the broker**; every `AcquireTokenSilent` for a WAM account goes to WAM. The refresh token stays in the broker (the device-bound RT is not handed to MSAL; the same source only saves an RT "if server returns the refresh token back"). Our MSAL cache file therefore holds account/ID-token metadata only for WAM accounts, not usable AT/RT secrets. **UNVERIFIED** that the broker response never includes an RT on any Windows build - spike: inspect a WAM-populated cache.
- ARM64 / packaging: see 4.3.
- WAM supports only Microsoft Entra ID / MSA; not third-party IdPs, B2C or ADFS (falls back to browser).

Getting the HWND from Avalonia: `TopLevel.GetTopLevel(control)?.TryGetPlatformHandle()` returns `IPlatformHandle` (or null); check `HandleDescriptor == "HWND"` then use `.Handle`. Sources: https://api-docs.avaloniaui.net/docs/M_Avalonia_Controls_TopLevel_TryGetPlatformHandle, https://docs.avaloniaui.net/docs/app-development/native-interop. On macOS the descriptor is `"NSWindow"`, on X11 `"XID"`. Call MSAL interactive APIs from the UI thread context of that window (**UNVERIFIED** whether WAM strictly requires the UI thread; marshalling to `Dispatcher.UIThread` is the safe default). If the handle is unavailable (window not yet shown), do not start interactive auth.

### 4.2 Non-Windows

- **Linux/macOS default: system browser** via loopback `http://localhost`. MSAL opens the browser with `xdg-open` on Linux (running under `sudo` throws) and `open <url>` on macOS (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers#linux-and-macos).
- MSAL cannot detect a closed browser tab: always pass a `CancellationToken` with a multi-minute timeout (same page) and a visible "Cancel sign-in" button.
- Customize the loopback result page with `SystemWebViewOptions` (`HtmlMessageSuccess`, `HtmlMessageError`, `BrowserRedirectSuccess`) via `.WithSystemWebViewOptions(...)`.
- **Linux broker** (Microsoft single sign-on for Linux, `microsoft-identity-broker` package): supported since MSAL.NET 4.69.1; needs the `nativeclient` redirect URI, `libx11`, `libsecret`, `libwebkit2gtk-4.1` (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/linux-dotnet-sdk). Typically present only on Intune-managed devices. v1: **off**; consider as opt-in for managed enterprise Linux later.
- **macOS broker** (Enterprise SSO plug-in shipped with Intune Company Portal; device must be enrolled): MSAL.NET changelog "Added MacOs Broker support" in 4.72.0 and "Add mac broker console app support" in 4.73.0 (https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/CHANGELOG.md). No MSAL.NET Learn page found (the guessed URL `.../desktop-mobile/macos-broker` returns 404 on 2026-12-09). MSAL Node docs: Company Portal must be installed and device enrolled, and msal-node does **not** fall back to browser (https://learn.microsoft.com/en-us/entra/msal/javascript/node/brokering-macos). v1: **off** (system browser). **UNVERIFIED** for MSAL.NET: thread requirements, fallback behaviour, redirect URI format.
- **Consequence for Conditional Access on Linux/macOS (browser path):** policies that can only be satisfied through a platform broker will block MailMonitor there. Token protection (CA session control "Require token protection for sign-in sessions") accepts only device-bound sign-in sessions, is enforceable on Exchange Online, SharePoint Online and Teams, is supported for native apps on Windows and (preview) macOS with the Enterprise SSO plug-in / Platform SSO on MDM-managed devices, and has no Linux support (https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-token-protection, updated 2026-08-20). The Windows deployment guide lists unbound status code `1008`: "the client isn't integrated with the platform broker, such as Windows Account Manager (WAM)", and Microsoft recommends pairing it with "Block access from unknown platforms" and "Require device compliance for all known platforms" (https://learn.microsoft.com/en-us/entra/identity/conditional-access/deployment-guide-token-protection-windows, updated 2026-11-02). That guide publishes an allow-list of Microsoft apps; **UNVERIFIED** whether a third-party MSAL+WAM public client satisfies token protection (the guide lists only Microsoft apps) - spike with a token-protection CA policy in a test tenant. Device-compliance / domain-joined requirements (AADSTS53000/53001) generally need the broker (WAM, or Company Portal / Linux broker) to present device identity; with the system browser they are expected to fail. **UNVERIFIED** for MSAL.NET + browser on macOS/Linux. User message: "Your organization requires a managed device and a supported sign-in broker; this platform/configuration cannot meet it."

### 4.3 Broker native runtime packaging (Windows WAM)

Verified from NuGet (2026-12-09): `Microsoft.Identity.Client.Broker` 4.93.0 depends on `Microsoft.Identity.Client` 4.93.0 and `Microsoft.Identity.Client.NativeInterop` **0.20.7** (dependency groups `.NETFramework4.6.2` and `.NETStandard2.0`; nuspec at `https://api.nuget.org/v3-flatcontainer/microsoft.identity.client.broker/4.93.0/microsoft.identity.client.broker.nuspec`). Newest NativeInterop on the flat container is 0.20.8; do not pin it separately unless the Broker package requires it. Contents of `microsoft.identity.client.nativeinterop.0.20.7.nupkg` (listed, not executed):

| RID asset | File |
| --- | --- |
| `runtimes/win-x64/native` | `msalruntime.dll` |
| `runtimes/win-x86/native` | `msalruntime_x86.dll` |
| `runtimes/win-arm64/native` | `msalruntime_arm64.dll` |
| `runtimes/linux-x64/native` | `libmsalruntime.so` (no linux-arm64 asset) |
| `runtimes/osx-x64/native`, `runtimes/osx-arm64/native` | `msalruntime.dylib`, `msalruntime_arm64.dylib` |
| `lib/` | `net462`, `netstandard2.0`, `net9.0` managed wrappers |

The package's `buildtransitive` targets only special-case MAUI on macOS; for other apps the standard NuGet `runtimes/{rid}/native` resolution applies.

Publish rules for MailMonitor (Avalonia, .NET 10):

- Publish per RID (`win-x64`, `win-arm64`; `win-x86` only if we ship x86). A RID-specific publish copies only that RID's `msalruntime*.dll`; a portable (RID-less) publish keeps the `runtimes/` tree.
- Single-file: native libraries are **not** bundled into the single file by default; either ship them next to the exe or set `IncludeNativeLibrariesForSelfExtract=true` (extracts to disk at startup) (https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview#native-libraries). **UNVERIFIED** whether MSAL's NativeInterop loader finds the extracted DLL in all cases - spike.
- Trimming/NativeAOT: **UNVERIFIED** trim-compatibility of `Microsoft.Identity.Client`, `.Broker` and `.NativeInterop`; until a spike shows zero trim warnings and working WAM sign-in, publish untrimmed (or root these assemblies).
- ARM64: the `win-arm64` native asset exists (packaging verified), but **runtime WAM behaviour on Windows on ARM remains UNVERIFIED** - no Learn statement found; validate on real ARM64 hardware before release. If `msalruntime` fails to load, MSAL is expected to throw (not silently use the browser) - **UNVERIFIED**; MailMonitor must catch broker-initialization failures, log them, and offer "Use browser sign-in instead" explicitly.

---

## 5. Scopes and token-audience separation

### 5.1 Scope sets (one resource per request)

The Microsoft identity platform issues an access token for **one resource** per request; scopes for different resources cannot be combined into one token. Pre-consent other resources with `.WithExtraScopesToConsent(...)` on `AcquireTokenInteractive`, then acquire each resource's token silently (https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/acquiring-tokens-interactively; https://learn.microsoft.com/en-us/entra/msal/javascript/browser/resources-and-scopes).

| Protocol profile | Resource (token `aud`) | Scopes passed to MSAL |
| --- | --- | --- |
| Graph read-only | Microsoft Graph | `https://graph.microsoft.com/Mail.Read` |
| Graph management | Microsoft Graph | `https://graph.microsoft.com/Mail.ReadWrite` |
| Microsoft IMAP + OAuth | Exchange Online (`https://outlook.office.com`) | `https://outlook.office.com/IMAP.AccessAsUser.All` |
| Microsoft POP3 + OAuth | Exchange Online (`https://outlook.office.com`) | `https://outlook.office.com/POP.AccessAsUser.All` |

Rules:

- Always use the fully qualified scope (`https://graph.microsoft.com/...`) so the resource is unambiguous. (Thunderbird's registry also fully qualifies Graph scopes, see 9.2.)
- The same `outlook.office.com` IMAP/POP scope strings serve Microsoft 365 **and** Outlook.com personal accounts: "OAuth2 support for IMAP, POP, and SMTP protocols as described below is available for both Microsoft 365 ... and Outlook.com users" (IMAP/POP OAuth page). There is no separate `outlook.office365.com` delegated scope for user sign-in; `https://outlook.office365.com/.default` appears only in the client-credentials (app-only) section, which MailMonitor does not use. The legacy Live `wl.imap` scope is not documented on any current Microsoft page found; **do not use** (UNVERIFIED/obsolete).
- A Graph token **cannot** authenticate IMAP/POP and vice versa (different `aud`). The auth subsystem returns tokens typed by `(accountId, resource, scopeSet)`; protocol code requests a token by resource enum, never by raw scope string.
- SMTP is not needed (no sending).

### 5.2 Upgrading read-only -> management

Switching an account from `Mail.Read` to `Mail.ReadWrite` is incremental consent: call `AcquireTokenInteractive([Mail.ReadWrite]).WithAccount(account)`. Do not silently request `Mail.ReadWrite` for read-only accounts. Downgrade = stop requesting the broader scope; revocation of a granted scope is done by the user at https://account.live.com/consent/Manage (MSA) or by the user/admin in My Apps / Enterprise apps (work). **UNVERIFIED:** exact current MSA consent management URL.

### 5.3 Identity of the signed-in user (no `User.Read`)

`User.Read` is only needed to call `GET /me` on Graph. For display name and address use the ID token MSAL already obtains:

- `AuthenticationResult.Account.Username` = `preferred_username` claim (UPN/email for work accounts; the MSA sign-in name for personal accounts).
- `AuthenticationResult.ClaimsPrincipal` exposes `name`, `preferred_username`, `oid`, `tid`; `email` only if the `email` scope was consented and the claim exists.
- For IMAP/POP XOAUTH2 `user=` use the mailbox SMTP address entered/confirmed by the user, defaulting to `preferred_username`. (`preferred_username` is documented as mutable and not for authorization decisions; we use it only as a display/login hint, never as the account key. Key = `HomeAccountId.Identifier`.)

---

## 6. What end users and tenants must do (cannot be avoided by MailMonitor)

| Situation | Who | What happens / what they must do | Source |
| --- | --- | --- | --- |
| First sign-in, personal MSA | User | Consent screen listing requested permissions; accept. | permissions reference (MSA-consentable) |
| First sign-in, work account, default tenant settings | User | User can self-consent to `Mail.Read`/`Mail.ReadWrite`/`IMAP.AccessAsUser.All`/`POP.AccessAsUser.All` (all "Admin consent required: No"), **if** the tenant's user-consent policy allows it. | https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/configure-user-consent |
| Tenant disabled user consent, or allows it only for verified publishers / low-impact permissions (`microsoft-user-default-low`) | Admin | User sees "Need admin approval" (AADSTS65001 / AADSTS90094 / AADSTS90095). Admin grants tenant-wide consent via Enterprise apps, an admin-consent-workflow request, or the v2.0 admin consent endpoint (6.2). | configure-user-consent page; error codes page; https://learn.microsoft.com/en-us/entra/identity-platform/v2-admin-consent |
| Microsoft-managed default consent policy | Admin | Microsoft keeps tightening the managed policy. MC1304287 (published 2026-05-08, rollout June-July 2026) added 8 delegated permissions (Contacts.*, People.Read, Tasks.*) - **Mail.* / IMAP / POP not listed**. Mail permissions may be added later: monitor Message Center. | https://mc.merill.net/message/MC1304287 (third-party mirror of Microsoft Message Center) |
| App requires user assignment | Admin | Admin must consent and assign users; otherwise AADSTS50105. | configure-user-consent note; error codes |
| Unverified multitenant publisher + risk-based step-up consent enabled | User/Admin | Since Nov 2020, users can't consent to most newly registered multitenant apps that aren't publisher-verified when risk-based step-up consent is enabled; warning on consent screen. | https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview |
| Conditional Access (MFA, compliant device, location, sign-in frequency, token protection) | User | Must satisfy the policy in the Microsoft UI (WAM or browser). Device compliance (AADSTS53000) requires Intune enrollment; MailMonitor cannot help. Blocked (AADSTS53003) means the admin must change policy. | error codes page |
| "Block legacy authentication" CA policy | Admin | Does not affect OAuth IMAP/POP (OAuth is modern auth). App passwords / basic auth to Exchange Online are impossible anyway (section 10). | https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-basic-authentication-exchange-online |
| IMAP/POP disabled for the mailbox | Admin / user | Exchange Online: "By default, POP3 and IMAP4 are enabled for all users", but "If you've enabled *security defaults* in your organization, POP3 and IMAP4 are automatically disabled"; admin enables per mailbox (EAC or `Set-CASMailbox`). Outlook.com personal: "POP & IMAP access is disabled by default" - **both** protocols. The user must open Settings > Mail > Forwarding and IMAP and switch on "Let devices and apps use IMAP" (IMAP+OAuth mode) or "Let devices and apps use POP" (POP+OAuth mode), then Save. MailMonitor's IMAP/POP onboarding for personal accounts must show this step **before** first connect; otherwise a valid token still yields `NO AUTHENTICATE failed` / `-ERR Authentication failure`. Not needed for Graph mode. | https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4 (updated 2026-12-04); https://learn.microsoft.com/en-us/exchange/recipients-in-exchange-online/manage-user-mailboxes/managing-email-apps-for-user-mailboxes ; https://support.microsoft.com/en-us/office/pop-imap-and-smtp-settings-for-outlook-com-d088b986-291d-42b8-9564-9c414e2aa040 (re-checked 2026-12-09) |
| Token protection CA policy, device compliance / domain-join CA | User/Admin | Requires a registered/managed device and a broker-integrated client (WAM on Windows; Enterprise SSO plug-in on managed macOS; no Linux support). On browser-only paths MailMonitor cannot satisfy these; user must use a supported device/platform or admin must exclude the app. See 4.2. | https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-token-protection ; https://learn.microsoft.com/en-us/entra/identity/conditional-access/deployment-guide-token-protection-windows |
| CA sign-in frequency | User | Periodic interactive re-sign-in in an always-running monitor; see 7.3. | https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-session-lifetime |
| Tenant restricts apps via Exchange application access policies / RBAC for apps | Admin | Applies to application permissions; MailMonitor uses delegated permissions only, so not applicable. | permissions reference (Mail.Read notes) |

### 6.1 Publisher verification (release prerequisite)

Requirements (https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview#requirements):

- Microsoft AI Cloud Partner Program (CPP, formerly MPN) account, verified, partner global account (PGA); Partner One ID (location IDs not accepted).
- App registered with a work/school account in an Entra tenant associated with the PGA; publisher domain set (DNS-verified custom domain; not `*.onmicrosoft.com`); CPP verification e-mail domain matches publisher domain or a verified custom domain.
- Initiating user: Application Administrator or Cloud Application Administrator in Entra and CPP Partner Admin or Account Admin in Partner Center; signs in with MFA; accepts Microsoft identity platform for developers Terms of Use.
- No cost. Not available in national clouds.

Blocker for public release: the project needs a legal entity with a CPP account and a verified domain. Until then, ship standard mode only to testers and document advanced mode (own client ID).

### 6.2 Admin consent URL (v2.0 endpoint)

Source: https://learn.microsoft.com/en-us/entra/identity-platform/v2-admin-consent (updated 2026-12-05). Use the v2.0 form (not the v1 `/{tenant}/adminconsent?client_id=` form):

```text
https://login.microsoftonline.com/{tenant}/v2.0/adminconsent
    ?client_id={client_id}
    &scope=https://graph.microsoft.com/Mail.ReadWrite https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/POP.AccessAsUser.All offline_access openid profile
    &redirect_uri={a registered redirect URI, exact match}
    &state={random}
```

- `tenant`: required; tenant GUID or verified domain (or `organizations`). "Do not use 'common', as personal accounts cannot provide admin consent except in the context of a tenant." Personal MSA accounts never need admin consent.
- `scope`: required; "either static (using `/.default`) or dynamic scopes". MailMonitor generates the URL with the **dynamic** scope list that matches what the tenant will use, and must cover **both resources** - Graph (`Mail.Read` or `Mail.ReadWrite`) and, if IMAP/POP modes are used, the `https://outlook.office.com/...AccessAsUser.All` scopes - otherwise users still hit AADSTS65001 for the uncovered resource. The Learn example lists Graph scopes only; **UNVERIFIED** whether one admin-consent request may mix scopes of two resources - if Entra rejects it, generate one URL per resource (Graph, then outlook.office.com) and have the admin open both. Alternative: `https://graph.microsoft.com/.default` consents to all *statically configured* permissions in the registration (step 5), which include the outlook.office.com ones if they are listed there; **UNVERIFIED** whether a single `/.default` for one resource consents the other resource's static permissions in practice - prefer the explicit dynamic list.
- `redirect_uri`: required, must exactly match a registered URI. Desktop: `http://localhost` is registered; the admin's browser lands on a localhost page that MailMonitor does not need to receive (success is visible in the browser URL `admin_consent=True`). **UNVERIFIED** whether loopback without a listening port shows a usable result page; alternative: show the URL as copyable text and let the admin check Enterprise apps afterwards.
- "Never use the tenant ID value of the `tenant` parameter [in the response] to authenticate or authorize users."

---

## 7. Token acquisition, silent refresh, claims challenges

### 7.1 Canonical flow

```text
GetTokenAsync(accountKey, resource):
  scopes = ScopeSetFor(account.Profile, resource)
  account = (await pca.GetAccountsAsync()).Single(a => a.HomeAccountId.Identifier == accountKey)
  try   AcquireTokenSilent(scopes, account).ExecuteAsync(ct)
  catch MsalUiRequiredException ex:
        mark account "Sign-in required" (reason = ex.Classification / ex.ErrorCode)
        background poller: STOP, do not pop UI
        user clicks "Sign in again" ->
          AcquireTokenInteractive(scopes).WithAccount(account)
              .WithClaims(ex.Claims)                    // pass through if non-empty
              [.WithExtraScopesToConsent(otherResourceScopes)]
              .ExecuteAsync(ctWithTimeout)
          verify result.Account.HomeAccountId.Identifier == accountKey  // reject account switch
```

- Never call interactive APIs from the background poller (WAM best practices: "Invoke authentication based on user action").
- After interactive success, **verify** the returned account matches the expected account; if the user picked another account in the picker, do not attach the token to the old account (spec: token/account association).
- Steering the picker (WAM and browser): for re-auth of a known account pass `.WithAccount(account)` (the `IAccount` from `GetAccountsAsync()`); if no `IAccount` is available (e.g. cache lost) pass `.WithLoginHint(storedUsername)`. Both are public methods of `AcquireTokenInteractiveParameterBuilder` (https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client/ApiConfig/AcquireTokenInteractiveParameterBuilder.cs). Neither *forces* the account: the user can still choose another one, so the `HomeAccountId.Identifier` check above is mandatory in every interactive path, including `.WithExtraScopesToConsent(...)` (Learn example pairs `.WithAccount(...)` with `.WithExtraScopesToConsent(...)` then acquires the second resource with `AcquireTokenSilent(scopes, account)`, https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/acquiring-tokens-interactively). On mismatch: discard the result, do not call `RemoveAsync` on the unexpected account if it belongs to another configured MailMonitor account, and show "You signed in as X, but this account is Y". For new-account onboarding (no expected key) the returned account becomes the key; reject it if it equals an already-configured account key.
- `MsalUiRequiredException.Classification` values and handling: `BasicAction`, `AdditionalAction`, `MessageOnly`, `ConsentRequired`, `UserPasswordExpired`, `PromptNeverFailed`, `AcquireTokenSilentFailed`, `None` (https://learn.microsoft.com/en-us/entra/msal/dotnet/advanced/exceptions/msal-error-handling). For `MessageOnly` an interactive call shows Microsoft's explanation and returns `AuthenticationCanceledError`; treat as "user informed", keep account in error state.
- MSAL retries once on HTTP 5xx; for HTTP 429 / `temporarily_unavailable` read `MsalServiceException.Headers.RetryAfter` and back off (same page).

### 7.2 CAE and claims challenges (Graph)

- Declare `cp1` via `WithClientCapabilities(new[] {"cp1"})`; Graph sends claims challenges only to clients that declare it (https://learn.microsoft.com/en-us/entra/identity-platform/claims-challenge#client-capabilities).
- Graph returns `401` + `WWW-Authenticate: Bearer ... error="insufficient_claims", claims="<base64>"`.
- Extract with `WwwAuthenticateParameters.GetClaimChallengeFromResponseHeaders(response.Headers)` (MSAL public API, `PublicAPI.Shipped.txt`), then `AcquireTokenSilent(...).WithClaims(claims)`; on `MsalUiRequiredException` go interactive with `.WithClaims(claims)` (user-initiated). Do not retry the Graph call with the old token.
- IMAP/POP have no claims-challenge channel: an `AUTHENTICATE` failure (`NO AUTHENTICATE failed` / `-ERR Authentication failure`) after a fresh token means: force-refresh once (`.WithForceRefresh(true)`), then mark "Sign-in required"; never loop.

#### CAE side effects of declaring `cp1`

- "Token lifetime increases to long-lived, up to 28 hours, in CAE sessions"; "the configurable token lifetime policy isn't honored for clients negotiating CAE-aware sessions"; non-CAE clients keep the default 1 hour. Revocation is driven by critical events (account disabled/deleted, password change/reset, MFA enabled, admin token revocation, high user risk) and, for Exchange Online / SharePoint Online / Teams / Graph, by in-service Conditional Access evaluation (location/IP). With CAE "a resource provider can reject a token when it isn't expired" and signals it via a claim challenge. Source: https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-continuous-access-evaluation (updated 2026-04-08).
- `cp1` is declared per `IPublicClientApplication`, not per resource, so Exchange Online (outlook.office.com) tokens used for IMAP/POP may also be long-lived (up to 28 h) and revocable server-side. **UNVERIFIED**: whether the Exchange IMAP/POP endpoints enforce CAE revocation at `AUTHENTICATE` time and whether already-authenticated IMAP/POP sessions are terminated on a critical event (the CAE page lists Office/Outlook client support only; IMAP/POP are not mentioned).
- Expected IMAP/POP symptom of a revoked-but-unexpired token: plain `NO AUTHENTICATE failed.` / `-ERR Authentication failure` with no claims (indistinguishable from other causes). Handling: (1) `AcquireTokenSilent(...).WithForceRefresh(true)` once - for a CAE revocation Entra then re-evaluates and either issues a new token or returns `MsalUiRequiredException` (claims/interaction); (2) retry `AUTHENTICATE` once; (3) still failing -> run the cause list in `docs/providers/microsoft-graph.md` section 9 and mark the account. Never retry in a loop.
- Proactive refresh: MSAL silently returns the cached token until near expiry, so a long-lived revoked token would be retried on every poll. For IMAP/POP, MailMonitor caps reuse: open a new authenticated session per poll cycle (no session older than 1 h) and use `WithForceRefresh(true)` when the cached token was issued more than ~1 h ago (track `AuthenticationResult` acquisition time per `(account, resource)`). With WAM, MSAL does not cache ATs (9.1); WAM's own AT caching behaviour is **UNVERIFIED**. Rate-limit force refreshes (min. 5 min apart per account/resource) to avoid STS throttling.
- Option if spikes show problems: a second `IPublicClientApplication` *without* `cp1` for the outlook.office.com resource (same client ID, separate cache file) would get 1 h tokens; **UNVERIFIED** interaction with WAM account sharing - not the default.

### 7.3 Refresh-token and session lifetime (always-running monitor)

| Item | Value | Source |
| --- | --- | --- |
| Refresh-token default lifetime | "24 hours for single-page applications ... 90 days for all other scenarios" (desktop public client = 90 days); "Refresh tokens replace themselves with a fresh token upon every use" | https://learn.microsoft.com/en-us/entra/identity-platform/refresh-tokens (updated 2026-12-08) |
| Inactivity | `MaxInactiveTime` 90 days; `MaxAgeSingleFactor` / `MaxAgeMultiFactor` "Until-revoked"; not configurable since 2021-01-30 | https://learn.microsoft.com/en-us/entra/identity-platform/configurable-token-lifetimes |
| Revocation | RTs "can be revoked by the sign-in service at any time"; password change by user / SSPR / admin reset revokes password-based tokens (table on the refresh-tokens page) | refresh-tokens page |
| CA sign-in frequency | Entra default "is a rolling window of 90 days"; a CA sign-in-frequency policy (e.g. every N hours/days, or "every time") forces interactive re-authentication; the app "must handle the failed token refresh and prompt the user to sign in again" | https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-session-lifetime (updated 2026-11-02) |
| Personal MSA | The refresh-tokens page does not state a separate MSA value; treat as 90-day sliding **UNVERIFIED** for MSA. | - |

Consequences:

- A monitor polling every few minutes keeps the 90-day inactivity window sliding indefinitely; accounts not polled for >90 days (disabled account, app not run) need interactive sign-in (`AADSTS700082`/`AADSTS70008` -> `MsalUiRequiredException`).
- Tenants with sign-in-frequency CA will periodically force "Sign-in required" (e.g. every 8 h / daily). MailMonitor shows a non-modal per-account banner + optional tray notification, stops polling only that account, and never pops sign-in UI from the background (7.1). On Windows with WAM, sign-in-frequency may be satisfied by the device PRT without visible prompts (session-lifetime page example with PRT refresh) - outcome for third-party apps **UNVERIFIED**.
- Do not interpret "Sign-in required" as a credential error; record `Classification` and AADSTS code for diagnostics.

---

## 8. Error handling matrix (actionable messages)

Rule: branch on exception type, `MsalError` constant, `Classification`, and the AADSTS number parsed from `MsalServiceException.ErrorCode`/message - but do not branch on `error_description` text (https://learn.microsoft.com/en-us/entra/identity-platform/reference-error-codes#handling-error-codes-in-your-application). Always log correlation ID (`MsalException.CorrelationId`) and timestamp; never log tokens.

| Code | Meaning (Microsoft) | MailMonitor action / user message |
| --- | --- | --- |
| AADSTS50076 | MFA required due to CA/admin/location change | Interactive (user-initiated). "Your organization requires additional verification. Click Sign in." |
| AADSTS50079 | User must register for MFA | Interactive; Microsoft UI guides enrollment. |
| AADSTS50158 | External security challenge (ToU, third-party MFA) | Interactive. |
| AADSTS53000 | CA requires compliant device | No in-app fix. "Your organization only allows managed devices. Enroll this device (e.g. Intune Company Portal) or contact IT." Retry via WAM on Windows. |
| AADSTS53001 | CA requires domain-joined device | Same: contact IT. |
| AADSTS53003 | Blocked by Conditional Access | "Your organization's policy blocks this app. Contact your administrator." No retry loop. |
| AADSTS65001 | Consent missing (DelegationDoesNotExist) | Interactive consent; if it repeats -> show admin-consent instructions and URL. |
| AADSTS65004 | User declined consent | "Permission is required to monitor this mailbox." |
| AADSTS90094 / AADSTS90095 | Admin consent required / admin consent workflow request | "An administrator must approve MailMonitor for your organization." Offer copyable admin-consent URL; link to docs. |
| AADSTS50105 | User not assigned to app | "Your administrator must assign you to MailMonitor." |
| AADSTS50020 / AADSTS16000 | Account from another IdP doesn't exist in tenant | Authority/tenant mismatch (tenant-pinned registration with external/MSA user). "This account can't sign in with the configured registration." |
| AADSTS500208 | Domain not valid for account type (e.g. MSA into work-only) | Advanced mode: "Your registration doesn't allow personal accounts." |
| AADSTS50194 | App not multitenant but `/common` used | Advanced mode: use tenant authority or make app multitenant. |
| AADSTS9002331 | App configured for MSA-only; request not sent to `/consumers` (per Microsoft Q&A; **not listed** on the error-codes page) | Advanced mode: "Your registration only allows personal accounts; use authority `consumers`." |
| AADSTS700016 | Application not found in directory / wrong tenant | Wrong client ID or tenant. Advanced mode: check client ID; standard mode: report bug. |
| AADSTS50011 | Redirect URI mismatch | Registration missing `http://localhost` or the WAM URI. Developer/advanced-mode message naming the exact URI to add. |
| AADSTS70011 | Invalid scope | Bug or bad advanced config; log scope set. |
| AADSTS7000218 | "The request body must contain the following parameter: 'client_assertion' or 'client_secret'" | Registration not treated as public client: set "Allow public client flows" / `allowPublicClient` (see 3 step 3). Advanced mode: name the setting in the message. |
| AADSTS70002 | "InvalidClient - Error validating the credentials. The specified client_secret does not match the expected value for this client" (current Entra reference; the MSAL.NET error page still pairs 70002 with the 7000218 text) | Config bug: a secret was sent or the app is configured as confidential. Log, do not retry; advanced mode: "Your registration is configured as a confidential client." |
| AADSTS70008 / AADSTS700082 | Refresh token expired due to inactivity | Silent -> `MsalUiRequiredException`; "Sign in again". |
| AADSTS50173 | Grant revoked (password changed/reset) | "Sign in again." |
| AADSTS50055 | Password expired | Interactive lets user reset. |
| AADSTS50057 | User disabled | "This account is disabled." Stop polling. |
| AADSTS50126 | Invalid username/password | Only seen inside Microsoft UI; no app action. |
| `authentication_canceled` (MsalClientException) | User closed browser/WAM or cancelled | Return to account dialog, no error dialog. |
| MSAL client 5376 "At least one scope..." | WAM needs a resource scope besides OIDC scopes | Bug: always include a resource scope (WAM troubleshooting section). |
| `MsalCachePersistenceException` | Secure storage unavailable | Fail closed (section 9.1). |
| HTTP 429/5xx from STS | Throttled/outage | Honour `Retry-After`; exponential backoff with cap; no tight loops. |

Error code meanings: https://learn.microsoft.com/en-us/entra/identity-platform/reference-error-codes (updated 2026-12-05). Microsoft states codes "are subject to change at any time"; keep the mapping table data-driven and default unknown codes to "Sign-in failed (AADSTSxxxxx). Details in log."

---

## 9. Token cache and the provider registry

### 9.1 Persistent cache (fail closed)

Use `Microsoft.Identity.Client.Extensions.Msal` (https://learn.microsoft.com/en-us/entra/msal/dotnet/how-to/token-cache-serialization?tabs=desktop):

```csharp
var props = new StorageCreationPropertiesBuilder("msal_ms.cache", cacheDir)
    .WithMacKeyChain(serviceName: "MailMonitor.MSAL", accountName: "MSALCache")
    .WithLinuxKeyring(
        schemaName: "app.mailmonitor.msal",
        collection: MsalCacheHelper.LinuxKeyRingDefaultCollection,   // "default" = persisted
        secretLabel: "MailMonitor Microsoft token cache",
        attribute1: new KeyValuePair<string,string>("Product", "MailMonitor"),
        attribute2: new KeyValuePair<string,string>("Version", "1"))
    // NEVER: .WithUnprotectedFile() / .WithLinuxUnprotectedFile()
    .Build();

var helper = await MsalCacheHelper.CreateAsync(props);
helper.VerifyPersistence();          // throws MsalCachePersistenceException if encryption/keyring unusable
helper.RegisterCache(pca.UserTokenCache);
```

Behaviour (verified in source: `MsalCacheHelper.cs`, `StorageCreationPropertiesBuilder.cs`, `DpApiEncryptedFileAccessor.cs`, `Shared/Linux/Libsecret.cs` on `main`):

| OS | Storage | Notes |
| --- | --- | --- |
| Windows | File encrypted with DPAPI, `DataProtectionScope.CurrentUser` | Per-user; roaming profile caveats. |
| macOS | Keychain item (service/account names) | |
| Linux | libsecret (`libsecret-1.so.0`) Secret Service keyring | Fails on headless/SSH sessions without a keyring daemon. |

- Plaintext is **opt-in only**: `WithUnprotectedFile()` / `WithLinuxUnprotectedFile()` ("WARNING Secrets are stored in PLAINTEXT!"). MailMonitor must never call them. There is no automatic plaintext fallback unless those are set.
- `VerifyPersistence()` "Performs a write -> read -> clear ... and throws an MsalCachePersistenceException if something goes wrong" and "Should never fail on Windows and Mac". On failure: do **not** register a persistent cache; run with in-memory cache for this session only, show "Secure credential storage unavailable - you will need to sign in each time the app starts", and on Linux point to installing/unlocking a Secret Service provider (GNOME Keyring / KWallet). Do not silently degrade.
- `LinuxKeyRingSessionCollection` ("session") is in-memory and lost at logout: not used.
- One cache file per `clientId` (standard vs. each advanced registration) so different registrations never share refresh tokens. Cache directory under the per-user app data dir.
- Use the MSAL cache for refresh tokens; do not extract or persist Microsoft refresh tokens ourselves (spec section 11).
- With WAM, neither refresh tokens nor access tokens live in our cache file: MSAL skips caching broker-sourced access tokens (`ShouldCacheAccessToken` returns `... && tokenSource != TokenSource.Broker` on all non-iOS targets, comment "Don't cache access tokens from broker", https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client/TokenCache.ITokenCacheInternal.cs) and the device-bound RT stays in WAM (4.1). The file holds account/ID-token metadata only, so every `AcquireTokenSilent` for a WAM account is a broker call. Fail-closed consequence: if `VerifyPersistence()` fails on Windows with WAM active, sign-in still persists in the broker; MailMonitor still must not write an unprotected cache, and must re-resolve the `IAccount` via `GetAccountsAsync()` (WAM can enumerate the app's accounts) - **UNVERIFIED** that account lookup works without the MSAL cache file; spike.
- Cross-process access: `MsalCacheHelper` wraps every cache read/write in a `CrossPlatLock` (lock file `{CacheFilePath}.lockfile`; defaults 100 ms retry delay x 600 retries; tunable with `StorageCreationPropertiesBuilder.CustomizeLockRetry(delayMs, count)`), and raises `CacheChanged` from a `FileSystemWatcher` (sources: `MsalCacheHelper.cs`, `Shared/CrossPlatLock.cs`, `Shared/StorageCreationPropertiesBuilder.cs` on `main`, https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/tree/main/src/client/Microsoft.Identity.Client.Extensions.Msal). `CrossPlatLock` is a process lock only ("Does not ensure thread safety, i.e. 2 threads from the same process will pass through this lock"; marked "experimental"), so a UI process and a background poller process may share the file, but within one process serialize token calls per `IPublicClientApplication` with a `SemaphoreSlim` if concurrent cache writes are possible. MailMonitor v1 policy: single app instance (named mutex / single-instance IPC); the lock is defence in depth. Never let two processes use different `StorageCreationProperties` for the same file.
- Sign-out: `pca.RemoveAsync(account)` (removes from MSAL cache; with WAM also signs the account out of the app's broker session - **UNVERIFIED** exact WAM semantics).

### 9.2 Thunderbird provider registry (technical reference only)

Reviewed `mailnews/base/src/OAuth2Providers.sys.mjs` in comm-central (tip `da714e80e858`, https://hg.mozilla.org/comm-central/file/tip/mailnews/base/src/OAuth2Providers.sys.mjs, MPL-2.0). Structure only; no values copied. The file itself warns "Don't copy these values for your own application - register one for yourself!".

- `kIssuers: Map<issuerName, IssuerDetails>`; `IssuerDetails` fields: `name`, `builtIn`, `clientId`, optional `clientSecret`, optional `issuerIdentifier` (RFC 9207), `authorizationEndpoint`, `tokenEndpoint`, optional `redirectionEndpoint`, optional `usePKCE`, optional `useExternalBrowser`, optional `extensionId`, optional `schemeRedirect` (custom URI scheme redirect).
- `kHostnames: Map<hostnameSuffix, [issuerName, scopes]>` where `scopes` is either a string or an object keyed by protocol type (`imap`, `pop3`, `smtp`, `ews`/`exchange`, `graph`, `carddav`, `caldav`, plus `extra` e.g. `offline_access`). Microsoft hostnames (`office365.com`, `outlook.com`, `hotmail.com`, `graph.microsoft.com`) map to one Microsoft issuer using `/common/oauth2/v2.0/{authorize,token}`.
- Lookup `getHostnameDetails(hostname, type, username)` returns `{issuer, allScopes, requiredScopes}`: `requiredScopes` = scopes for the protocol type; `allScopes` = union across types (used for up-front consent). Extension-registered providers override built-ins; providers can be restricted to username email domains.
- Microsoft IMAP/POP scopes in Thunderbird are the `https://outlook.office.com/...AccessAsUser.All` strings (consistent with 5.1); Graph scopes are fully qualified `https://graph.microsoft.com/...`.

MailMonitor registry (design; detail lives in the shared auth design doc owned by the auth-architecture area): per provider entry `{ providerId, displayName, authKind (Msal|GenericOAuth|Password), clientId (release-embedded or user-supplied), authorityOrIssuer, tenant, accountTypes (Personal|Work|Both), authorizationEndpoint, tokenEndpoint (generic only), redirectUris per platform/broker, resources: [{ resourceId, protocol(s), scopeSets{ReadOnly, Manage} }], hostnameRules: [suffix -> resourceId], allowedTokenAudiences }`. Enforcement: before sending any token, check `protocolEndpointHost` is allowed for that `resourceId` (e.g. Graph token only to `graph.microsoft.com`; outlook.office.com token only to `outlook.office365.com:993/995`), so tokens are never sent to the wrong provider/audience.

---

## 10. Legacy password / app-password status for Microsoft

| Service | Basic auth / app password over IMAP/POP | Source |
| --- | --- | --- |
| Exchange Online (Microsoft 365) | Disabled in all tenants; cannot be re-enabled (POP, IMAP, EWS, EAS, ... removed; general date Oct 1 2022, extensions ended early 2023). "The deprecation of basic authentication also prevents the use of app passwords". | https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-basic-authentication-exchange-online (updated 2026-07-16) |
| Exchange Online SMTP AUTH Basic (not used by us; relevant only if sending is added) | Jan 27 2026 timeline: "Now to December 2026: SMTP AUTH Basic Authentication behavior remains unchanged"; "**End of December 2026**: SMTP AUTH Basic Authentication will be disabled by default for existing tenants. Administrators will still be able to enable it if needed"; "New tenants created after December 2026: SMTP AUTH Basic Authentication will be unavailable by default. OAuth will be the supported authentication method"; "Second half of 2027: Microsoft will announce the final removal date". Any future send feature must use OAuth (`https://outlook.office.com/SMTP.Send` or Graph `Mail.Send`), never basic. | https://techcommunity.microsoft.com/blog/Exchange/updated-exchange-online-smtp-auth-basic-authentication-deprecation-timeline/4489835 (fetched 2026-12-09) |
| Outlook.com personal | "Outlook.com requires the use of Modern Auth / OAuth2"; basic auth retired 2024-09-16. | https://support.microsoft.com/en-us/office/pop-imap-and-smtp-settings-for-outlook-com-d088b986-291d-42b8-9564-9c414e2aa040 ; https://support.microsoft.com/en-us/topic/c5d65390-9676-4763-b41f-d7986499a90d |

Consequence: the "legacy password" auth mode must be **disabled** for Microsoft-hosted mailboxes (outlook.office365.com / outlook.com); offer it only for on-premises Exchange IMAP/POP or third-party servers.

---

## 11. Open items / spike checklist

1. WAM on Windows 11 ARM64 with `Microsoft.Identity.Client.Broker` 4.93.0 (UNVERIFIED).
2. Whether "Allow public client flows" must be Yes for loopback/WAM with the chosen registration (UNVERIFIED).
3. `WithExtraScopesToConsent` behaviour under WAM for MSA accounts (Graph + outlook.office.com in one prompt) (UNVERIFIED).
4. macOS broker in MSAL.NET: requirements and fallback (UNVERIFIED; v1 uses browser).
5. `RemoveAsync` semantics with WAM (UNVERIFIED).
6. Exact current MSA app-consent management URL (UNVERIFIED).
7. CAE on Exchange IMAP/POP: does a revoked long-lived (cp1) outlook.office.com token fail at `AUTHENTICATE`, and are open sessions dropped? (UNVERIFIED; 7.2).
8. WAM access-token caching and account enumeration when the MSAL cache file is unavailable (UNVERIFIED; 9.1).
9. Sign-in-frequency CA behaviour under WAM for a third-party app (UNVERIFIED; 7.3).

---

## 12. Implementation (Phase 3)

Code: `src/MailMonitor.Authentication/Microsoft/`. Shared plumbing: [overview.md §12](overview.md#12-token-service-implementation-phase-3).
Registration steps for developers and advanced mode: [developer-setup.md](developer-setup.md). Re-verified 2026-12-13
against the WAM, using-web-browsers, desktop-app-configuration and IMAP/POP OAuth Learn pages.

| Concern | Implementation |
| --- | --- |
| Client selection | `MicrosoftOAuthClient` handles every registration with `clientKind = Msal`. |
| Authority | `MicrosoftAuthority.Resolve`: only `https://login.microsoftonline.com/<tenant>`; `tenant` overrides the path segment; `common` becomes `consumers` / `organizations` when `accountTypes` is `Personal` / `WorkOrSchool`. |
| Public client | `MsalClientFactory`: one `IPublicClientApplication` per (client ID, authority), kept for the process lifetime; `WithRedirectUri("http://localhost")`; `WithParentActivityOrWindow(IParentWindowProvider)`; MSAL logging at warning level with PII logging off. |
| Windows | `WithBroker(new BrokerOptions(Windows) { Title, ListOperatingSystemAccounts = false })` (option `UseWindowsBroker`, default on). The parent window comes from `IParentWindowProvider` (default `NullParentWindowProvider` returns zero; the desktop layer must register one that returns the active window's HWND — the WAM page says the handle "is now required"). Interactive calls keep the caller's synchronization context (`ConfigureAwait(true)`) so WAM runs on the UI thread. |
| Other platforms | System browser with loopback `http://localhost` (random port). `WithUseEmbeddedWebView(false)` is set explicitly; `Microsoft.Identity.Client.Desktop` is not referenced. No ROPC, device code or implicit flow exists in the code. PKCE: MSAL performs it for the authorization code flow (Learn: the code "cannot be exchanged ... without a temporary secret that only your app knows, as described by the PKCE protocol"); the S256 method is from MSAL source, **verify** in a spike. |
| Interactive | `prompt=select_account`; `WithAccount` for re-authentication when the account is cached, otherwise `WithLoginHint(e-mail)`; result accepted only when `HomeAccountId.Identifier` equals the expected one (mismatch: `InteractionRequired`, nothing removed from the cache); timeout `InteractiveTimeout` (10 min) → `Cancelled`. |
| Silent | `GetAccountAsync(ProviderAccountId)` then `AcquireTokenSilent(scopes, account)`; account missing → `MsalUiRequiredException(user_null)` → `InteractionRequired`; result for another account is discarded. Never opens UI. |
| Scopes | Exactly the registry's resource scopes (IMAP: `https://outlook.office.com/IMAP.AccessAsUser.All`; POP: `https://outlook.office.com/POP.AccessAsUser.All`); MSAL adds `openid profile offline_access`. One resource per request. `cp1` (CAE) is **not** declared: IMAP/POP have no claims-challenge channel (§7.2). |
| Token | `AccessToken(value, ExpiresOn, resource.Id, granted scopes)`; the composite service re-checks the resource ID. The MailKit connector re-checks it and the host (`TokenAudienceGuard`) before XOAUTH2. |
| Cache | `MsalTokenCachePersistence`: `MsalCacheHelper` with DPAPI file (Windows), Keychain service `<App>.MSAL` (macOS), Secret Service schema `<appId>.msal` in the `default` collection (Linux); file `msal-<sha256(clientId)[..16]>.cache` in `AppPaths.SecretsDirectory` (from `SecretStoreOptions`). `VerifyPersistence()` must succeed before the cache is registered; on failure the client is not created and every Microsoft token call fails with a `TokenAcquisitionException` ("Secure storage ... is unavailable ... never stored unprotected"); creation is retried on the next call. This deliberately replaces the "in-memory for this session" option of §9.1 with **fail closed** (same policy as `OsSecretStore`). |
| Sign-out | `RemoveAsync(account)` on the MSAL cache. Microsoft provides no revocation endpoint for public clients; consent is revoked by the user in the Microsoft account / My Apps portals (URLs unverified, §11 item 6). |
| Error mapping | `MicrosoftErrorMapper` (table below). Messages contain only the AADSTS number and correlation ID; the MSAL exception (whose message can contain the sign-in name) is not attached; logs record exception type, MSAL error code, AADSTS number and correlation ID (event 4120). |

Error mapping (AADSTS number first, then MSAL type and error code):

| Input | `TokenFailureKind` |
| --- | --- |
| AADSTS65001, 65004, 90094, 90095; `MsalUiRequiredException` with `Classification = ConsentRequired`; `consent_required` / `access_denied` without a known number | `ConsentRequired` |
| AADSTS53000–53004, 50105, 50057 | `PolicyBlocked` |
| AADSTS50173; `invalid_grant` without a known number | `Revoked` |
| Other `MsalUiRequiredException` (incl. 50076 MFA, 50079, 70008, 700082, `user_null`) | `InteractionRequired` — §8 says these are satisfied interactively, so they are not `PolicyBlocked` |
| AADSTS700016, 50011, 7000218, 70002, 50194, 500208, 9002331, 70011, 50020, 16000, 500011 | `NotConfigured` (registration problem) |
| HTTP 429 / 5xx, `temporarily_unavailable`, `service_not_available`, `request_timeout`, `HttpRequestException`, `SocketException`, internal HTTP timeouts | `Network` |
| `authentication_canceled`, interactive timeout | `Cancelled` |
| Cache self-test failure, anything else | `Unknown` |
