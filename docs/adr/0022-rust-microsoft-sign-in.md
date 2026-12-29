# ADR 0022: Microsoft sign-in in the Rust version

- **Status:** Accepted (owner, 2026-12-29), implemented on the branch; real sign-ins are **not verified**
- **Date:** 2026-12-29
- **Related:** [ADR 0006](0006-authentication-architecture.md), [Microsoft sign-in](../authentication/microsoft.md)

## Context

The .NET version uses MSAL with the Windows account broker (WAM). There is no MSAL for Rust. WAM is the only way to meet rules of an
organization that need the identity of the device, and it brings single sign-on, MFA and passwordless sign-in without the
application seeing a password.

## Decision

The Windows Runtime API is used directly: `WebAuthenticationCoreManager` with the providers for work and personal accounts,
`IWebAuthenticationCoreManagerInterop` for dialogs that belong to our window, and `AccountsSettingsPane` through its interop
interface to choose an account. Tokens are asked for silently first; a dialog opens only when the user started the sign-in.

Tokens of the broker stay with Windows; the application stores the account identifier only. Every token is checked for its audience
before use (token audience guard). The system browser with PKCE is used only where the broker is not available, as in the .NET version.
The application never falls back to it because an organization refused the sign-in.

## Consequences

- The registration needs the redirect URI `ms-appx-web://microsoft.aad.brokerplugin/{client_id}`, which the .NET version already needs.
- The token cache of MSAL is not read. Accounts that signed in through the browser, and probably personal Microsoft accounts, have to
  sign in once more after changing to the Rust version. Work accounts known to Windows should continue silently (not verified).
- Checked on a real PC: the API is available, and the providers for work and personal accounts are found. Not checked: a real token,
  MFA, passwordless sign-in, Conditional Access, device compliance, sign-out and ARM64. The steps are in the
  [test plan](../implementation-status.md#what-has-to-be-tested-by-hand).
