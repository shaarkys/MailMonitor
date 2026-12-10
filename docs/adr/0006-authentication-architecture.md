# ADR 0006: Authentication architecture

- **Status:** Accepted for items 1–7 and 9–11 (reflected in the Core contracts); **Proposed — owner approval required** for item 8 (macOS/Linux brokers off in v1); item 12 (Google flow implementation, D3) is **open — decided in Phase 4**
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §7.1, §7.2, §10 (OAuth security, least privilege), §11; the binding authentication amendment
- **Related decisions:** D3 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); [ADR 0005](0005-secret-storage.md), [ADR 0007](0007-gmail-imap-pop-oauth-scope.md), [ADR 0008](0008-typed-http-clients-for-graph-and-gmail.md)

## Context

The authentication amendment requires a Thunderbird-like "Sign in with Microsoft / Google" experience: end users never
create Entra or Google Cloud registrations; providers are detected from the address; Microsoft uses WAM on Windows and
the system browser elsewhere; MFA and passkeys are handled by the identity provider; PKCE S256; secure persistent token
storage with silent renewal; interactive re-authentication only when required; multiple accounts per provider;
explicit disconnection; no collection of Microsoft or Google passwords; a centralized OAuth provider registry;
application-owned registrations in release builds; no confidential server secrets; no intermediary backend; three
modes (standard, advanced, legacy); tokens never sent to another provider or audience; authentication independent of
protocol implementations; no silent downgrade; development possible without production registrations.

## Decision

1. **Central OAuth provider registry.** `IOAuthProviderRegistry` exposes merged `OAuthProviderRegistration` entries
   (provider ID, display name, client kind, client ID, optional non-confidential client secret, authority, tenant,
   account types, authorization/token/revocation endpoints, redirect URIs, resources with protocols, allowed hosts and
   scope sets, e-mail domains). Merge order: embedded built-ins → release `oauth-providers.json` next to the executable
   → developer `oauth-providers.local.json` in the configuration directory → user advanced registrations in
   `settings.json`. Rules and validation: [authentication/overview.md](../authentication/overview.md).
2. **Three modes.** *Standard* (default for Microsoft and Google): the application-owned registration from the
   registry. *Advanced*: user-supplied client ID / endpoints configured without recompiling, per account
   (`OAuthConfigurationMode.Advanced`), validated, and clearly showing which provider receives requests. *Legacy*:
   password or app password (`AuthenticationKind.Password`/`AppPassword`) only where the provider still supports it;
   never offered for Microsoft-hosted mailboxes, where basic authentication is disabled.
3. **Authentication is independent of protocol implementations.** Providers obtain tokens only through
   `IAccessTokenProvider.GetTokenSilentAsync(account)`; they never see client IDs, refresh tokens or registry entries.
   Interactive sign-in (`SignInInteractiveAsync`) is started only by a user action in the UI, never by background sync.
4. **Token-audience guard.** Every resource (`OAuthResource`) has an ID, the protocols it serves, exact lower-case
   `AllowedHosts` and scope sets. Every `AccessToken` carries the `ResourceId` it was issued for. Before a token is
   attached to an HTTP request or a SASL exchange, the transport checks that the token's resource serves the account's
   protocol and that the destination host is in that resource's `AllowedHosts`
   (`MailMonitor.Security.Tokens.TokenAudienceGuard`: exact, case-insensitive match after IDN-to-ASCII normalization
   and removal of one trailing dot; no wildcards or suffix matching; IP literals only if listed). Otherwise
   `TokenAudienceViolationException` is thrown, nothing is sent, and the provider reports
   `ProviderErrorCategory.Configuration`.
5. **Least privilege per access mode.** `OAuthScopeSets.For(AccessMode)` selects read-only or management scopes.
   Escalation from read-only to management is an explicit user action with a new interactive authorization.
