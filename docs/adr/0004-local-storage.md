# ADR 0004: Local storage — versioned JSON configuration and SQLite metadata cache

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §11 (no secrets in files), §13 (local data storage), §17 (backward compatibility)
- **Related decisions:** [ADR 0003](0003-provider-contract-and-message-identity.md), [ADR 0005](0005-secret-storage.md)

## Context

The specification requires versioned JSON for configuration and SQLite for message metadata and synchronization
state; explicit schema versions for both; protection against older versions destructively overwriting newer formats;
no persistent caching of bodies or attachments by default; parameterized SQL; recovery from corrupted caches; and a
remote mailbox that always stays authoritative.

## Decision

1. **Configuration** is one JSON document (`settings.json`) that serializes `AppConfiguration`
   (`MailMonitor.Core.Configuration`) with System.Text.Json. It carries an explicit `schemaVersion`
   (`AppConfiguration.CurrentSchemaVersion`, currently **1**). It contains no secrets: credentials appear only as
   opaque `SecretReference` strings; OAuth tokens never appear at all.
2. **Saves are atomic** (write to a temporary file in the same directory, flush, then replace) and keep a backup of
   the previous file. A corrupted or unreadable file is never silently replaced by defaults.
3. **Version handling.** Older schema versions are migrated forward in memory, step by step on the raw JSON tree; the
   migrated form is written on the next save, and the pre-migration file is preserved as the backup. A file with a
   **newer** schema version causes
   `UnsupportedConfigurationVersionException`; the application then refuses to save the configuration, so an older
   build can never overwrite a newer format.
4. **Cache.** A single SQLite database holds message metadata (`MessageSummary` fields and selected headers), local
   annotations (`LocalMessageState`), per-scope sync cursors, the notification ledger, operation states and
   `AccountRuntimeStatus`. It is accessed only through `IMailboxCache`, with parameterized SQL and transactions. Its
   schema has its own version (`CacheStatistics.SchemaVersion`).
5. **The cache is non-authoritative.** It can be deleted and rebuilt at any time without touching the server. A
   cache that fails to open or fails an integrity check is moved aside and recreated; the next sync for each account is
   then treated as an initial sync (no notification storm).
6. **No bodies or attachments are cached persistently by default.** Explicitly downloaded messages (preview/export)
   live in memory or in a user-chosen file.
7. Runtime status (last sync, last error, authentication status) lives in the cache, not in the configuration, so the
   configuration file changes only when the user changes settings.

Details, file locations and the full schema: [configuration.md](../architecture/configuration.md).

## Consequences

- Configuration survives upgrades and downgrades are safe (read-only refusal instead of data loss).
- The cache still contains privacy-relevant data (subjects, senders, timestamps). Standard SQLite is **not
  encrypted**; the documentation and UI must not claim otherwise. Optional database encryption is a Phase 9
  evaluation item (threat model RR-5).
- Losing the cache costs only a resynchronization; losing `settings.json` is mitigated by the backup file and by
  settings export.
- Two schema versions (configuration and cache) must each have migration tests for every supported previous version.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Everything in SQLite | Configuration would not be human-readable, diffable or easily exportable without credentials. |
| INI / registry (PopMan style) | No nested structures, no schema version, registry is Windows-only. |
| Embedded document database (LiteDB etc.) | Extra dependency without benefit over SQLite. |
| Encrypted SQLite (SQLCipher) by default | Extra native dependency and key management; deferred to an optional feature. |

## References

- [Configuration and storage](../architecture/configuration.md)
- [Threat model](../security/threat-model.md) (AS-5, AS-6, RR-5)
- Code: `src/MailMonitor.Core/Configuration/*.cs`, `src/MailMonitor.Core/Storage/IMailboxCache.cs`
