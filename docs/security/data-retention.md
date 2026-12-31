# Data retention and deletion

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: design baseline, 2026-12-09. Phase 1 implements the local configuration, the SQLite cache, logging and the secret-store interfaces against synthetic data. Items marked *planned* are not implemented yet; check [../implementation-status.md](../implementation-status.md) for the current state. Related: [../privacy.md](../privacy.md) (data inventory), [credential-storage.md](credential-storage.md) (secrets), [threat-model.md](threat-model.md) (AS-5, RR-5).

The remote mailbox is always authoritative. Deleting or rebuilding local data never changes anything on the mail server.

## 1. Summary

| Data | Default retention | Cleanup trigger | Manual deletion |
| --- | --- | --- | --- |
| Message metadata of messages still on the server | As long as the message is in a monitored scope | Removal reported by the server or a complete snapshot | Clear cache, remove account, delete all local data |
| Metadata of messages no longer on the server | `CacheRetentionDays` (default 30 days) after it disappears | Periodic cleanup | As above |
| Notification ledger | Same retention period as the related metadata | Periodic cleanup | As above |
| Messages waiting for an agent (sender, subject, time of receipt) | Until sent, failed, cancelled or expired, at most 24 hours while the application runs; for a ChatGPT Dot until 30 minutes after it read the message | State change of the handover | As above; turning handing over off cancels them |
| History of handovers (no content) | 30 days | With the next handover and at every start | As above |
| Synchronization cursors and account status | Life of the account | Replaced on every successful sync; cleared on `CursorInvalid` | Cache rebuild, account removal |
| Message bodies and attachments | Not stored (memory only during preview and while an agent reads a message whose rule allows them) | n/a | n/a |
| Explicit `.eml` exports | Until you delete them | Never automatic (user-owned files) | Delete the file |
| Log files | Rolling: at most 14 files of at most 10 MB each | Oldest file deleted when the limit is exceeded | Delete the `logs` folder, or delete all local data |
| Configuration backup | Previous version kept on each save | Overwritten by the next save | Delete all local data |
| Copy of the settings before an import (`settings.json.before-import-<time>`) | Until you delete it | Never automatic | Delete the file |
| Secrets (passwords, refresh tokens, MSAL cache) | Life of the account | Replaced on token refresh or password change | Remove account, delete all local data |
| OpenAI key and password of the tunnel for ChatGPT Dots | Until the last Dot is removed | Replaced when you enter another key or create a new connection | Remove the last Dot, delete all local data |

## 2. Message metadata cache (SQLite)

- **What:** provider message IDs, folder or label, subject, sender, timestamps, size, flags, attachment indicator, local annotations, last operation state. No bodies or attachments by default (spec §13).
- **While a message is on the server:** the row is kept and updated by synchronization.
- **When it disappears:** only an explicit removal from the server (delta `@removed`, Gmail history, QRESYNC `VANISHED`) or a **complete snapshot** marks a cached message as gone. A partial listing never does (spec §9; `SyncResultKind.Partial`). Rows marked as gone are deleted by cleanup after the retention period.
- **Retention setting:** `CacheRetentionDays` in the general settings (default 30). Cleanup runs through `IMailboxCache.CleanupAsync` with that period, periodically while the app runs and at startup (exact schedule: see implementation status).
- **Initial synchronization limit:** only the newest messages are fetched initially (default 500 per scope); older messages are loaded on demand. This keeps the cache small.
- **Cache rebuild:** deletes all rows of an account (`DeleteAccountDataAsync`) and resynchronizes from the server. Local annotations (highlights, categories) of that account are lost. By design, the resynchronization after a rebuild is treated as an initial synchronization, whose notifications are suppressed unless you enabled them, so a rebuild should not re-announce old mail (verify against the implementation status).
- **Corruption:** if the database cannot be opened or fails integrity checks, it is moved aside and rebuilt from the server. The damaged file is kept for diagnosis only until the next successful start, then deleted (planned behaviour; see implementation status).
- SQLite deletes do not immediately overwrite freed pages. After large deletions the database is compacted (`VACUUM`) so removed subjects and senders do not linger in free pages (planned).

