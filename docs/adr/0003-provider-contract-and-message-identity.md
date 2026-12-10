# ADR 0003: Provider contract and message identity

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §6 (provider abstraction), §7.1–§7.4, §8.3 (operation states), §9 (synchronization)
- **Related decisions:** [ADR 0002](0002-modular-monolith-and-project-layout.md), [ADR 0004](0004-local-storage.md)

## Context

The application monitors very different back ends: IMAP (folders, UIDs, UIDVALIDITY, optional CONDSTORE/QRESYNC),
POP3 (single maildrop, UIDL, transactional deletion), Microsoft Graph (folders, immutable IDs, delta links) and the
Gmail API (labels, message IDs, history IDs). The specification requires explicit capability reporting, no misleading
emulation, account- and provider-specific stable identities (never the RFC 5322 Message-ID), incremental sync with
cursors that advance only after changes are applied, partial listings that are never mistaken for deletions, and
distinct pending/confirmed/failed/ambiguous operation states without blind retries of destructive operations.

## Decision

The contract in `MailMonitor.Core` (`Providers`, `Messages` namespaces) is the single abstraction every provider
implements. Its semantics are binding; the full specification is in
[provider-contract.md](../architecture/provider-contract.md).

1. **Identity.** A message is identified by `MessageKey(AccountId, ProviderMessageId)`. `AccountId` is a locally
   generated GUID, never derived from the address. `ProviderMessageId` is built by the provider and is unique within
   the account: IMAP `"{folder}\n{uidvalidity}\n{uid}"`, POP3 UIDL, Graph immutable ID, Gmail message ID (one entry
   per message regardless of labels). The Message-ID header is informational only. Keys are compared ordinally and
   case-sensitively and never cross accounts.
2. **One provider instance per account** (`IMailProviderFactory.Create`), owned by the application's
   `IMailProviderRegistry`. Instances serialize their protocol connections internally, so callers may call members
   concurrently.
3. **Sync is a sequence of steps per scope** (`SyncRequest` → `SyncResult`). `SyncResultKind` semantics:
   - `Incremental`: changes since the cursor; `Removed` lists explicit server-reported removals.
   - `CompleteSnapshot`: `CompleteIdSet` is authoritative for the scope; cached messages outside it may be pruned.
   - `Partial`: a limited or paged listing. **Absence never means deletion**; nothing is pruned.
   - `CursorInvalid`: the cursor is invalid or expired (UIDVALIDITY change, Graph 410/`syncStateNotFound`, Gmail
     history 404). The caller clears the scope's cursor and performs a **controlled full resynchronization**; it never
     treats this as "mailbox empty".
   - Upserts, removals, snapshot pruning and the new cursor are applied in **one transaction**
     (`IMailboxCache.ApplySyncResultAsync`), so a cursor never advances past unapplied changes.
4. **Capabilities** are explicit `ProviderCapabilities` flags, first statically (`GetExpectedCapabilities`) and then
   refined after connecting (`IMailProvider.Capabilities`, `TestConnectionAsync`). The UI hides or disables actions
   whose capability is missing; the application rejects them before contacting the server. Unsupported features are
   never emulated in a way that could mislead the user or lose data. See
   [capabilities.md](../providers/capabilities.md).
5. **Operations** (`MessageOperationRequest`) target exactly one account and report a per-message
   `OperationState`: `Confirmed` only after server confirmation (POP3: after a verified UPDATE state), `Failed` when the
   server state is unchanged, `Ambiguous` when the outcome is unknown, `Rejected` when refused locally (read-only
   account, missing capability, foreign key), `Pending` while not yet known. Destructive operations
   (`IsDestructive()`) with an unknown outcome are **never retried automatically**; the next synchronization resolves
   them. Messages whose remote operation did not succeed are never removed from the view.
6. **Failures** are `MailProviderException` with a sanitized `ProviderErrorCategory`; only `Network` and `Throttled`
   are transient (`IsTransient`), and `RetryAfter` is honoured. Messages never contain secrets or message content.
7. **Metadata first.** Background sync retrieves metadata and selected headers only. Bodies are fetched only for an
   explicit preview/export (`DownloadRawMessageAsync` with a size cap) or an explicitly configured rule.

## Consequences

- Application code (sync coordinator, cache, rules, UI) is provider-agnostic and testable with the mock provider.
- Providers that cannot express a complete ID set (for example a capped initial listing) must return `Partial`; this
  can leave stale cache rows until a later complete snapshot or explicit removal, which is the safe failure mode.
- An IMAP UIDVALIDITY change changes every key of the folder. The coordinator must treat the subsequent resync like an
  initial sync for notification purposes, otherwise every message would be announced as new.
- `SyncRequest` carries no "already known IDs" hint. Providers without server-side change tracking (POP3, IMAP without
  CONDSTORE) keep an in-memory known-ID map per provider instance and re-read headers after a restart, bounded by
  `InitialMessageLimit` (see [provider-contract.md §4](../architecture/provider-contract.md#4-synchronization-contract)).
- `SyncResult.Upserts` carries complete `MessageSummary` objects. Providers whose server sends partial updates (Graph
  delta) must complete the summary before returning it.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| RFC 5322 Message-ID as identity | Not unique (duplicates, forwards, missing headers); forbidden by spec §6. |
| IMAP sequence numbers or POP3 message numbers | Session-scoped and mutable; forbidden by spec §7.3/§7.4. |
| A lowest-common-denominator API without capabilities | Would either hide useful features or emulate unsupported ones (for example "Trash" on POP3). |
| Automatic retry of all failed operations | Can delete or move the wrong message when the first attempt actually succeeded. |

## References

- [Provider contract](../architecture/provider-contract.md)
- [Provider capability matrix](../providers/capabilities.md)
- [IMAP and POP3 providers](../providers/imap-pop3.md), [Microsoft Graph](../providers/microsoft-graph.md), [Gmail](../providers/gmail.md)
- Code: `src/MailMonitor.Core/Providers/*.cs`, `src/MailMonitor.Core/Messages/*.cs`, `src/MailMonitor.Core/Storage/IMailboxCache.cs`
