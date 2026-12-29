# Deployment: Linux

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: plan, 2026-12-09. **Linux is not supported yet.** The code base is cross-platform and may compile and start on Linux, but it has not been run or tested there. Do not claim Linux support until Phase 8 has completed native testing (spec §18: "Do not claim that a platform is supported solely because the application compiles for it"). Wine is never required.

## 1. Target platforms

- `linux-x64` and `linux-arm64`, on currently supported major distributions (for example current Ubuntu LTS, Debian stable, Fedora). The exact list is decided in Phase 8 and must match the .NET 10 supported-OS list.
- Desktop sessions on X11 and Wayland through Avalonia. Wayland behaviour (tray, window positioning, notifications) must be tested per desktop environment.

## 2. Runtime requirements

| Component | Purpose | Notes |
| --- | --- | --- |
| .NET 10 runtime dependencies (glibc, ICU, OpenSSL, etc.) | Runtime | Self-contained builds include the .NET runtime but still need the distribution's native libraries. Follow the .NET 10 Linux dependency list. ICU is needed because the app uses culture-aware formatting (`InvariantGlobalization=false`). |
| Fontconfig and fonts | Avalonia rendering | Inter font is bundled. |
| **Secret Service provider** (`org.freedesktop.secrets` on the session D-Bus): GNOME Keyring, KeePassXC with Secret Service enabled, or KWallet with its Secret Service interface | Storage of passwords, refresh tokens and the MSAL cache | **Required for persistent credentials.** If missing, locked or unreachable (no session bus, headless, SSH, some minimal or Wayland sessions), the app **fails closed**: it offers session-only credentials or the encrypted portable vault, never plaintext. On KDE Plasma 6 the user may first have to enable the Secret Service interface for KDE Wallet. Details: [../security/credential-storage.md](../security/credential-storage.md) §6.3. |
| `libsecret-1-0` (if decision D10 selects libsecret) | Secret Service client library | Alternative: a managed D-Bus client (`Tmds.DBus.Protocol`), no native dependency. |
| Tray support: a StatusNotifierItem / **AppIndicator** host | System tray icon | GNOME Shell has no tray by default; users need an AppIndicator extension. Without a tray host the app must stay reachable through its window and must not hide to an invisible tray (graceful degradation, spec §3). |
| Notification daemon (`org.freedesktop.Notifications`) | Native notifications | Provided by most desktops. Degrade silently to in-app indicators if absent. |
| Default browser registered through XDG (`xdg-open`) | OAuth sign-in in the system browser, opening links | The OAuth redirect goes to a loopback listener on `127.0.0.1`. |

Microsoft sign-in on Linux uses the system browser. The optional Linux Microsoft SSO broker is not used in v1. Conditional Access policies that require a managed device or token protection cannot be satisfied on Linux ([../authentication/microsoft.md](../authentication/microsoft.md) §6).

## 3. Packaging plan

| Format | Notes |
| --- | --- |
| AppImage via Velopack (ADR 0013) | Per-user, no root needed. Velopack also supports updates on Linux, which stay disabled until Phase 9. |
| `tar.gz` of the self-contained build | Portable layout, can be used with `portable.flag`. |
| Distribution packages (`.deb`, `.rpm`) | Optional, evaluate in Phase 8. |
| Flatpak / Snap | Deferred. The sandbox normally blocks `org.freedesktop.secrets`; secrets would need the Secret portal backend, which must be tested before any claim (credential-storage §6.3). |

Data locations follow the XDG base directory specification (configuration and data under `$XDG_CONFIG_HOME` / `$XDG_DATA_HOME`, defaults `~/.config` and `~/.local/share`); the exact layout is fixed when the platform paths are implemented. Data directories are created with owner-only permissions (`0700`, files `0600`).

Automatic start after login uses an XDG autostart `.desktop` file in `~/.config/autostart`, created only when the user enables the setting.

## 4. Signing

Linux packages are not code-signed in the Windows sense. Publish SHA-256 checksums and a detached signature (for example GPG or Sigstore, to be decided) for each artifact. Any future updater must verify signed metadata, as on Windows.

## 5. Current status

| Item | State |
| --- | --- |
| Build on Linux | Not tested |
| Run on Linux | Not tested |
| Secret Service backend | Not implemented (Phase 8) |
| Tray, notifications, autostart | Not implemented (Phase 8) |
| Packaging | Not started (Phase 8) |

Linux must not be advertised as supported until every row above is implemented and tested on real Linux systems (blocker B10 in [../backlog.md](../backlog.md)).