## 3. Notification ledger

- Records which message keys were already announced, so restarts never produce duplicate notifications (`IMailboxCache.MarkNotifiedAsync`).
- Entries are kept at least as long as the related metadata, and removed by the same retention cleanup. Removing ledger entries earlier would risk duplicate notifications for messages that are still on the server.

## 4. Logs

- Rolling log files in the `logs` folder of the app data directory: **at most 14 files of at most 10 MB each** (about 140 MB worst case). When the limit is reached the oldest file is deleted.
- Logs never contain passwords, tokens, authorization codes or headers, raw authentication exchanges, message bodies or attachment contents. Real email addresses are not logged unless an explicit diagnostic option is enabled; turn it off again after diagnosis and delete the logs written meanwhile.
- Logs can still contain account display names, host names, folder names, error categories and timestamps. Treat them as personal data.
- The log level is configurable. Verbose levels are for short diagnostic sessions only.
- Diagnostic exports are created only on request, sanitized, and saved where you choose. The app does not keep copies.

## 5. Configuration and backups

- The configuration file contains no secrets. On each save the previous version is kept as a backup so a failed or interrupted write can be recovered (`IConfigurationStore`).
- A configuration written by a newer application version is never overwritten by an older version (spec §17).
- Settings exports are created only on request and exclude credentials by default.
- The application does not create other backup copies. System backup tools (File History, Time Machine, Déjà Dup, cloud sync) may copy the app data directory, including the unencrypted cache; exclude it if that is a concern. OS vault items follow the vault's own backup rules.

## 6. Account removal

Removal is an explicit, confirmed action. The steps run in this order; each step is idempotent, and failures are reported to the user, never silently ignored (see [credential-storage.md](credential-storage.md) §12):

1. Stop monitoring the account and cancel its in-flight operations.
2. Optional and user-confirmed: revoke the remote grant (Google token revocation). For Microsoft accounts the app explains how to remove the app's consent in the Microsoft account or tenant settings.
3. Delete every secret owned by the account from the secret store (password, refresh token, related keys).
4. Remove the account from the MSAL token cache (Microsoft accounts).
5. Delete the account's rows from SQLite: metadata, cursors, ledger, status, annotations.
6. Remove the account from the configuration (atomic save). Rules that explicitly referenced the account are reported so you can adjust them.
7. Offer to delete orphaned secrets that no configured account references (never automatic).

What removal does **not** do: it does not delete or change any message on the server, and it does not sign you out of your provider in the browser or in Windows.

Disabling an account (instead of removing it) keeps its settings, secrets and cache but stops monitoring.

## 7. Delete all local data

"Delete all local data" (planned UI action) removes, after confirmation:

- the configuration file and its backup;
- the SQLite database (and its `-wal`/`-shm` files);
- the log files;
- all secrets owned by the app in the OS vault, MSAL cache files and vault entries, the portable encrypted vault and its backup, and the DPAPI overflow directory.

It does not touch the mail servers, exported `.eml` files or settings exports you saved elsewhere, or the original PopMan installation.

### Manual deletion (if the app cannot start)

1. Exit the app (including the tray icon).
2. Delete the app data directory (per-user location, or the application folder in portable mode). The diagnostics screen and [../implementation-status.md](../implementation-status.md) give the exact path.
3. Remove the app's entries from the OS vault: Windows Credential Manager (generic credentials whose target name starts with the product name, per the design in [credential-storage.md](credential-storage.md) §6.1), macOS Keychain Access, or your Secret Service manager (Seahorse, KWallet, KeePassXC).
4. Optionally revoke the app's access in your Microsoft account or Google account security settings.

## 8. Uninstallation

Uninstalling the application (planned installer, Phase 7) removes program files only. User data and secrets are kept so a reinstall or upgrade keeps your accounts. To remove everything, run "Delete all local data" before uninstalling, or follow the manual steps above.
