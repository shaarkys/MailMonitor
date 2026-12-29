# Deployment: macOS

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: plan, 2026-12-09. **macOS is not supported yet.** The code base is cross-platform, but the app has not been built, run or tested on macOS. Do not claim macOS support until Phase 8 has completed native testing on each advertised architecture.

## 1. Target platforms

- `osx-arm64` (Apple silicon), primary for macOS.
- `osx-x64` (Intel) where .NET 10 and Avalonia still support it.
- Minimum macOS version: the lowest version supported by .NET 10 at release time (to be fixed in Phase 8).

## 2. Runtime requirements

| Component | Purpose | Notes |
| --- | --- | --- |
| Self-contained app bundle (`.app`) | Runtime | No separate .NET installation for end users. |
| **Keychain** | Passwords, refresh tokens, MSAL cache | Use the SecItem API, not the deprecated `SecKeychain*` API. Items are not synchronized to iCloud (`kSecAttrSynchronizable = false`). See [../security/credential-storage.md](../security/credential-storage.md) §6.2. |
| Default browser | OAuth sign-in (system browser) and opening links | Loopback redirect to `127.0.0.1`. The macOS Microsoft broker (Company Portal) is not used in v1. |
| Menu-bar status item | Equivalent of the Windows tray icon | Through Avalonia's tray icon support; to be tested. |
| Notification Center | Native notifications | Needs a signed app bundle with a stable bundle identifier. |

## 3. Keychain entitlements

- Signed and notarized release builds use the **data protection keychain** (`kSecUseDataProtectionKeychain = true`). This requires a provisioning profile and the `keychain-access-groups` entitlement for the project's team, so other apps cannot read the items silently.
- Unsigned or ad-hoc-signed development builds cannot use the data protection keychain. They fall back to the file-based login keychain, whose access control is tied to the code signature, so expect access prompts after every rebuild. This is acceptable for development only.
- MSAL's macOS cache uses the file-based keychain through deprecated APIs (accepted residual risk RR-6 in the threat model). `VerifyPersistence()` runs at startup on every build type; on failure the app falls back to session-only credentials or the encrypted vault, never to plaintext.
- Open decision: release signing with a provisioning profile and keychain access group (credential-storage §13, item 4).

## 4. Signing and notarization

- Requires an **Apple Developer Program** membership and a **Developer ID Application** certificate (part of blocker B3 in [../backlog.md](../backlog.md)).
- Sign the app bundle with the hardened runtime enabled and the minimum entitlements needed. .NET apps may need specific hardened-runtime exceptions (for example for JIT); verify the exact set during Phase 8 instead of copying lists from elsewhere.
- Notarize with Apple's notary service (`xcrun notarytool`) and staple the ticket to the app or DMG, so Gatekeeper allows it without warnings.
- Signing credentials are never stored in the repository; CI uses protected secrets.
- Velopack (ADR 0013) has built-in macOS signing and notarization support.

## 5. Packaging plan

| Format | Notes |
| --- | --- |
| Signed and notarized `.app` in a DMG or ZIP | Primary distribution. Velopack can produce the bundle and handle future updates (disabled until Phase 9). |
| Portable ZIP | Same bundle; `portable.flag` support on macOS needs a decision because the app bundle should not be written to. |

Data locations follow macOS conventions (`~/Library/Application Support/<product>` for data, `~/Library/Logs` or the app data folder for logs); the exact layout is fixed when the platform paths are implemented. Login-item registration (auto-start) is opt-in and implemented in Phase 8.

## 6. Current status

| Item | State |
| --- | --- |
| Build and run on macOS | Not tested |
| Keychain backend | Not implemented (Phase 8) |
| Menu-bar icon, notifications, login item | Not implemented (Phase 8) |
| Signing and notarization | Not started; needs an Apple Developer ID |

macOS must not be advertised as supported until every row above is implemented and tested on real Macs (blocker B10).
