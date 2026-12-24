# Deployment: Windows

Status: 2026-12-24. The installer and the portable ZIP are implemented and were built locally for x64 and ARM64. The release workflow installs, starts and uninstalls the x64 setup on a clean GitHub-hosted Windows machine; the ARM64 setup has not been run yet. The behaviour below is what the build configures and what Velopack 1.2.161 does according to its source code. How releases are made: [releasing.md](releasing.md).

## 1. Requirements

| Item | Requirement |
| --- | --- |
| OS | Windows 11 x64 and ARM64 (primary). Windows 10 x64 where .NET 10 and the OS servicing status still allow supported operation. |
| Runtime | None for end users: release builds are **self-contained** (.NET 10 runtime included) for `win-x64` and `win-arm64`. Developers need the .NET 10 SDK ([../development.md](../development.md)). |
| Privileges | Standard user. The app must **never run elevated**: it does not need administrator rights, and Windows notifications from an elevated process fail silently. |
| Credential storage | Windows Credential Manager and DPAPI (CurrentUser) of the signed-in user. No extra components. |
| Microsoft sign-in | Web Account Manager (WAM) on Windows 10 1703+ / Windows 11, with system-browser fallback (Phase 3). WAM needs an interactive user session. |
| Network | Outbound TLS to the configured mail servers and identity providers only (see [../privacy.md](../privacy.md) §3). Proxy and enterprise CA trust follow the Windows certificate store. |

## 2. Downloads

| File | Content |
| --- | --- |
| `MailMonitor-<version>-win-x64-Setup.exe`, `…-win-arm64-Setup.exe` | Per-user installer (Velopack, [ADR 0013](../adr/0013-packaging-and-updates.md)) |
| `MailMonitor-<version>-win-x64-Portable.zip`, `…-win-arm64-Portable.zip` | The same program with a `portable.flag` file |
| `MailMonitor-<version>-SHA256SUMS.txt` | SHA-256 checksums of all files |
| `MailMonitor.App-<version>-<architecture>-full.nupkg`, `releases.<architecture>.json` | Data for a later updater. Not needed for an installation. |

The builds are self-contained and not trimmed, about 60 MB to download. Known risk on ARM64: Avalonia may fall back to software rendering on some Snapdragon GPUs (Avalonia issue #21689).

Compare a checksum in PowerShell: `Get-FileHash .\MailMonitor-<version>-win-x64-Setup.exe`.

## 3. Installation

- For the current user only, without administrator rights. It adds the program folder, a Start menu shortcut and the entry in Settings > Apps. It changes no other setting.
- Starting with Windows is off until you turn it on in the application (Settings > Window).
- Installing a newer version over the old one keeps accounts, settings and stored data. Close MailMonitor first.

| Folder | Content |
| --- | --- |
| `%LOCALAPPDATA%\MailMonitor.App` | The program. **Removed or replaced as a whole** when uninstalling or installing over it: never put own files there; a `portable.flag` file there is ignored. |
| `%APPDATA%\MailMonitor` | Settings and accounts |
| `%LOCALAPPDATA%\MailMonitor` | Message cache, logs, protected secrets |
| `%LOCALAPPDATA%\velopack` | Small technical log of the installer framework |

The program and data folders have different names on purpose, so that uninstalling cannot delete user data. The build fails if they are ever equal.

### Uninstallation

Settings > Apps > MailMonitor. It closes the application and removes the program folder, the shortcut and the autostart entry of this copy. Accounts, settings, cached data and stored passwords **stay**, so that a new installation finds them. To remove them too, follow [../security/data-retention.md](../security/data-retention.md) §7.

### Portable ZIP

Unpack it to a folder you can write to, not to `Program Files`, and start `MailMonitor.exe`. Settings, cache and logs are kept in that folder. Passwords are still protected by the Windows account, so they do not move to another computer. To update, unpack the new version over the old folder while the application is closed. To remove it, turn off starting with Windows in the settings if you use it, then delete the folder.

### Managed computers

```powershell
.\MailMonitor-<version>-win-x64-Setup.exe --silent --log setup.log
& "$env:LOCALAPPDATA\MailMonitor.App\Update.exe" --uninstall --silent
```

- Both run in the context of the user. The silent installation does not start the application. There is no MSI.
- Microsoft 365 tenants: admins can pre-consent the app with the admin-consent URL ([../authentication/microsoft.md](../authentication/microsoft.md) §6.2) or mark it as trusted.
- Google Workspace: admins can mark the client ID as trusted ([../authentication/google.md](../authentication/google.md) §5.5).
- Private CAs: install the CA certificate in the Windows certificate store; the app never offers to disable certificate validation.

## 4. Code signing and SmartScreen

- Stable versions are signed; the publisher shown by Windows is **SignPath Foundation** ([code signing policy](../code-signing-policy.md)). **Not active yet** (blocker B3): until then there are only previews marked **UNSIGNED PREVIEW**.
- For an unsigned preview Windows can show "Windows protected your PC". Check that the file comes from the project's release page and that its checksum matches before you continue. A signed file can cause the warning too, until it has gained reputation.
- `Update.exe` and the small launcher `MailMonitor.exe` directly in `%LOCALAPPDATA%\MailMonitor.App` come from Velopack and are never signed by this project. The application itself is `current\MailMonitor.exe`; the Start menu shortcut and the autostart entry point to it.

## 5. Updates

Automatic updates are **not implemented** and will be added only after core functionality and security are stable (spec §16, Phase 9). Any updater must use HTTPS, verify signed metadata and artifacts, reject invalid signatures and downgrades, preserve configuration and credential references, recover from failed updates and never execute unverified downloads. Velopack is the chosen framework. Its library is already part of the application, but only for the uninstall step: it checks for nothing and applies nothing. Until then, install a newer release over the old one.

## 6. Current status

| Item | State |
| --- | --- |
| Developer build and run on Windows x64 | Works on the development computer (Windows 11) |
| Installer and portable ZIP, x64 and ARM64 | Built and inspected; installation, upgrade and uninstallation not tested |
| Windows ARM64, Windows 10 | Not tested |
| Code signing | Prepared, not active (B3) |
| Auto-start, tray, notifications | Implemented in the application (auto-start: per-user Run entry named after the product, removed by the uninstaller; notifications: own popup window) |
| Updates | Not started (Phase 9) |

Do not describe any Windows configuration as supported until it has been tested on that configuration.