6. **Microsoft** uses MSAL.NET public client (`OAuthClientKind.Msal`), authorization code + PKCE, one token audience per
   request (Graph vs `outlook.office.com`), `common` authority for new sign-ins and the account's home tenant
   afterwards, account binding by `HomeAccountId`, claims challenges / CAE handled per
   [microsoft.md §7](../authentication/microsoft.md#7-token-acquisition-silent-refresh-claims-challenges).
7. **Windows: WAM broker** via `Microsoft.Identity.Client.Broker` with a parent window handle; MSAL falls back to the
   system browser where WAM is unavailable. Required redirect URIs: `http://localhost` and
   `ms-appx-web://microsoft.aad.brokerplugin/{client_id}`.
8. **(Proposed — owner approval required)** **macOS and Linux brokers are off in v1**: the system browser with
   loopback redirect is used on both. Consequence: Conditional Access policies that require a broker-held device
   identity (token protection, compliant device) cannot be met on those platforms in v1.
9. **Google and generic providers** use the RFC 8252 native-app model (`OAuthClientKind.NativeAppPkce`): system
   browser, loopback redirect on `127.0.0.1` with an ephemeral port, PKCE S256, `state` (and `nonce` when an ID token
   is requested), single-use short-lived listener, identity bound by ID-token `sub`. Embedded web views are never used.
10. **No cloud backend.** All flows run in the desktop process. Client IDs are public identifiers. A Google desktop
    "client secret", where required by Google's installed-app model, is treated as non-confidential configuration,
    never as a security control.
11. **No reuse of third-party registrations.** Thunderbird, Outlook, PopMan or any other application's client IDs or
    secrets are never embedded, imported or used. Developer and tester builds use their own registrations through
    `oauth-providers.local.json`. A missing production registration disables only that provider's sign-in (with an
    explanation); mocked tests, the mock provider and generic IMAP/POP3 keep working.
12. **Open (D3, decided in Phase 4): Google flow implementation.** Options:
    (A) `Google.Apis.Auth` (`PkceGoogleAuthorizationCodeFlow`) with a custom `IDataStore` backed by `ISecretStore` and
    a custom code receiver adding `state`/`sub` validation; or
    (B) one small provider-agnostic RFC 6749/7636/8252 engine in `MailMonitor.Authentication`, driven by the registry,
    used for Google and advanced providers.
    The research recommends (B) because advanced mode needs arbitrary endpoints anyway and the Google library lacks
    `state`, `nonce`, `login_hint` and `sub` binding on its broker path
    ([google.md §6](../authentication/google.md#6-net-implementation-options)). Whichever option is chosen must satisfy
    item 9 and the [OAuth security checklist](../security/oauth-security-checklist.md). Google DPoP-bound refresh
    tokens are evaluated in the same phase (the checklist (T8) and google.md §2.5 currently disagree on whether v1
    adopts them; the Phase 4 decision resolves this).

## Consequences

- End users of release builds sign in without any registration work; maintainers carry the registration, publisher
  verification (Microsoft) and restricted-scope verification / security assessment (Google) burden
  ([authentication/overview.md §8](../authentication/overview.md#8-what-cannot-be-avoided-by-design)).
- Until production registrations exist, release builds show standard sign-in as unavailable; this is an external
  blocker, not a code defect.
- The audience guard makes a mis-configured host fail closed instead of leaking a token.
- Read-only for IMAP/POP OAuth is local only, because those scopes are inherently full-mailbox (threat model RR-3).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Cloud token broker / backend | Forbidden by the amendment; adds a high-value target. |
| Embedded web view for sign-in | Forbidden by RFC 8252 and Google policy; breaks passkeys and SSO. |
| Requiring users to register their own apps (BYO client only) | Contradicts the amendment's end-user experience; kept only as advanced mode. |
| ROPC / password grant, implicit grant, OOB | Forbidden by spec §10 and RFC 9700. |
| Reusing Thunderbird's registrations | Forbidden by the amendment and their own terms. |

## References

- [Authentication overview](../authentication/overview.md)
- [Microsoft authentication](../authentication/microsoft.md), [Google authentication](../authentication/google.md)
- [OAuth and transport security checklist](../security/oauth-security-checklist.md)
- [OAuth scope inventory](../security/oauth-scope-inventory.md)
- Code: `src/MailMonitor.Core/Authentication/*.cs`, `src/MailMonitor.Core/Accounts/AccountSettings.cs`
