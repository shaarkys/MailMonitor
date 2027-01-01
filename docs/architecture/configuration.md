# Configuration and local storage

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](dependencies.md).

Status: schema version **1**, 2026-12-09. Decision record: [ADR 0004](../adr/0004-local-storage.md). Code:
`src/MailMonitor.Core/Configuration/*.cs` (model), `src/MailMonitor.Infrastructure/Configuration/*.cs` (JSON store),
`src/MailMonitor.Infrastructure/Paths/AppPaths.cs` (locations), `src/MailMonitor.Infrastructure/Storage/*.cs` (cache).
If this document and the code disagree, the code wins and this document must be fixed.

## 1. Files at a glance

| File | Content | Secrets? |
| --- | --- | --- |
| `settings.json` | `AppConfiguration`: general settings, UI layout, accounts, rules, advanced OAuth registrations | **Never.** Only opaque `SecretReference` strings. |
| `settings.json.bak` | Previous version of `settings.json` (written on every successful save) | Never |
| `settings.json.corrupt-<timestamp>` | A file that could not be parsed, kept for inspection | Never (same content rules) |
| `cache.db` (+ SQLite `-wal`/`-shm` side files) | Message metadata cache, cursors, notification ledger, runtime status | Never. Contains privacy-relevant metadata (subjects, senders). |
| `oauth-providers.local.json` | Optional developer OAuth registry overlay ([authentication/overview.md §4](../authentication/overview.md#4-registry-sources-and-merge-order)) | Public client IDs only; a Google desktop "secret" is non-confidential |
| `oauth-providers.json` (next to the executable) | Optional release OAuth registry overlay | Same |
| Secrets directory | Protected blobs of `ISecretStore` and the MSAL token cache | Yes — OS-protected only ([ADR 0005](../adr/0005-secret-storage.md)) |
| Log directory | Rolling log files (redacted) | Never ([ADR 0011](../adr/0011-logging-and-redaction.md)) |

## 2. File locations

Resolved by `AppPaths.Resolve(productName, executableDirectory)`. `<Product>` is the configurable product name
(default `MailMonitor`; MSBuild property `ProductName`); on Linux it is lower-cased.

| OS | Configuration (`settings.json`, `oauth-providers.local.json`) | Data (`cache.db`) | Logs | Secrets |
| --- | --- | --- | --- | --- |
| Windows | `%APPDATA%\<Product>\` (roaming profile) | `%LOCALAPPDATA%\<Product>\Data\` | `%LOCALAPPDATA%\<Product>\Logs\` | `%LOCALAPPDATA%\<Product>\Secrets\` |
| Linux | `$XDG_CONFIG_HOME/<product>/` (default `~/.config/<product>/`) | `$XDG_DATA_HOME/<product>/` (default `~/.local/share/<product>/`) | `$XDG_STATE_HOME/<product>/logs/` (default `~/.local/state/<product>/logs/`) | `<data>/secrets/` |
| macOS | `~/Library/Application Support/<Product>/` | `~/Library/Application Support/<Product>/Data/` | `~/Library/Logs/<Product>/` | `~/Library/Application Support/<Product>/Secrets/` |

Rules:

- Relative `XDG_*` values are invalid per the XDG specification and are ignored (the default is used).
- On Linux and macOS every directory is created with mode `0700` and `settings.json` is written with mode `0600`. On
  Windows the per-user profile ACLs apply.
- Windows: configuration lives in the **roaming** profile, while the cache, logs and secrets are machine-local. If a
  roaming profile brings `settings.json` to another computer, the secret references there do not resolve (DPAPI data
  and the MSAL cache are local); those accounts show "credentials required" and the user signs in again. Nothing
  breaks and no secret roams.

### 2.2 Portable mode

If a file named `portable.flag` exists next to the executable, the application runs in portable mode and keeps
everything below `<exe dir>/Data/`:

| Kind | Path |
| --- | --- |
| Configuration | `<exe dir>/Data/Config/` |
| Data (cache) | `<exe dir>/Data/Storage/` |
| Logs | `<exe dir>/Data/Logs/` |
| Secrets | `<exe dir>/Data/Secrets/` |

Portable mode does not make credentials portable: the OS-protected secret store is bound to the user and machine.
Moving the folder to another machine requires re-entering credentials until the portable vault
([ADR 0005](../adr/0005-secret-storage.md), Proposed) exists.

**Owner-only protection, fail closed.** The folder next to the executable may be readable by other local users, so
before anything is written there the application restricts each portable directory: on Windows a protected DACL that
grants only the current user and SYSTEM (inherited by files created inside), on Linux and macOS mode 0700. On Windows
the DACL is read back after it is set. If it cannot be applied or verified — access denied, missing privilege, an I/O
error, or a volume that keeps no ACLs — the application **refuses to start in portable mode**: it shows a localized
error window ("Portable data cannot be protected") naming the folder, writes a one-line reason to stderr, writes no log
file (the log folder is the unprotected folder itself) and exits with code 2. FAT, FAT32 and exFAT volumes (typical
USB sticks) are rejected up front because they cannot store ACLs; the user can move the application to an NTFS drive
or delete `portable.flag` to use the per-user folders. Behaviour on a real FAT/exFAT stick and on network shares is
**UNVERIFIED** (tested only with an injected failing ACL step and on NTFS).

**Not for installed copies.** A copy installed by the setup program ignores `portable.flag` (with a warning in the log) and
uses the per-user folders: the installer deletes the program folder on uninstall and upgrade, and the data with it. An
installed copy is recognized by Velopack's `Update.exe` in the parent folder and `sq.version` next to the executable.

## 3. `settings.json` schema version 1

### 3.1 Serialization conventions

System.Text.Json with source generation (`ConfigurationJsonContext`):

| Aspect | Rule |
| --- | --- |
| Encoding | UTF-8; a leading BOM is tolerated on read, not written. Indented output. |
| Syntax | Strict JSON: **no comments**, no trailing commas, maximum depth 64, maximum file size 16 MiB. |
| Property names | camelCase (`schemaVersion`, `displayName`, ...). |
| Enums | Member **names** exactly as in the C# enum (`"Imap"`, `"ImplicitTls"`, `"ReadOnly"`). Integers are rejected, so an unknown or undefined value can never be loaded. Flags enums use the .NET name list (`"Both"`, `"Personal, WorkOrSchool"`). |
| `AccountId` | 32 lowercase hex digits (GUID "N" format), e.g. `"3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b"`. Empty or malformed IDs fail the file. |
| Other GUIDs (rule IDs) | Standard GUID "D" format, e.g. `"6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f"`. |
| `SecretReference` | `"secret:<32 hex digits>"`. A value that is not a valid reference (for example a pasted plaintext password) is **discarded on read** (treated as no credential), a warning without the value is logged, and the value is never written back. |
| `TimeSpan` | `"hh:mm:ss"` (for example `"00:05:00"`). |
| `TimeOnly` | `"HH:mm:ss"` (for example `"22:00:00"`). |
| `Uri` | Absolute URI string. |
| Read-only/computed properties | Not written (`OAuthProviderRegistration.IsConfigured`, `RuleAction.IsDestructive`, `RuleAction.ChangesServerState`). |
| Unknown properties | Ignored on read and therefore **dropped on the next save** (the previous file survives as `.bak`). Data that older builds must preserve requires a schema version bump. |
| Required members | Missing `required` members (for example an account without `id`) make the whole file invalid; it is then treated as corrupt (section 4). |

### 3.2 Root object (`AppConfiguration`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `schemaVersion` | integer | `1` | Absent = version 0 (pre-release files); see section 5. |
| `general` | object | defaults | Section 3.5. |
| `ui` | object | defaults | Section 3.6. |
| `accounts` | array of account | `[]` | Section 3.3. Order in the array is not significant; display order is `sortOrder`. |
| `rules` | array of rule | `[]` | Section 3.7. |
| `ruleExecution` | object | defaults | Section 3.7.1. Added without a schema version bump: absent in older files = defaults. |
| `updates` | object | defaults | Section 3.5.1. Update preferences. Added additively: absent in older files = defaults. |
| `customOAuthRegistrations` | array of registration | `[]` | Advanced-mode OAuth registrations (section 3.8). |
| `agents` | object | absent | Handing messages over to agents ([ADR 0023](../adr/0023-handing-messages-to-agents.md)): `enabled`, `enabledId`, `targets` (`id`, `name`, `kind`), `allowedAccounts` (`accountId`, `fingerprint`, `id`), `allowedRules` (`ruleId`, `fingerprint`, `id`), `connection` (`port`, references to the secrets `password` and `subscriptions`, and optionally `tunnel` with `program`, `fingerprint`, `tunnelId` and a reference to the secret `key`; only with a ChatGPT Dot). The random IDs are new each time the switch is turned on or a permission is given, so that waiting messages keep to the permission they were queued with. Written only when it differs from the default. A permission whose rule or account is gone or changed is removed on save. An unreadable object is discarded, which turns everything off. The switch and the permissions are never restored from `settings.json.bak`. An export contains only `targets`. |

### 3.3 Account (`AccountSettings`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `id` | AccountId | required | Stable local identity; never derived from the address. |
| `displayName` | string | required | |
| `protocol` | `"Imap"` \| `"Pop3"` \| `"MicrosoftGraph"` \| `"GmailApi"` \| `"Mock"` | required | |
| `presetId` | string \| null | `null` | Preset the account was created from ([presets.md](../providers/presets.md)). |
| `emailAddress` | string \| null | `null` | |
| `userName` | string \| null | `null` | Login name when it differs from the address (IMAP/POP3). |
| `server` | object \| null | `null` | IMAP/POP3 only: `{ "host": string, "port": 1–65535, "security": "ImplicitTls" \| "StartTlsRequired" }`. There is **no plaintext value** ([ADR 0016](../adr/0016-no-plaintext-protocols.md)). `null` for API providers. |
| `authentication` | object | `{ "kind": "None" }` | Section 3.4. |
| `accessMode` | `"ReadOnly"` \| `"Manage"` | `"ReadOnly"` | Least privilege by default. |
| `isEnabled` | bool | `true` | Disabled accounts keep their settings and are not polled. |
| `monitoredFolders` | array of string | `[]` | Folder/label IDs; empty = the provider's inbox. Ignored while `monitorAllFolders` is on. |
| `monitorAllFolders` | bool | `false` | IMAP (providers with folders) only; ignored for POP3. Every folder the provider lists is monitored, discovered again on each synchronization (`IMailProvider.GetFoldersAsync`), except Trash, Junk, Drafts and Sent unless included in `allFolders`, and except `excludedFolders`. A second folder that is only named like one of these (a "Trash" next to the server's own "Deleted Items") follows the same option, and so do the subfolders of an excluded Trash or Junk folder. Folders with the "All mail" role are never included (they duplicate every other folder). At most 200 folders (`MonitoredFolderSelection.MaxFolders`); beyond that the first 200 (inbox first) are monitored and a warning is logged. A discovered folder that cannot be selected is skipped for that cycle without failing the others. |
| `allFolders` | object | `{ "includeTrash": false, "includeJunk": false, "includeDrafts": false, "includeSent": false }` | Which special folders `monitorAllFolders` includes. |
| `excludedFolders` | array of string | `[]` | Folder IDs that `monitorAllFolders` leaves out, with their subfolders: neither checked nor shown. The inbox cannot be excluded. Added additively. |
| `view` | object | `{ "folderDisplay": "FolderTree", "readFilter": "All", "flaggedOnly": false, "groupByFolder": false }` | Main-window view of the account; purely local, never sent to a server. `folderDisplay`: `"FolderTree"` (monitored folders as a tree under the account) \| `"Flat"` (account node only; it lists the messages of all monitored folders together with a Folder column). `readFilter`: `"All"` \| `"UnreadOnly"` (includes POP3 messages whose read state is unknown) \| `"ReadOnly"` (only messages known to be read; not applied to POP3). `flaggedOnly`: only messages known to be flagged. `groupByFolder`: the list of the whole account has a heading per folder (not for POP3). The filter applies when the account or one of its folders is selected and to the account's messages under "All accounts". The toolbar "Unread only" toggle (Ctrl+Shift+U, not persisted) overrides `readFilter` with `"UnreadOnly"` for the current view; `flaggedOnly` still applies. Undefined values in a hand-edited file are rejected like every enum (section 3.1). |
| `pollInterval` | TimeSpan | `"00:05:00"` | Minimum `00:01:00` (`AccountSettings.MinimumPollInterval`); POP3 additionally respects the server's `LOGIN-DELAY`. |
| `notifications` | object | `{ "enabled": true, "soundName": null }` | `soundName`: `null` = `general.defaultSoundName`, `""` = silent, otherwise a name listed there. |
| `color` | string \| null | `null` | `#RRGGBB` (anything else is ignored). New accounts get the first palette colour no other account uses (`AccountColorPalette.NextColor`; the palette is cycled when all ten are in use): the wizard when no colour was picked, demo accounts, and imports without a source colour (a PopMan `CustomColor` with `UseCustomColor` is kept). An account stored without a colour (older files, hand edits) is *shown* with a stable fallback colour chosen the same way in account order; the file is not rewritten until the account is saved. |
| `sortOrder` | integer | `0` | Display order. |
| `ruleIds` | array of GUID | `[]` | Rules explicitly assigned to this account; empty = rules decide by their own scope. |

### 3.4 Authentication binding (`AuthenticationSettings`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `kind` | `"None"` \| `"Password"` \| `"AppPassword"` \| `"OAuth2"` | `"None"` | `None` only for the mock provider. |
| `passwordReference` | SecretReference \| null | `null` | Password / app password in the secret store. |
| `oAuth` | object \| null | `null` | `{ "registrationId": string (required), "mode": "Standard" \| "Advanced" (default "Standard"), "providerAccountId": string \| null }`. `providerAccountId` is the MSAL `HomeAccountId` or Google `sub` remembered after sign-in — an identifier, not a secret. Token audience and scopes are derived from the registry and the protocol; they are never stored here. |

### 3.5 General settings (`GeneralSettings`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `language` | string \| null | `null` | `"en"`, `"cs"`, `"de"`, `"es"`, `"fr"`, `"it"`, `"nl"`, `"pl"`, `"ru"`; `null` follows the OS. Any other value means English. |
| `theme` | `"System"` \| `"Light"` \| `"Dark"` | `"System"` | |
| `compactMode` | bool | `true` | |
| `accountColorStyle` | `"Stripe"` \| `"RowTint"` \| `"LeftBorder"` \| `"None"` | `"Stripe"` | Settings > Appearance. How message lists with several accounts (All accounts, flat lists) mark the account: `Stripe` = coloured bar in the Account column; `RowTint` = the bar plus a light row background in the account colour (alpha chosen so every row text colour keeps a contrast of at least 4.5:1 in the light and dark theme); `LeftBorder` = a coloured left edge of the whole row; `None` = no account colour. A rule highlight colour of a message takes precedence over the account colour (priority: rule row background > rule highlight colour > account colour). Added additively: older files without the key load with `"Stripe"` (the previous look); an unknown name is rejected like every other enum value. |
| `startMinimized` | bool | `false` | |
| `minimizeToTray` | bool | `true` | |
| `closeToTray` | bool | `true` | |
| `startWithOperatingSystem` | bool | `false` | Settings > Window. The user turned autostart on. The real state is the per-user Windows entry `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value name = product name, `"<executable>" [--minimized]`; the settings window always shows that entry, not this value, and "start minimized" for autostart exists only as the argument of the entry. The value only lets the application repair, at startup, an entry whose executable no longer exists (never in a developer build). An entry turned off in Task Manager (`StartupApproved\Run`) is reported and never changed. Editing this value by hand registers nothing. |
| `notificationsEnabled` | bool | `true` | |
| `notificationPopup` | `"Desktop"` \| `"InWindow"` \| `"None"` | `"Desktop"` | Settings > Notifications. Where new mail is announced: `Desktop` = popup in the bottom-right corner of the primary screen, also while the main window is hidden; `InWindow` = toast in the main window; `None` = tray icon only. Application errors are always toasts in the main window. Added additively: older files load with `"Desktop"`. |
| `notificationPopupSeconds` | integer | `10` | Display time of the desktop popup; `0` or less = until closed, at most 3600. The settings window offers 5, 10, 20, 30 and until closed, plus a different value found in the file. Added additively. |
| `notificationPopupRespectsFullScreen` | bool | `true` | Settings > Notifications. No desktop popup while Windows reports a full-screen application or presentation. Added additively. |
| `notificationPopupRespectsSystemDoNotDisturb` | bool | `true` | Settings > Notifications. No desktop popup while the Windows notification mode is "priority only" or "alarms only" (Do not disturb). Needs a Windows 11 version with `ToastNotificationManagerForUser.NotificationMode`; elsewhere the option is disabled and has no effect. Added additively. |
| `notificationPopupSummaryAfterwards` | bool | `true` | Settings > Notifications. Messages held back by the two settings above are announced in one popup when the reason is over (checked every 5 seconds), without those read, deleted, moved or seen meanwhile. Kept in memory only; dropped when the application exits or its own quiet hours (`doNotDisturbFrom`) have begun. Added additively. |
| `hideNotificationDetails` | bool | `false` | Privacy: notifications show only accounts and counts, no subject or sender. |
| `notifyOnInitialSync` | bool | `false` | Also announce the messages found by the first synchronization of an account or folder. Never applies to the new listing after a change of server or user name. |
| `defaultSoundName` | string \| null | `null` | Settings > Notifications. `mail` (standard), `message`, `reminder`, `general`, `soft`: the notification sounds of Windows. `null` or an unknown name = `mail`, `""` = silent. Never a file path. |
| `doNotDisturbFrom`, `doNotDisturbUntil` | TimeOnly \| null | `null` | Local time; both null = disabled; the window may span midnight. |
| `maxConcurrentSyncs` | integer | `4` | Bounded global sync concurrency. |
| `cacheRetentionDays` | integer | `30` | Days removed-message rows and the notification ledger are kept. |
| `maxDestructiveRuleActionsPerRun` | integer | `25` | Safety cap of destructive rule actions per account and rule run (one sync cycle or one on-demand run); clamped to 0–1000, `0` disables destructive rule actions. See [rules.md §4](rules.md). |
| `messageOpenMode` | `"DoubleClickOpensWindow"` \| `"SingleClickOpensWindow"` \| `"PreviewPaneOnly"` | `"DoubleClickOpensWindow"` | Settings > Reading. Double-click (or Enter) opens the message in its own non-modal window; single-click mode opens or updates one reading window on a plain click (Ctrl/Shift clicks only select; Enter and double-click also bring it to the front); preview-pane-only never opens a window from the list (the Message menu "Open in new window" still does). Opening a message changes its read state on the server only with `markReadOnServerOnView`. The preview pane is toggled independently (F8, `ui.previewPaneVisible`). |
| `markReadOnView` | `"PreviewAndWindow"` \| `"MessageWindow"` \| `"Never"` | `"PreviewAndWindow"` | Settings > Reading. When viewing marks a message read **in this app** (local read state in the cache, kept across restarts): `PreviewAndWindow` = after the message stayed the only selected message in the preview pane for 1.5 s, or when it is opened in a message window; `MessageWindow` = only when opened in a window; `Never` = only with the Mark as read command. Added additively: older files load with `"PreviewAndWindow"`. |
| `markReadOnServerOnView` | bool | `false` | Settings > Reading. When `true`, viewing (as selected by `markReadOnView`) also sends Mark read to the server, for enabled accounts in Manage mode whose provider keeps a read state (IMAP, Graph, Gmail; never POP3). A server failure is only logged. Off by default: viewing never changes the server unless the user enables this. |
| `confirmOpenLinks` | bool | `true` | Settings > Reading, also the check box in the link question. When `false`, a link without a warning opens at once; a link with a warning always asks, and a blocked link never opens. Added additively. |
| `showFormattedMessages` | bool | `false` | The "Formatted (HTML)" switch of the preview and Settings > Reading: messages with HTML are shown in the isolated formatted view ([ADR 0017](../adr/0017-formatted-message-view.md)) where it is available. Added additively. |
| `loadRemotePictures` | bool | `false` | Settings > Reading: formatted messages load their pictures from the internet without a click, except in junk folders ([ADR 0018](../adr/0018-remote-pictures.md)). Only has an effect with `showFormattedMessages`. Added additively. |
| `groupAllAccountsByAccount`, `groupAllAccountsByFolder` | bool | `false` | Headings in the "All accounts" list per account and per folder; with both on, folders are below their account. Added additively. |
| `trayCountMode` | `"New"` \| `"Unread"` \| `"NewAndUnread"` \| `"None"` | `"New"` | Settings > Notifications. The number badge on the tray icon (PopMan-like): `New` = messages discovered after an account's initial synchronization and not yet seen (red badge); `Unread` = all unread messages (orange badge); `NewAndUnread` = the new count, or the unread count when nothing is new; `None` = no number. 1–99, "99+" above (1–9, "9+" in the 16 and 20 px icon images). The tooltip always lists the new and unread totals and up to five accounts. Added additively: older files load with `"New"`. |
| `deleteMode` | `"Immediate"` \| `"MarkForDeletion"` | `"Immediate"` | Settings > Deleting. What the Delete key, the toolbar Trash button and the Message/context menu delete item do: `Immediate` = move the selection to the Trash (as before); `MarkForDeletion` = mark or unmark the selection for deletion (PopMan-like, a local mark kept in the cache, `messages.marked_for_delete`); the toolbar button is then labelled "To delete", and after marking the selection goes on to the next message in the list (not after unmarking, and not from the message window). "Delete marked (N)" (toolbar, Message menu, context menu, tray menu) moves every marked message of every account to the Trash as one batch (one request per account, through the normal operation pipeline and capability checks) after one confirmation listing the count and the accounts; accounts that cannot move to the Trash (POP3, IMAP without MOVE, read-only) are skipped with their reason and keep their marks; where such an account can delete permanently, the dialog tells the user to select those messages and press Shift+Delete ("Delete marked" itself never deletes permanently). "Unmark all" clears every mark. Shift+Delete and Shift+click delete permanently in both modes (see `confirmPermanentDelete`). The message window's Delete key and button follow the same mode. Added additively: older files load with `"Immediate"`. |
| `confirmMoveToTrash` | bool | `true` | Settings > Deleting. Ask before moving messages to the Trash (Delete, Trash button, "Delete marked"). When `false` the move runs without a dialog; "Delete marked" still asks when some marked messages would be skipped. Added additively. |
| `navigationLayout` | `"SidePanel"` \| `"Tabs"` | `"SidePanel"` | Settings > Appearance > Account navigation, also View > Account tabs (saved immediately). `SidePanel` = the account and folder tree on the left; `Tabs` = the tree is hidden and a horizontal strip of tabs (All accounts, then every account in `sortOrder`) sits above the message list, with a folder combo box for folder-tree accounts; Ctrl+Tab / Ctrl+Shift+Tab switch tabs. Both layouts share the selection and `ui.selectedNavigation`; the tree keeps its stored width (`ui.navigationPaneWidth`) while hidden. Added additively: older files load with `"SidePanel"`; names only (an integer or unknown name makes the file invalid, section 4). |
| `confirmPermanentDelete` | bool | `true` | Settings > Deleting. Ask before deleting permanently (Message > Delete permanently, Shift+Delete, Shift+click on the Trash button or the delete menu item). Permanent deletion is only offered where the provider declares `PermanentDelete` (for IMAP only with UIDPLUS) and the account is enabled in Manage mode; otherwise the refusal reason is shown and nothing is sent. Added additively. |
| `mailClientPath` | string or absent | absent | Settings > Reading > Mail program. Full path of the program (`.exe`) that "Open mail program" starts, without arguments. Absent or `null` = the program Windows uses for `mailto:` links. Written only when set. A program that no longer exists is not started and nothing replaces it. Added additively. |

#### 3.5.1 Update preferences (`UpdateSettings`, root property `updates`)

Settings > Updates. A check reads the public release list of the project on GitHub and shows a newer version with its
changes; the user downloads it from the release page. Nothing is downloaded or installed by the application. An installed
pre-release always gets newer pre-releases. Installing from inside the application is backlog item 9.1, see
[ADR 0013](../adr/0013-packaging-and-updates.md).

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `checkAutomatically` | bool | `false` | Check once a day. Off: only Help > Check for updates contacts GitHub. |
| `includePrereleases` | bool | `false` | "Include pre-release versions". |
| `source` | string | `"GitHubReleases"` | The only source; shown read-only and always written as `"GitHubReleases"`. |
| `lastAutomaticCheckUtc` | DateTimeOffset \| null | `null` | When the last automatic check got an answer (written by the application). |

### 3.6 UI preferences

`ui` (`UiPreferences`) is purely cosmetic and safe to reset. The main window also keeps its view state here so it survives a
restart: the selected navigation node, the "Unread only" toggle of All accounts and the sort. They are written 1 s after the
last change (debounced, only when the state actually changed) and again at exit; the search text is never stored.

| Property | Type | Default |
| --- | --- | --- |
| `windowWidth`, `windowHeight`, `windowX`, `windowY` | number \| null | `null` |
| `windowMaximized` | bool | `false` |
| `navigationPaneWidth`, `previewPaneHeight` | number \| null | `null` |
| `previewPaneVisible` | bool | `true` |
| `messageActionsVisible` | bool | `true` |
| `columns` | array of `{ "id": string, "displayIndex": int, "width": number, "isVisible": bool }` | `[]` (built-in layout) |
| `sortColumn` | string \| null | `null` |
| `sortDescending` | bool | `true` |
| `unreadOnly` | bool | `false` |
| `selectedNavigation` | `{ "accountId": string \| null, "folderId": string \| null }` \| null | `null` (All accounts) |
| `ruleHistoryAll` | bool | absent = `false` | The rule history shows all rules. Written only when `true`. |
| `messageWindow` | `{ "x": number \| null, "y": number \| null, "width": number \| null, "height": number \| null, "maximized": bool }` \| null | `null` (default size, centred) |

`messageWindow` is the last normal-state placement of a message window, shared by all message windows (position in physical
pixels, size in device-independent units). It is recorded when a message window closes; a placement that is no longer on any
screen falls back to the default, and further windows opened at the same time are cascaded.

Column `id`s are view-independent strings, so replacing the grid control keeps layouts. The IDs are `Account`, `Read`, `Sender`,
`SenderAddress`, `Subject`, `Folder`, `Received`, `Size`, `Attachment`, `Flag`, `RuleMatches` and `Status`; they are matched case-insensitively,
unknown IDs are ignored. The `Folder` column is hidden by default and shown automatically (without changing the saved layout)
while a flat account is selected. Sorting by `Received`, `Subject`, `SenderAddress` or `Size` is executed by the cache over all matching
messages; the other columns sort only the loaded rows (at most 5000)
([ADR 0009](../adr/0009-message-list-control.md)).

`unreadOnly` is the toolbar "Unread only" toggle as set while All accounts is selected (accounts have their own read filter in
`accounts[].view`). `selectedNavigation` is the last selected node: `null` = All accounts; an `accountId` alone = the account;
with a `folderId` (the folder's scope ID) = that folder of the account's folder tree. It is restored before the first list
query; a removed account falls back to All accounts, and a folder that is no longer listed (or a flat account) falls back to
its account. Both are added additively: older files load with All accounts and the toggle off.

### 3.7 Rules (`MailRule`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `id` | GUID | required | |
| `name` | string | required | |
| `isEnabled` | bool | `true` | |
| `mode` | `"Simulation"` \| `"Active"` | `"Simulation"` | New and imported rules start in simulation. |
| `destructiveActionsAuthorized` | bool | `false` | Explicit user authorization for destructive actions. |
| `order` | integer | `0` | Ascending evaluation order. |
| `appliesTo` | `"New"` \| `"Unread"` \| `"All"` | absent = `"New"` | Messages on which server actions run ([rules.md §2](rules.md)). Written only when it is wider than `New`; an unreadable value means `New`. Earlier versions ignore it. |
| `stopProcessing` | bool | `false` | |
| `accountScope` | array of AccountId | `[]` | Empty = all accounts. |
| `conditions` | group | `{ "mode": "All" }` | Group: `{ "mode": "All" \| "Any", "conditions": [condition], "groups": [group], "negate": bool }`. Condition: `{ "field": RuleField, "operator": RuleOperator, "value": string, "headerName": string \| null, "caseSensitive": bool, "negate": bool }`. |
| `agentHandoff` | object | absent | `{ "targetId": GUID, "includeText": bool, "includeAttachments": bool }`: hand matching new messages over to an agent ([rules.md §4.1](rules.md)). The last two are written only when `true`. |
| `actions` | array | `[]` | `{ "kind": RuleActionKind, "argument": string \| null }` (colour, category, sound name or folder ID). `DeletePermanently` is written as `"MoveToTrash"` with `"permanently": true`, so that earlier versions never delete more than they can move to Trash. |

`RuleField`, `RuleOperator` and `RuleActionKind` values are the member names in `src/MailMonitor.Core/Rules/MailRule.cs`.
How rules are executed is described in [rules.md](rules.md).

#### 3.7.1 Rule execution (`RuleExecutionSettings`)

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `allowBodyFetchForRules` | bool | `true` | Allows downloading message bodies (read-only, bounded, in memory only) when an enabled rule has a body condition. `false` = body conditions never match. See [privacy.md](../privacy.md). |
| `maxBodyFetchBytes` | integer | `262144` | Largest raw message downloaded for a body condition; larger messages are not fetched. Clamped to 16 KiB–4 MiB. |
| `maxBodyTextChars` | integer | `65536` | Plain-text characters available to body conditions. Clamped to 1024–262144. |
| `maxBodyFetchesPerCycle` | integer | `50` | Body downloads per account and rule run. Clamped to 0–500. |

The destructive-action cap stays in `general.maxDestructiveRuleActionsPerRun` (section 3.5).

### 3.8 Advanced OAuth registrations

`customOAuthRegistrations` holds `OAuthProviderRegistration` objects created in advanced mode (public client data
only). Field reference and validation: [authentication/overview.md §3–§5](../authentication/overview.md#3-oauth-provider-registry).
**Client secrets are never written to `settings.json`:** the store drops any `clientSecret` on save and logs a warning.
Schema version 1 has no secret-reference field for an advanced client secret, so an advanced registration that needs
a (non-confidential) Google desktop secret must currently be re-entered per session or supplied through
`oauth-providers.local.json` (open item, see [authentication/overview.md §4](../authentication/overview.md#4-registry-sources-and-merge-order)).

### 3.9 Example

Synthetic values only.

```json
{
  "schemaVersion": 1,
  "general": {
    "language": null,
    "theme": "System",
    "compactMode": true,
    "accountColorStyle": "Stripe",
    "startMinimized": false,
    "minimizeToTray": true,
    "closeToTray": true,
    "startWithOperatingSystem": false,
    "notificationsEnabled": true,
    "notificationPopup": "Desktop",
    "notificationPopupSeconds": 10,
    "notificationPopupRespectsFullScreen": true,
    "notificationPopupRespectsSystemDoNotDisturb": true,
    "notificationPopupSummaryAfterwards": true,
    "hideNotificationDetails": true,
    "notifyOnInitialSync": false,
    "defaultSoundName": null,
    "doNotDisturbFrom": "22:00:00",
    "doNotDisturbUntil": "07:00:00",
    "maxConcurrentSyncs": 4,
    "cacheRetentionDays": 30,
    "maxDestructiveRuleActionsPerRun": 25,
    "messageOpenMode": "DoubleClickOpensWindow",
    "markReadOnView": "PreviewAndWindow",
    "markReadOnServerOnView": false,
    "confirmOpenLinks": true,
    "showFormattedMessages": false,
    "loadRemotePictures": false,
    "trayCountMode": "New",
    "deleteMode": "Immediate",
    "confirmMoveToTrash": true,
    "confirmPermanentDelete": true,
    "navigationLayout": "SidePanel"
  },
  "ui": {
    "windowWidth": 1100,
    "windowHeight": 700,
    "windowX": null,
    "windowY": null,
    "windowMaximized": false,
    "navigationPaneWidth": 220,
    "previewPaneHeight": 240,
    "previewPaneVisible": true,
    "messageActionsVisible": true,
    "columns": [
      { "id": "Account", "displayIndex": 0, "width": 120, "isVisible": true },
      { "id": "Subject", "displayIndex": 1, "width": 420, "isVisible": true }
    ],
    "sortColumn": "Received",
    "sortDescending": true,
    "unreadOnly": false,
    "selectedNavigation": null
  },
  "accounts": [
    {
      "id": "3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b",
      "displayName": "Work IMAP",
      "protocol": "Imap",
      "presetId": null,
      "emailAddress": "user@example.org",
      "userName": null,
      "server": { "host": "imap.example.org", "port": 993, "security": "ImplicitTls" },
      "authentication": {
        "kind": "Password",
        "passwordReference": "secret:0123456789abcdef0123456789abcdef",
        "oAuth": null
      },
      "accessMode": "Manage",
      "isEnabled": true,
      "monitoredFolders": [],
      "pollInterval": "00:05:00",
      "notifications": { "enabled": true, "soundName": null },
      "color": "#2E7D32",
      "sortOrder": 0,
      "ruleIds": []
    },
    {
      "id": "9b8a7c6d5e4f40312a1b0c9d8e7f6a5b",
      "displayName": "Personal Outlook",
      "protocol": "MicrosoftGraph",
      "presetId": null,
      "emailAddress": "someone@example.com",
      "userName": null,
      "server": null,
      "authentication": {
        "kind": "OAuth2",
        "passwordReference": null,
        "oAuth": { "registrationId": "microsoft", "mode": "Standard", "providerAccountId": null }
      },
      "accessMode": "ReadOnly",
      "isEnabled": true,
      "monitoredFolders": [],
      "pollInterval": "00:05:00",
      "notifications": { "enabled": true, "soundName": "" },
      "color": null,
      "sortOrder": 1,
      "ruleIds": []
    }
  ],
  "rules": [
    {
      "id": "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f",
      "name": "Newsletter highlight",
      "isEnabled": true,
      "mode": "Simulation",
      "destructiveActionsAuthorized": false,
      "order": 0,
      "stopProcessing": false,
      "accountScope": [],
      "conditions": {
        "mode": "Any",
        "conditions": [
          { "field": "SenderDomain", "operator": "EndsWith", "value": "news.example.net", "headerName": null, "caseSensitive": false, "negate": false }
        ],
        "groups": [],
        "negate": false
      },
      "actions": [ { "kind": "Highlight", "argument": "#FFF59D" } ]
    }
  ],
  "updates": {
    "checkAutomatically": false,
    "includePrereleases": false,
    "source": "GitHubReleases"
  },
  "customOAuthRegistrations": []
}
```

## 4. Atomic save, backup and corruption handling

`JsonConfigurationStore` serializes all loads and saves through one gate and follows this sequence:

1. **Save:** re-read the schema version of the file about to be replaced (a newer build may have written it meanwhile;
   if so, refuse). Serialize, write `settings.json.tmp` with write-through and flush to disk, copy the current
   `settings.json` to `settings.json.bak` (only if the current file is readable; an unreadable one is quarantined
   instead so it never replaces a good backup), then rename the temporary file over `settings.json` in one step. On
   any failure the temporary file is deleted and the error propagates.
2. **Load, missing file:** defaults (`new AppConfiguration()`); nothing is written until the first save.
3. **Load, corrupt file** (invalid JSON, wrong types, missing required members, oversized): the file is renamed to
   `settings.json.corrupt-<yyyyMMddTHHmmssfffZ>` and the backup is loaded; if the backup is unusable too, defaults are
   used. The corrupt file is never deleted. Log entries name the JSON path and position, never content.

## 5. Schema versioning and migration

- `AppConfiguration.CurrentSchemaVersion` = **1**. Every saved file carries `schemaVersion`.
- **Older files** are migrated forward by an ordered, contiguous chain of `IConfigurationMigration` steps
  (`FromVersion` → `FromVersion + 1`) operating on the raw JSON tree, so a step can rename or reshape properties that
  no longer exist in the object model. Steps must not perform I/O. Version 0 (no `schemaVersion`) → 1 only normalizes
  malformed section types and stamps the version. The migrated form is written on the next save; the previous file is
  kept as `settings.json.bak`.
- **Newer files** (`schemaVersion` > supported): `LoadAsync` throws `UnsupportedConfigurationVersionException`, and the
  store refuses every later save. The application must explain that a newer version wrote the configuration and must
  not continue in a way that would overwrite it (start read-only or exit). This prevents older builds from destroying
  newer settings (spec §17).
- Every schema change adds a migration step and migration tests for every supported earlier version. Account IDs,
  secret references, rules and supported UI preferences must survive migrations unchanged; migrations never force
  re-authentication unless a documented breaking change requires it.

## 6. What is never stored in configuration

- Passwords, app passwords, OAuth access or refresh tokens, authorization codes, PKCE verifiers, ID tokens.
- OAuth client secrets (dropped on save, see 3.8).
- Message bodies, attachments, subjects or any message metadata (those live only in the cache).
- Runtime state: last sync, last error, authentication status, next schedule (cache table `account_status`).
- Machine-specific secrets of any kind (DPAPI blobs, keychain items).

Plaintext credentials found in the file (for example a password typed into `passwordReference`) are discarded on load
(3.1).

## 7. Export and import

File menu, `settings_transfer` in the infrastructure crate. The file is
`{ "format": "settings-export", "version": 1, "exportedUtc": ..., "settings": { ... } }` with `settings` as in `settings.json`.

**Export** contains accounts, rules, general settings, rule execution, updates, and the names and IDs of agents. It never contains:

- passwords, sign-ins or references to them (`passwordReference`, `oAuth.providerAccountId`),
- the OpenAI key, the tunnel, the connection, the main switch and the permissions of agents,
- own OAuth registrations (they may contain a secret), the mail program, window positions and columns, demo accounts.

It still contains addresses, server names and rules, which the application says before saving.

**Import** treats the file as untrusted: at most 16 MiB, 500 accounts and 2000 rules; newer versions are refused. After a preview it
copies the settings to `settings.json.before-import-<UTC time>` and then only adds:

- An account that exists already (same ID, or same protocol, server, user name and sign-in) stays unchanged. Added accounts must be
  valid and need their password or sign-in.
- A rule with an existing ID stays unchanged. Added rules follow the existing ones; server-changing rules are set to `Simulation`. A
  rule never applies to more accounts than before: one whose accounts are all missing is turned off.
- Agents are added by name. The rule keeps its choice of an agent, but the handover and every permission must be given again.
- General settings and update preferences are replaced, except `startWithOperatingSystem`, `mailClientPath` and the
  update source. The safer value stays for `confirmMoveToTrash`, `confirmPermanentDelete`, `confirmOpenLinks`, `deleteMode`,
  `hideNotificationDetails`, `showFormattedMessages`, `loadRemotePictures`, `markReadOnServerOnView`,
  `maxDestructiveRuleActionsPerRun`, `checkAutomatically` and `includePrereleases`. The preview says when this happens.
- `ruleExecution` is taken over only when there are no rules yet, because it changes what existing rules do.

To return to the settings before an import, end the application and rename the copy to `settings.json`. The handover to agents is off in the copy and must be allowed again.

## 8. Cache database

Single SQLite database `cache.db` behind `IMailboxCache`. Non-authoritative: deleting it loses only local annotations
and history, never server data. Parameterized SQL only; every sync step is one transaction.

### 8.1 Schema version 1 (overview)

| Table | Key | Content |
| --- | --- | --- |
| `schema_version` | single row (`id = 1`) | Current cache schema version. Migrations are append-only, each in its own transaction with the version update. |
| `messages` | (`account_id`, `provider_id`) | `MessageSummary` fields: subject, sender name/address, recipients (JSON), `received_utc`, size and approximate flag, nullable `is_read`/`is_flagged`/`has_attachments` (null = unknown), Message-ID header (informational), selected headers (JSON), folder IDs (JSON), a normalized search text; `first_seen_utc`, `last_seen_utc`, `removed_utc` (soft delete), local annotations (JSON: highlight colour, categories, matched rules), last operation kind/state. |
| `message_scopes` | (`account_id`, `scope_id`, `provider_id`) | Which monitored scope (folder/label or `"inbox"`) currently contains a message; cascades with `messages`. A message removed from one scope stays while another scope references it. |
| `cursors` | (`account_id`, `scope_id`) | Opaque provider cursor and update time. |
| `notified` | (`account_id`, `provider_id`) | Notification ledger: keys already announced (`MarkNotifiedAsync` is atomic and persistent, so restarts never re-announce). |
| `account_status` | `account_id` | `AccountRuntimeStatus`: connection state, authentication status, last attempt/success, next schedule, sanitized last error, consecutive failures. |

Indexes support the default sort (`received_utc`, per account), sender, subject, size and cleanup by `removed_utc`.
Timestamps are stored in UTC.

### 8.2 Semantics

- Removed messages are soft-deleted (`removed_utc`) so a reappearing key (for example after an ambiguous operation)
  is recognized; `CleanupAsync(retention)` purges removed rows and old ledger entries after
  `GeneralSettings.cacheRetentionDays`.
- Operation outcomes are recorded without removing rows (`RecordOperationStateAsync`); a row disappears only through a
  sync result (explicit removal or snapshot pruning).
- Bodies and attachments are **not** stored.
- The database is not encrypted (threat model RR-5). The UI and documentation must not claim otherwise; directory
  permissions (section 2) are the protection.

### 8.3 Rebuild and recovery

- **Rebuild for one account** (`DeleteAccountDataAsync`): removes every row of the account, including cursors, ledger
  and runtime status. The next sync is the account's initial sync, so notifications are suppressed unless
  `notifyOnInitialSync` is enabled. The server is not touched.
- **Account removal:** cache rows (as above), secrets and MSAL account, then the configuration entry
  (`IAccountService.RemoveAsync`).
- **Corruption:** a database that cannot be opened or fails its integrity check is moved aside and recreated; all
  accounts resync as initial syncs. A cache with a newer schema version than the build supports is not modified; the
  build works with a fresh cache file instead.
- **Delete all local data** removes configuration, cache, logs, the secrets directory and MSAL cache.

### 8.4 Schema version 2 (rules)

Migration 2 is additive: it only creates the tables below; existing tables and rows are unchanged, so a version 1
`cache.db` opens and keeps all messages, cursors and ledgers. (A build that only knows version 1 treats a version 2 file
as newer and works with a fresh cache instead, see section 8.3.)

| Table | Key | Content |
| --- | --- | --- |
| `rule_annotations` | (`account_id`, `provider_id`), foreign key to `messages` with `ON DELETE CASCADE` | Result of the local rule actions for a message: rule-set hash, evaluation time, highlight colour, categories (JSON), matched rule IDs and names (JSON), suppress-notification flag, sound request. When present, `IMailboxCache` reads `Local.HighlightColor`, `Categories` and `MatchedRules` from this row instead of `messages.local_json`. |
| `rule_history` | autoincrement `id` | Rule execution history: time, rule ID and name, account, message key, action, outcome (`Simulated`/`Executed`/`Skipped`/`Failed`), reason code, subject truncated to 120 characters. At most 5000 rows and 30 days. No bodies or addresses. |
| `rule_action_ledger` | (`rule_id`, `rule_hash`, `account_id`, `provider_id`, `action`, `disposition`, `detail`) | Loop protection: server actions already attempted, simulated or skipped per rule content. At most 200 000 rows and 400 days. Besides provider message IDs, `provider_id` may hold a content identity (`U+0001` + `content:` + SHA-256 hex of Message-ID, sender address and subject) for attempted actions. |

`DeleteAccountDataAsync` removes the account's rows from all three tables. Semantics: [rules.md](rules.md).

Compatibility of later changes (no schema change, no migration): `rule_annotations.rule_set_hash` now holds
`RuleFingerprint.ComputeEvaluationInputs` (rule set plus each account's display name and rule assignment) instead of the
rule-set hash alone. Annotations written before simply count as outdated and are recomputed once by the background
recompute after the first start. Content-identity ledger rows use the existing columns; older ledgers without them keep
working (such messages are protected by their provider key only).

### 8.5 Schema version 4 (marks for deletion)

Migration 4 is additive: `ALTER TABLE messages ADD COLUMN marked_for_delete INTEGER NOT NULL DEFAULT 0` and a partial index
`ix_messages_marked` on marked rows. A version 3 `cache.db` opens with nothing marked. (Version 3 added
`messages.local_read` and `messages.is_new`, see [implementation-status.md](../implementation-status.md).)

- `SetMarkedForDeleteAsync(keys, marked)` changes only present (not removed) messages and returns how many changed;
  `GetMarkedForDeleteAsync` returns the present marked keys, grouped by account and newest first. `LocalMessageState.MarkedForDelete`
  is read from the column; `SetLocalStateAsync` ignores it.
- A mark is local only and never sent to a server. It is cleared when the message is removed by a sync (soft delete), so a
  message deleted elsewhere takes its mark with it, and a message that reappears is not marked.
- Marks are set by the user (Delete in mark mode) or by the rule action `MarkForDeletion` ([rules.md](rules.md)); they are
  executed only by the user's "Delete marked" command.

### 8.6 Schema version 5 (handing over to agents)

Migration 5 is additive: it creates the table `agent_handoffs` and the index `ix_messages_internet_id`. A version 4 `cache.db` keeps everything. A version of the application that knows
only version 4 treats the file as newer and works with a fresh cache (section 8.3).

One row per rule and message: random case ID, rule, account, target, times, state, reason code, attempts and a hash that
identifies the consents the message was queued with. The passed data (sender, subject,
time of receipt) are stored only while the row is waiting, being sent, or can be read by the agent. Closed rows are kept 30 days. `DeleteAccountDataAsync` removes the
rows of the account.
