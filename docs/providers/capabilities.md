# Provider capability matrix

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: settled flag semantics (Phase 1); per-provider rows describe the planned providers (IMAP/POP3 Phase 2, Graph
Phase 3, Gmail API Phase 4) and are derived from the protocol research. Date: 2026-12-09.
Contract: `ProviderCapabilities` in `src/MailMonitor.Core/Providers/ProviderCapabilities.cs`,
`MessageOperationKind.RequiredCapability()` in `src/MailMonitor.Core/Providers/MessageOperations.cs`.
Normative behaviour: [provider-contract.md §7](../architecture/provider-contract.md#7-capability-discovery-and-ui-behaviour),
[ADR 0003](../adr/0003-provider-contract-and-message-identity.md). Protocol detail:
[imap-pop3.md](imap-pop3.md), [microsoft-graph.md](microsoft-graph.md), [gmail.md](gmail.md).

Principles (spec §6):

- Capabilities are **declared, never emulated**. An action is offered only if the provider declares the capability
  **and** the account is in `AccessMode.Manage`; otherwise it is hidden or disabled with an explanatory tooltip.
  `MessageOperationService` rejects a request whose `Kind.RequiredCapability()` is missing (`CapabilityMissing`)
  without contacting the server.
- `IMailProviderFactory.GetExpectedCapabilities(account)` gives the pre-connection estimate (no I/O);
  `IMailProvider.Capabilities` is authoritative after `TestConnectionAsync` or a sync and **may shrink or grow**
  (for example IMAP `MOVE`/`UIDPLUS` are known only after login).
- Capabilities that need a folder role (Trash, Archive, Junk) are declared only when that folder is known — from
  special-use attributes, well-known names, or an explicit user selection stored per account.
- The access mode is orthogonal: read-only accounts never offer write actions, whatever the provider declares.

## 1. Flag reference and UI mapping

| Flag | Meaning | UI / application behaviour when present | When absent |
| --- | --- | --- | --- |
| `Folders` | Several folders exist and can be listed. | Folder tree; folder picker for monitored folders, `MoveToFolder` targets and rule actions. | Single implicit Inbox (POP3); folder UI hidden. |
| `Labels` | Containers are labels; one message can carry several. | Label chips; one list row per message (no duplicates per label). | Folder semantics. |
| `ServerReadState` | Server stores read/unread. | Read state column and bold unread rows. | `MessageSummary.IsRead == null`: state shown as **unknown**, never as "unread". Rule conditions on read state evaluate as unknown. |
| `MarkReadUnread` | Read state can be changed. | "Mark as read/unread"; rule action `MarkRead`. | Commands hidden; a rule action that needs it is rejected (`CapabilityMissing`) for that account instead of being emulated. |
| `FlagUnflag` | Flag/star can be changed. | "Flag/Unflag"; rule action `Flag`. | Hidden. |
| `MoveToTrash` | Recoverable deletion into Trash / Deleted Items. | Default **Delete** command (Del key); rule action `MoveToTrash`. | Delete is not offered as a recoverable action. |
| `RestoreFromTrash` | Move back from Trash. | "Restore" / undo of a delete. | No undo; the delete confirmation says so. |
| `Archive` | Move to the archive container. | "Archive". | Hidden. |
| `ReportSpam` | Report as spam / move to Junk. | "Report spam"; rule action `ReportSpam`. | Hidden. |
| `MoveToFolder` | Move to an arbitrary folder. | "Move to…"; rule action `MoveToFolder`. | Hidden. |
| `PermanentDelete` | Irreversible deletion. | "Delete permanently" (Shift+Del) — **off by default per account**, always confirmed with irreversible wording, never reachable from rules. If `MoveToTrash` is absent (POP3), the delete command reads "Delete permanently from server (cannot be undone)". | Not offered. |
| `HeadersOnlyRetrieval` | Headers/metadata without the full message. | List populated without downloading bodies; "View headers" is cheap. | Only size/UIDL visible unless the user enables a size-limited full download; the UI states the limitation. |
| `IncrementalSync` | Server supplies changes since a cursor. | Cheaper polls; diagnostics shows "incremental". | Every poll diffs a complete snapshot. |
| `PushNotifications` | Server pushes changes to an open connection. | "Real-time" indicator; polling interval acts as a safety net. | Polling only. |
| `RawMime` | Full RFC 5322 source on demand. | "Save as .eml", raw view, safe preview (explicit user action only). | Hidden. |
| `ExactSize` | Exact size in bytes. | Size column exact. | `MessageSummary.SizeIsApproximate`: size shown with "~". |
| `ReportsDeletions` | Server reports removals explicitly. | Removals applied from `Removed` lists. | Removals inferred only from `CompleteSnapshot` diffs; `Partial` results never remove anything. |

## 2. IMAP

Base set for every authenticated IMAP4rev1 server (MailKit): `Folders`, `ServerReadState`, `MarkReadUnread`,
`FlagUnflag`, `HeadersOnlyRetrieval` (`BODY.PEEK[HEADER]`), `RawMime` (`BODY.PEEK[]`), `ExactSize` (`RFC822.SIZE`).
Capabilities are re-read after authentication; the deletion and move decisions use the post-authentication set
([imap-pop3.md §5.1](imap-pop3.md#51-capability-mapping), [§5.6](imap-pop3.md#56-deletion-decision-table-spec-73-never-expunge-unrelated-messages)).

| Server extensions | Added flags | Notes |
| --- | --- | --- |
| `MOVE` (RFC 6851) | `MoveToTrash`¹, `RestoreFromTrash`¹, `Archive`², `ReportSpam`³, `MoveToFolder` | Atomic `UID MOVE`. Restore moves back to the original folder recorded when the message was trashed (the UID changes on every move). |
| `UIDPLUS` (RFC 4315), no `MOVE` | same as `MOVE` | `UID COPY` → verify `COPYUID` → `UID STORE +FLAGS.SILENT (\Deleted)` → `UID EXPUNGE` of exactly those UIDs. A failure between steps leaves the message in the source with `\Deleted` and a copy in Trash; the outcome is reported as `Failed` or `Ambiguous`, never `Confirmed`. |
| `UIDPLUS` (or IMAP4rev2 in effect) | `PermanentDelete` (opt-in) | `STORE \Deleted` + `UID EXPUNGE` of exactly the selected UIDs. Gmail: only with `MOVE` and a Trash, and through the Trash ([gmail.md §5.2](gmail.md#52-gmail-imap-deletion-semantics)). |
| neither `MOVE` nor `UIDPLUS` | — | **No move, trash, archive, spam or permanent delete.** Plain `EXPUNGE` would purge messages that other clients marked `\Deleted`, and MailKit's subset-expunge emulation is racy. The research's "copy to Trash + mark `\Deleted`, no expunge" fallback has no `MessageOperationKind` in the Phase 1 contract and is therefore not offered; adding it requires an explicitly named operation and a contract change (Phase 2 decision). |
| `CONDSTORE` (RFC 7162) | `IncrementalSync` | Flag changes via `CHANGEDSINCE`; expunges still found by UID diff, so sync results are `CompleteSnapshot`. |
| `QRESYNC` (RFC 7162) | `IncrementalSync`, `ReportsDeletions` | `VANISHED` responses → `Removed`; results are `Incremental`. |
| `IDLE` (RFC 2177) | `PushNotifications` | One watched folder per account; other folders polled with `STATUS`. Without IDLE: polling (`NOOP` / `STATUS`). |
| `SPECIAL-USE` (RFC 6154) | — (enables ¹²³ automatically) | Without it, Trash/Archive/Junk come from a localized name heuristic that the user must confirm. |
| `OBJECTID` (RFC 8474) | — | Secondary identity hint only; the key stays `"{folder}\n{uidvalidity}\n{uid}"`. |

¹ requires a known Trash folder. ² requires a known Archive folder. ³ "Report spam" over IMAP is a move to the Junk
folder only (no provider-side spam report); requires a known Junk folder.

IMAP4rev2 note: MailKit adds implied capabilities (including `UIDPLUS` and `MOVE`) for servers that advertise only
`IMAP4rev2`. v1 does not enable IMAP4rev2, and a server that answers `UID MOVE`/`UID EXPUNGE` with `BAD` must lead to
the "neither" row, never to plain `EXPUNGE` ([imap-pop3.md §5.1](imap-pop3.md#51-capability-mapping)).

### 2.1 Observed servers (pre-authentication probes, 2026-12-09)

| Server | Advertised | Resulting expectation (confirm after login) |
| --- | --- | --- |
| Outlook / Microsoft 365 (`outlook.office365.com:993`) | `IMAP4rev1 AUTH=XOAUTH2 UIDPLUS MOVE IDLE NAMESPACE …`; no `SPECIAL-USE`, `CONDSTORE`, `QRESYNC` | Base + MOVE row + `PushNotifications`; Deleted Items / Junk mapped by localized name with user confirmation; no `IncrementalSync`. |
| Gmail (`imap.gmail.com:993`) | `IMAP4rev1 IDLE XLIST X-GM-EXT-1 …` pre-auth; `MOVE`/`UIDPLUS`/`SPECIAL-USE` appear after login | Base + MOVE row + `PushNotifications`; `PermanentDelete` through the Trash. Labels appear as folders, so the same message has different UIDs per folder; deduplication by `X-GM-MSGID` is provider-internal and `Labels` is not declared. Delete = move to `\Trash`, never `EXPUNGE` in INBOX ([gmail.md §5.2](gmail.md#52-gmail-imap-deletion-semantics)). |

## 3. POP3

POP3 has one folder (role `Inbox`), no server read state, no flags, no Trash and no restore (spec §7.4). It never
declares `Folders`, `Labels`, `ServerReadState`, `MarkReadUnread`, `FlagUnflag`, `MoveToTrash`, `RestoreFromTrash`,
`Archive`, `ReportSpam`, `MoveToFolder`, `IncrementalSync`, `PushNotifications` or `ReportsDeletions`. Removed
messages are detected by UIDL disappearing from a `CompleteSnapshot`.

| Server support | Flags | Notes |
| --- | --- | --- |
| Always | `ExactSize` (`LIST`), `RawMime` (`RETR`, explicit user action only) | With `EXPIRE 0` the Phase 2 provider withdraws `RawMime` and refuses `RETR` (`NotSupported`); a later opt-in may allow it once the user accepts that the server may then delete the message ([imap-pop3.md §6.1](imap-pop3.md#61-protocol-facts-rfc-1939--rfc-2449)). |
| `UIDL` | `PermanentDelete` | `DELE` + `QUIT`, UIDL → message number mapped in a fresh session, verified by reconnecting. `Confirmed` only after verification; `Ambiguous` if `QUIT` was sent but not confirmed ([provider-contract.md §5](../architecture/provider-contract.md#5-operation-contract)). Always irreversible wording and confirmation. |
| `TOP` (advertised in `CAPA`, or a successful `TOP 1 0` probe when there is no `CAPA`) | `HeadersOnlyRetrieval` | Headers via `TOP n 0`. |
| no `TOP` | — | List shows size and UIDL only; an optional per-account full download below a configurable size limit fills headers (refused with `EXPIRE 0`). The UI states "server cannot send headers separately". |
| no `UIDL` | no `PermanentDelete` | Without UIDL there is no persistent message identity (message numbers are session-only, RFC 1939). Deletion is never offered. Phase 2 decision: listing still works; messages are keyed by `"hdr:"` + SHA-256 of the header block (duplicates get a `#n` suffix), header/raw retrieval by key is refused and a warning is logged. It never falls back to the RFC 5322 Message-ID alone (spec §6). See [imap-pop3.md §10](imap-pop3.md#10-implementation-status-phase-2). |
| `LOGIN-DELAY n` | — | Minimum poll interval `n` seconds (Gmail POP advertises 300). |

Provider notes:

- **Gmail POP** (legacy app password or advanced OAuth): the effect of `DELE` is governed by the user's Gmail
  "When messages are accessed with POP" setting (keep, mark read, archive, trash), not by the client, and the server
  advertises `EXPIRE 0`. The Gmail POP preset therefore declares **no delete capability** in v1 and recommends the
  Gmail API ([gmail.md §5.3](gmail.md#53-gmail-pop-specifics)).
- **Outlook POP** (`outlook.office365.com:995`, OAuth only): `TOP` and `UIDL` advertised. Whether `DELE` hard-deletes
  or moves to Deleted Items is unverified, so it is treated as `PermanentDelete` with irreversible wording; Graph or
  IMAP is recommended for recoverable deletion ([microsoft-graph.md §9](microsoft-graph.md#9-alternative-outlook-imap--pop3-with-oauth-xoauth2)).

## 4. Microsoft Graph

Declared: `Folders`, `ServerReadState`, `MarkReadUnread`, `FlagUnflag`, `MoveToTrash` (move to `deleteditems`),
`RestoreFromTrash` (move back to the recorded original folder), `Archive` (well-known `archive` folder; only when it
exists for the mailbox), `ReportSpam` (`reportMessage`, global cloud only; otherwise move to `junkemail`),
`MoveToFolder`, `PermanentDelete` (`permanentDelete`, opt-in per account, global cloud only), `HeadersOnlyRetrieval`
(`$select` / `internetMessageHeaders`), `IncrementalSync` (message delta per folder), `ReportsDeletions` (`@removed`),
`RawMime` (`/$value`).

Not declared: `Labels`, `PushNotifications` (webhooks need a public endpoint, which the no-backend rule excludes),
`ExactSize` (Graph has no RFC 822 size; sizes are approximate).

Sources: [microsoft-graph.md §5](microsoft-graph.md#5-operations-matrix-graph-v10-delegated). With `Mail.Read`
(read-only) every write is refused locally before any HTTP call.

## 5. Gmail API

Declared: `Folders` and `Labels` (labels returned by `GetFoldersAsync` with `FolderKind.Label`),
`ServerReadState` (`UNREAD` label), `MarkReadUnread`, `FlagUnflag` (`STARRED`), `MoveToTrash` (`messages.trash`),
`RestoreFromTrash` (`messages.untrash`), `Archive` (remove `INBOX`), `ReportSpam` (add `SPAM`, remove `INBOX`),
`HeadersOnlyRetrieval` (`format=metadata`), `IncrementalSync` (History API), `ReportsDeletions`
(`messagesDeleted`, monitored-label removal), `RawMime` (`format=raw`).

Not declared:

- `PermanentDelete` — `messages.delete` needs `https://mail.google.com/`, which standard mode never requests.
- `MoveToFolder` — labels are not folders; "move" would be a combination of label additions and removals whose result
  depends on the view. Label application is not part of the v1 operation set.
- `PushNotifications` — Gmail `watch` requires Google Cloud Pub/Sub, i.e. a backend.
- `ExactSize` — `sizeEstimate` is an estimate.

Sources: [gmail.md §2.1](gmail.md#21-operations-matrix), [§4](gmail.md#4-labels-model).

## 6. Mock provider

`MailMonitor.Providers.Mock` generates deterministic synthetic data without network access
(`src/MailMonitor.Providers.Mock/MockMailProvider.cs`). It declares a fixed set
(`MockMailProvider.SupportedCapabilities`, also returned by `MockMailProviderFactory.GetExpectedCapabilities` for
`MailProtocol.Mock`):

`Folders`, `ServerReadState`, `MarkReadUnread`, `FlagUnflag`, `MoveToTrash`, `RestoreFromTrash`, `Archive`,
`ReportSpam`, `MoveToFolder`, `HeadersOnlyRetrieval`, `IncrementalSync`, `RawMime`, `ExactSize`, `ReportsDeletions`.

Not declared: `Labels`, `PermanentDelete`, `PushNotifications`. Behaviour variants are selected by
`AccountSettings.PresetId` (`MockPresets`: `mock`, `mock-flaky`, `mock-auth-error`, `mock-large`), not by capability
sets. Reduced capability sets (POP3-like, IMAP without `MOVE`/`UIDPLUS`) are therefore tested with NSubstitute fakes of
`IMailProvider` rather than with the mock provider. The mock uses `AuthenticationKind.None` and never touches the token
provider or secret store.

## 7. Summary matrix

✓ declared, – not declared, (c) conditional on a known folder role or per-account opt-in.

| Flag | IMAP base | IMAP + MOVE or UIDPLUS | IMAP + CONDSTORE / QRESYNC / IDLE | POP3 + UIDL + TOP | POP3 without TOP / UIDL | Graph | Gmail API | Mock |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `Folders` | ✓ | ✓ | ✓ | – | – | ✓ | ✓ | ✓ |
| `Labels` | – | – | – | – | – | – | ✓ | – |
| `ServerReadState` | ✓ | ✓ | ✓ | – | – | ✓ | ✓ | ✓ |
| `MarkReadUnread` | ✓ | ✓ | ✓ | – | – | ✓ | ✓ | ✓ |
| `FlagUnflag` | ✓ | ✓ | ✓ | – | – | ✓ | ✓ | ✓ |
| `MoveToTrash` | – | (c) | as base/MOVE | – | – | ✓ | ✓ | ✓ |
| `RestoreFromTrash` | – | (c) | as base/MOVE | – | – | ✓ | ✓ | ✓ |
| `Archive` | – | (c) | as base/MOVE | – | – | (c) | ✓ | ✓ |
| `ReportSpam` | – | (c) move to Junk | as base/MOVE | – | – | ✓ | ✓ | ✓ |
| `MoveToFolder` | – | ✓ | as base/MOVE | – | – | ✓ | – | ✓ |
| `PermanentDelete` | – | (c) UIDPLUS only; Gmail also MOVE and Trash | as base/MOVE | (c) | – without UIDL | (c) | – | – |
| `HeadersOnlyRetrieval` | ✓ | ✓ | ✓ | ✓ | – without TOP | ✓ | ✓ | ✓ |
| `IncrementalSync` | – | – | ✓ CONDSTORE or QRESYNC | – | – | ✓ | ✓ | ✓ |
| `PushNotifications` | – | – | ✓ IDLE | – | – | – | – | – |
| `RawMime` | ✓ | ✓ | ✓ | ✓ (EXPIRE 0 warning) | ✓ (EXPIRE 0 warning) | ✓ | ✓ | ✓ |
| `ExactSize` | ✓ | ✓ | ✓ | ✓ | ✓ | – | – | ✓ |
| `ReportsDeletions` | – | – | ✓ QRESYNC only | – | – | ✓ | ✓ | ✓ |
