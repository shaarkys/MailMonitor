# Deployment: Windows

Status: 2026-12-29. The release workflow installs, starts and uninstalls the setup program on clean Windows machines, for x64 and ARM64. How releases are made: [releasing.md](releasing.md).

## 1. Requirements

| Item | Requirement |
| --- | --- |
| OS | Windows 10 and 11, x64 or ARM64. Tested on Windows 11 only. |
| Runtime | None. The program needs no .NET and no Visual C++ runtime. The formatted message view uses WebView2, which is part of Windows 11; without it messages are shown as text. |
| Privileges | Standard user. The app must **never run elevated**: it does not need administrator rights, and Windows notifications from an elevated process fail silently. |
| Credential storage | DPAPI of the signed-in user. No extra components. |
| Microsoft sign-in | Web Account Manager (WAM) on Windows 10 1703+ / Windows 11, with the system browser as an alternative. WAM needs an interactive user session. |
| Network | Outbound TLS to the configured mail servers and identity providers only (see [../privacy.md](../privacy.md) §3). Proxy and enterprise CA trust follow the Windows certificate store. |

## 2. Downloads

| File | Content |
| --- | --- |
| `MailMonitor-<version>-win-x64-Setup.exe`, `…-win-arm64-Setup.exe` | Per-user installer (Velopack, [ADR 0013](../adr/0013-packaging-and-updates.md)) |
| `MailMonitor-<version>-win-x64-Portable.zip`, `…-win-arm64-Portable.zip` | The same program with a `portable.flag` file |
| `MailMonitor-<version>-SHA256SUMS.txt` | SHA-256 checksums of all files |
| `MailMonitor-<version>-<architecture>-SBOM.cdx.json` | List of the components used (CycloneDX) |
| `MailMonitor.App-<version>-<architecture>-full.nupkg`, `releases.<architecture>.json` | Data for a later updater. Not needed for an installation. |

About 25 MB (installer) or 15 MB (portable ZIP) to download.

Compare a checksum in PowerShell: `Get-FileHash .\MailMonitor-<version>-win-x64-Setup.exe`.

## 3. Installation

- For the current user only, without administrator rights. It adds the program folder, a Start menu shortcut and the entry in Settings > Apps. It changes no other setting.
- Starting with Windows is off until you turn it on in the application (Settings > Window).
- Installing a newer version over the old one keeps accounts, settings and stored data. The installer ends a running MailMonitor and starts the new version. This also applies to the change from the .NET versions (up to 0.1.0-beta.6); some Microsoft accounts then need one new sign-in.

| Folder | Content |
| --- | --- |
| `%LOCALAPPDATA%\MailMonitor.App` | The program. This is the usual place for programs installed without administrator rights; `Program Files` would need them. **Removed or replaced as a whole** when uninstalling or installing over it: never put own files there; a `portable.flag` file there is ignored. |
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

- The files are not signed; there are only previews marked **UNSIGNED PREVIEW** ([code signing](../code-signing-policy.md)).
- For an unsigned preview Windows can show "Windows protected your PC". Check that the file comes from the project's release page and that its checksum matches before you continue.
- `Update.exe` and the small launcher `MailMonitor.exe` directly in `%LOCALAPPDATA%\MailMonitor.App` come from Velopack and are never signed by this project. The application itself is `current\MailMonitor.exe`; the Start menu shortcut and the autostart entry point to it.

## 5. Updates

Automatic updates are **not implemented** and will be added only after core functionality and security are stable (spec §16, Phase 9). Any updater must use HTTPS, verify signed metadata and artifacts, reject invalid signatures and downgrades, preserve configuration and credential references, recover from failed updates and never execute unverified downloads. Velopack is the chosen framework. Until then, install a newer release over the old one.

What was tested: [implementation status](../implementation-status.md).
