# ADR 0014: Windows notifications

- **Status:** Proposed — decision deferred to Phase 6 (decision D5); options recorded here
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §8.4 (OS notifications, aggregation, lock-screen privacy, no duplicates), §3 (platform isolation)
- **Related decisions:** D5 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); [ADR 0013](0013-packaging-and-updates.md)

## Context

New-mail notifications must be native OS notifications on Windows, aggregated for multiple messages, able to hide
subject and sender (lock-screen privacy), suppressed during initial synchronization unless enabled, and never
duplicated after restart. The contract is `INotificationService` (`MailMonitor.Core.Platform`) with
`NotificationContent(Title, Body, SoundName, ContainsSensitiveContent, ActivationArgument)` and `IsSupported` for
graceful degradation. Duplicate prevention is independent of the OS API: the persisted ledger
`IMailboxCache.MarkNotifiedAsync` decides what is announced.

Verified facts ([dependencies.md §2.8](../architecture/dependencies.md#28-notifications-tray-and-platform-integration)):

- Windows App SDK 2.7.2 `AppNotificationManager` supports unpackaged apps (`Register()` sets up COM activation), fails
  in elevated processes, and the meta-package pulls WinUI/AI/ML; whether AppNotifications is in the smaller
  `Foundation` package is **UNVERIFIED**; size impact **UNVERIFIED**.
- Raw WinRT `Windows.UI.Notifications` via a `net10.0-windows10.0.19041.0` TFM needs an AUMID, typically from a
  Start-menu shortcut created by the installer.
- `Microsoft.Toolkit.Uwp.Notifications` / `CommunityToolkit.WinUI.Notifications` are stale or deprecated;
  `DesktopNotifications` is archived.
- Avalonia's `WindowNotificationManager` is in-window only, not an OS notification.

## Options

| Option | Pros | Cons |
|---|---|---|
| A. Windows App SDK `AppNotificationManager` (unpackaged) | Supported Microsoft API, activation handling | Extra runtime/bootstrapper or self-contained WinAppSDK; size impact unknown |
| B. Raw WinRT toast via platform TFM + installer-created AUMID shortcut | No extra runtime | Needs the shortcut/AUMID from the installer; portable mode needs its own registration path |
| C. Tray balloon / in-app notification only | No dependency | Not a real OS notification; weaker UX |

## Decision (deferred)

Prototype A and B in Phase 6. Preference: **B** if the installer (ADR 0013) creates the shortcut/AUMID reliably,
because it adds no runtime; otherwise **A**. In all options:

- The platform TFM or package is confined to a Windows-specific project implementing `INotificationService`.
- When `GeneralSettings.HideNotificationDetails` is on, notifications are created without subject/sender
  (`ContainsSensitiveContent = false` content only).
- If the OS API is unavailable, `IsSupported` is false and the tray/in-app indicator is used (option C as degradation).
- The application never runs elevated (also required for WAM).

## Consequences

- Phase 1–5 builds use the degraded path only; no Windows-specific notification dependency is added before Phase 6.
- The final choice affects installer and portable-mode packaging.

## References

- [Technology and dependency assessment §2.8, §5 (D5)](../architecture/dependencies.md)
- [Architecture overview — runtime view](../architecture/overview.md#5-runtime-view)
- Code: `src/MailMonitor.Core/Platform/PlatformServices.cs`
