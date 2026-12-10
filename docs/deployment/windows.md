# Deployment: Windows

Status: plan, 2026-12-09. **No installer, package or release exists yet.** Phase 1 runs from a developer build only (`dotnet run --project src/MailMonitor.Desktop`). Windows is the primary platform and the first release target (Phase 7).

## 1. Requirements

| Item | Requirement |
| --- | --- |
| OS | Windows 11 x64 and ARM64 (primary). Windows 10 x64 where .NET 10 and the OS servicing status still allow supported operation. |
| Runtime | None for end users: release builds are planned as **self-contained** (.NET 10 runtime included) for `win-x64` and `win-arm64`. Developers need the .NET 10 SDK ([../development.md](../development.md)). |
| Privileges | Standard user. The app must **never run elevated**: it does not need administrator rights, and Windows notifications from an elevated process fail silently. |
| Credential storage | Windows Credential Manager and DPAPI (CurrentUser) of the signed-in user. No extra components. |
| Microsoft sign-in | Web Account Manager (WAM) on Windows 10 1703+ / Windows 11, with system-browser fallback (Phase 3). WAM needs an interactive user session. |
| Network | Outbound TLS to the configured mail servers and identity providers only (see [../privacy.md](../privacy.md) §3). Proxy and enterprise CA trust follow the Windows certificate store. |

## 2. Packaging plan

Decision D7 (proposed in [../architecture/dependencies.md](../architecture/dependencies.md) §5, awaiting owner approval and an ADR):

| Artifact | Technology | Notes |
| --- | --- | --- |
| Per-user installer | **Velopack** `Setup.exe` (proposed) | Installs to `%LocalAppData%\<packId>` without administrator rights. Velopack also provides delta updates and signing hooks, but updates stay disabled until Phase 9 (see §5). Optional MSI (Velopack's own WiX build) for enterprise deployment. |
| Portable ZIP | Plain ZIP of the self-contained build plus a `portable.flag` file | No installer. Configuration, cache and logs live in the application folder. Secrets still need Windows Credential Manager/DPAPI or, later, the encrypted vault. |
| Architectures | `win-x64`, `win-arm64` self-contained | ARM64 native assets are present in the selected packages (SkiaSharp, SQLite, MSAL broker, libsodium); a smoke install on real ARM64 hardware is required. Known risk: Avalonia may fall back to software rendering on some Snapdragon GPUs (Avalonia issue #21689). |
| Fallback installer | Inno Setup (per-user, no updater) | Only if Velopack is rejected. |
| Not planned for v1 | MSIX / Microsoft Store | Needs a trusted signing certificate and changes package identity, paths and notification handling. Possible later channel. |

Trimming and Native AOT are not planned for v1 (MSAL is not AOT-marked). Ship untrimmed or partially trimmed and track trim warnings in CI.

## 3. Installation behaviour (planned)

- Per-user installation, no administrator prompt, no changes to unrelated system settings (spec §16).
- Start-menu shortcut created by the installer. It also provides the application user model ID used by native notifications if decision D5 selects raw WinRT notifications.
- Automatic start after login is an **opt-in** setting in the app (per user, `HKCU` Run key or Startup shortcut; implementation decided in Phase 6). The installer does not enable it.
- Single instance per user.
- User data (configuration, cache, logs) lives in the per-user app data directory under `%LOCALAPPDATA%`, separate from the program files, so upgrades keep settings and credential references.

### Uninstallation

- Removes program files, shortcuts and the auto-start entry.
- Keeps user data and stored credentials by default so that a reinstall keeps accounts. The app offers "Delete all local data" for complete removal; manual steps are in [../security/data-retention.md](../security/data-retention.md) §7.

### Enterprise deployment (planned)

- Silent per-user installation through the Velopack installer or the optional MSI.
- Microsoft 365 tenants: admins can pre-consent the app with the admin-consent URL ([../authentication/microsoft.md](../authentication/microsoft.md) §6.2) or mark it as trusted.
- Google Workspace: admins can mark the client ID as trusted ([../authentication/google.md](../authentication/google.md) §5.5).
- Private CAs: install the CA certificate in the Windows certificate store; the app never offers to disable certificate validation.

## 4. Code signing and SmartScreen

- All executables, installers and the MSI must be Authenticode-signed with a SHA-256 signature and a timestamp.
- Without a signing certificate with established reputation, Microsoft Defender SmartScreen shows "Windows protected your PC" for downloaded installers. Reputation builds over time per certificate or file; it cannot be bought or bypassed.
- Options: an OV or EV code-signing certificate from a public CA, or Azure Trusted Signing (availability for the publisher's country and entity type must be checked). **Blocker B3: no certificate yet** ([../backlog.md](../backlog.md)).
- Signing keys must never be stored in the repository. CI uses a protected secret or a cloud signing service.
- Publish SHA-256 checksums for every artifact and verify them in release validation (Phase 7).

## 5. Updates

Automatic updates are **not implemented** and will be added only after core functionality and security are stable (spec §16, Phase 9). Any updater must use HTTPS, verify signed metadata and artifacts, reject invalid signatures and downgrades, preserve configuration and credential references, recover from failed updates and never execute unverified downloads. Velopack is the proposed framework. Until then, users update by installing a newer release over the old one.

## 6. Current status

| Item | State |
| --- | --- |
| Developer build and run on Windows x64 | Phase 1, in progress |
| Windows ARM64 | Not tested |
| Windows 10 | Not tested |
| Installer, portable ZIP, signing | Not started (Phase 7) |
| Auto-start, tray, notifications | Not started (Phase 6) |
| Updates | Not started (Phase 9) |

Do not describe any Windows configuration as supported until it has been tested on that configuration.
