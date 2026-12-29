# Provider contract

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](dependencies.md).

Status: settled contract (Phase 1), 2026-12-09. Code: `src/MailMonitor.Core/Providers/*.cs`,
`src/MailMonitor.Core/Messages/*.cs`, `src/MailMonitor.Core/Storage/IMailboxCache.cs`. Decision record:
[ADR 0003](../adr/0003-provider-contract-and-message-identity.md). Capability details per provider:
[capabilities.md](../providers/capabilities.md).

Everything in this document is normative for every `IMailProvider` implementation (mock, IMAP, POP3, Graph, Gmail and
future providers). Sections marked *planned* describe how the not-yet-implemented providers map onto the contract;
the protocol research documents ([imap-pop3.md](../providers/imap-pop3.md),
[microsoft-graph.md](../providers/microsoft-graph.md), [gmail.md](../providers/gmail.md)) hold the protocol detail.

## 1. Lifecycle and threading

- `IMailProviderFactory.Supports(MailProtocol)` declares which protocols a factory handles. The application's
  `IMailProviderRegistry` asks the registered factories in order and uses the first that supports the account's
  protocol; no factory → `MailProviderException(Configuration)`.
- `IMailProviderFactory.GetExpectedCapabilities(AccountSettings)` returns the capabilities expected **before**
  connecting (used to build the UI for an account that has not synced yet). It must not perform I/O.
- `IMailProviderFactory.Create(AccountSettings)` creates **one instance per account**. It must not perform I/O either;
  connections are opened lazily on first use.
- The registry hands the instance out as a lease: `IMailProviderRegistry.AcquireProvider(AccountSettings)` returns a
  `MailProviderLease`, and the caller disposes the lease when its call (including awaited work) has finished. The
  registry keeps the instance until the account changes or is removed (`ReleaseAsync`), or until a caller passes
  different connection settings (the caller then gets a new instance built from the settings it passed). The old
  instance is then **retired**: it is no longer handed out, and it is disposed (`IAsyncDisposable.DisposeAsync`) only
  after its last open lease is disposed. A running sync cycle, operation, preview download or capability check
  therefore never has its provider disposed underneath it. A provider instance is bound to the `AccountSettings` it
  was created with; a connection-settings change always produces a new instance.
- **Concurrency:** callers may invoke members concurrently. The provider serializes access to each protocol connection
  internally (one MailKit client = one consumer; see [imap-pop3.md §4](../providers/imap-pop3.md#4-concurrency-model)).
  The application additionally guarantees that at most one synchronization cycle per account runs at a time.
- **Cancellation and timeouts:** every member honours its `CancellationToken` and applies bounded connect/command
  timeouts. Cancellation surfaces as `OperationCanceledException`, never as a provider error.
- Providers obtain OAuth tokens only through `IAccessTokenProvider.GetTokenSilentAsync`; they never start interactive
  sign-in and never read client IDs or refresh tokens. Passwords are read from `ISecretStore` via the account's
  `PasswordReference` and the buffer is cleared after use.
- Every bearer token is checked with the token-audience guard before it is sent
  ([authentication/overview.md §6](../authentication/overview.md#6-token-audience-guard)).

## 2. Members of `IMailProvider`

| Member | Semantics |
| --- | --- |
| `AccountId` | The account this instance serves. Every `MessageKey` the provider returns or accepts must carry this `AccountId`; keys of other accounts are rejected (`Rejected` outcome or `ArgumentException`), never acted on. |
| `Capabilities` | Capabilities known so far. Starts as the factory's expected set and may become more precise after the first connection (for example IMAP `MOVE`/`UIDPLUS` known only after login). May shrink as well as grow. The UI re-reads it after `TestConnectionAsync` and after each sync. |
| `TestConnectionAsync` | Connects, negotiates TLS, authenticates and discovers capabilities **without changing mailbox state** (IMAP folders opened read-only, no POP3 `DELE`/`RETR`, no Graph/Gmail writes). Returns `ConnectionTestResult(Success, Capabilities, ErrorCategory, Detail)`; expected failures (wrong password, TLS failure, policy block) are reported in the result, not thrown. `Detail` is sanitized (no secrets, no raw server dumps). |
| `DisconnectAsync` | Closes open connections. For POP3 it must **not** commit pending deletions: no `QUIT` on an aborted session (a dropped session never enters UPDATE). Idempotent. |
| `GetFoldersAsync` | Lists folders or labels as `MailFolder(Id, DisplayName, Role, Kind, ParentId, UnreadCount, TotalCount)`. `Id` is the provider's stable identifier (IMAP full name, Graph folder ID, Gmail label ID). `Role` maps special-use / well-known folders (Inbox, Trash, Archive, Junk, Sent, Drafts, All). `Kind` is `Label` for Gmail labels. POP3 returns exactly one folder with role `Inbox`. Counts are null when unknown. |
| `SynchronizeAsync` | One synchronization step for one scope (section 4). |
| `GetHeadersAsync` | Complete header block of one message as ordered name/value pairs (duplicates preserved), without the body. IMAP: `BODY.PEEK[HEADER]` (never sets `\Seen`); POP3: `TOP n 0`; Graph: `internetMessageHeaders`; Gmail: `format=metadata`. Values are untrusted input. |
| `DownloadRawMessageAsync` | Streams the raw RFC 5322 message into `destination`; aborts with `MailProviderException(LimitExceeded)` once more than `maxBytes` would be written. Used **only** for explicit preview and `.eml` export, never during background monitoring. Must not change server state (IMAP `BODY.PEEK[]`; POP3 `RETR` only after the caller has accepted the `EXPIRE 0` risk, see [imap-pop3.md §6.1](../providers/imap-pop3.md#61-protocol-facts-rfc-1939--rfc-2449)). |
| `ExecuteAsync` | Executes one `MessageOperationRequest` (section 5). |
| `DisposeAsync` | Releases connections and resources. Same POP3 rule as `DisconnectAsync`. |

Failures of every member except the expected-result paths above are thrown as `MailProviderException` with a sanitized
category ([section 6](#6-errors)).

## 3. Message identity

`MessageKey(AccountId, ProviderMessageId)`:

- `AccountId` is a locally generated GUID (`AccountId.New()`), serialized as 32 lowercase hex digits ("N" format). It
  never derives from the e-mail address, so renaming or re-authenticating keeps cached state, rules and notification
  history.
- `ProviderMessageId` is built by the provider, unique within the account, compared **ordinally and case-sensitively**,
  at most 4096 characters (cache constraint), and stable for as long as the server keeps the message in the same
  identity space. It is **never** the RFC 5322 Message-ID (`MessageSummary.InternetMessageId` is informational only)
  and never an IMAP sequence number or POP3 message number.

| Provider | `ProviderMessageId` format | Stability notes |
| --- | --- | --- |
| IMAP (planned, Phase 2) | `"{folderFullName}\n{uidValidity}\n{uid}"` — folder full name as returned by the server (decoded), UIDVALIDITY and UID as unsigned decimal integers, separated by LF (`\n`, which cannot occur in an IMAP mailbox name). | Changes when the message moves to another folder or when UIDVALIDITY changes. Gmail-over-IMAP deduplication by `X-GM-MSGID` is a provider-internal concern. |
| POP3 (planned, Phase 2) | The UIDL value exactly as sent by the server (RFC 1939: 1–70 printable characters `0x21`–`0x7E`). | Stable per maildrop. Without UIDL support see [capabilities.md](../providers/capabilities.md#3-pop3). |
| Microsoft Graph (planned, Phase 3) | Immutable message ID (requested with `Prefer: IdType="ImmutableId"` on every call). | Stable across folder moves within the mailbox; changes when moved to the archive mailbox or exported/re-imported. |
| Gmail API (planned, Phase 4) | Gmail message `id` (hex string). | Stable; one key per message even when it carries several labels (labels go into `MessageSummary.FolderIds`). |
| Mock | Provider-defined synthetic ID; opaque to callers. | Deterministic for a given seed. |

`MessageSummary.FolderIds` lists every folder/label ID that contains the message (one entry for IMAP/POP3, the parent
folder for Graph, all label IDs for Gmail).

## 4. Synchronization contract

### 4.1 Request

`SyncRequest { FolderId, Cursor, InitialMessageLimit }`:

- `FolderId`: folder/label ID to synchronize; `null` means the provider's inbox. The coordinator calls one scope per
  entry of `AccountSettings.MonitoredFolders` (or the inbox when the list is empty) and uses the folder ID — or
  `"inbox"` (`SyncCoordinator.InboxScopeId`) for the null case — as the cache `scopeId`.
- `Cursor`: the opaque value returned as `NextCursor` by the previous successfully applied step for this scope, or
  `null` for an initial (or recovery) synchronization. A cursor is only ever passed back to the same account, scope and
  provider type.
- `InitialMessageLimit`: maximum number of newest messages to list on an initial sync (coordinator default 500). Older
  messages load on demand later.

### 4.2 Result

`SyncResult { Kind, FolderId, Upserts, Removed, CompleteIdSet, NextCursor, HasMore }`:

| Field | Rule |
| --- | --- |
| `Upserts` | New or changed messages as **complete** `MessageSummary` objects. The cache replaces the server-side metadata of an existing row and keeps its `LocalMessageState`. A provider whose server delivers partial updates (Graph delta) must complete the summary before returning it. Unknown values are `null`, never a misleading default (`IsRead = null` on POP3, `SizeBytes = null` when unknown). |
| `Removed` | Keys the server **explicitly** reported as removed from the scope (Graph `@removed`, Gmail `messagesDeleted` or a monitored label removed, QRESYNC `VANISHED`, IMAP expunge notifications). |
| `CompleteIdSet` | Only for `CompleteSnapshot`: every `ProviderMessageId` currently in the scope. |
| `NextCursor` | The cursor to persist **together with** these changes. `null` means "no cursor". (POP3 returns an acknowledgement cursor, see 4.5.) |
| `HasMore` | More pages are pending; the coordinator repeats the request with `NextCursor` in the same cycle (bounded number of pages per cycle; the persisted cursor continues in the next cycle). `HasMore = true` requires a non-null `NextCursor` that differs from the request's cursor. |

The cache applies upserts, explicit removals, snapshot pruning and the cursor in **one transaction**
(`IMailboxCache.ApplySyncResultAsync`) and reports `SyncApplyResult(NewlyDiscovered, Updated, Removed)`. A cursor is
therefore never advanced past changes that were not applied, and replaying a step is idempotent.

### 4.3 `SyncResultKind`

| Kind | Meaning | Cache effect |
| --- | --- | --- |
| `Incremental` | Changes since `Cursor`. | Upsert, remove `Removed`, store `NextCursor`. |
| `CompleteSnapshot` | `CompleteIdSet` is authoritative for the scope. | Upsert, remove `Removed`, mark cached messages of the scope that are not in `CompleteIdSet` as removed, store `NextCursor`. |
| `Partial` | A limited or paged listing (initial-sync cap, intermediate page, capped history). | Upsert and remove `Removed` only. **Absence from the listing never means deletion** (spec §9). Store `NextCursor`. |
| `CursorInvalid` | The cursor is invalid or expired: IMAP UIDVALIDITY changed or cursor unparsable; Graph `410 Gone` / `syncStateNotFound`; Gmail `history.list` 404. | Only clears the scope's cursor. The coordinator then performs a **controlled full resynchronization** (request with `Cursor = null`) in the same cycle; a second `CursorInvalid` in a row is a protocol error. Cached messages stay visible until the resync's snapshot or explicit removals decide. |

A provider may only return `CompleteSnapshot` if it observed the complete ID set of the scope itself, in this process,
for this round. If a multi-page round was resumed after a restart, the final page is `Partial`.

### 4.4 Initial sync and notifications

- Initial-ness is tracked **per scope** and persisted: the coordinator wraps the provider cursor it stores with an
  "initial listing completed" marker (`ScopeCursor`, internal to the Application layer; providers still see only their
  own cursor). A scope is in its initial listing until a round finished with `HasMore = false`, so the marker survives
  multi-page listings, listings spread over several cycles, failed or cancelled cycles, and folders added to
  `MonitoredFolders` later. Providers without cursors (`NextCursor = null`) are initial only once.
- `SyncCompletedEventArgs.DiscoveredByInitialSync` lists the newly discovered messages that came from an initial
  listing; `WasInitialSync` is true when any scope was in its initial listing during the cycle. Notifications suppress
  only `DiscoveredByInitialSync` unless `GeneralSettings.NotifyOnInitialSync` is set (after a change of server or user
  name, `IsListingAfterReset`, always); other new messages of the same
  cycle are announced. `SyncCompleted` is also raised for a failed or cancelled cycle when messages were already
  committed, so they are not lost for notification.
- **Resynchronizations:** a full resync after `CursorInvalid` may re-key messages (an IMAP UIDVALIDITY change changes
  every key of the folder). Such messages must not be announced as new mail. The coordinator therefore treats the
  resync as a **new initial listing**: the cache clears the cursor together with the "initial listing completed"
  marker, and the scope stays initial until the resync round finishes with `HasMore = false`, even across pages,
  cycles and failures. Trade-off: a message that arrives exactly during the reset follows `NotifyOnInitialSync` and is
  usually not announced; this is preferred over announcing the whole folder again (spec 8.4). For Graph and Gmail the
  keys do not change on a cursor reset, so already cached messages are not "newly discovered" at all.
  Tests: `InvalidCursor_TriggersExactlyOneControlledFullResync`, `InvalidCursor_ResyncInterruptedAfterFirstPage_StaysInitialInTheNextCycle`.

### 4.4a Push notifications (`IPushNotifyingMailProvider`)

A provider whose server can push changes (IMAP IDLE) may additionally implement `IPushNotifyingMailProvider` and declare
`PushNotifications`; callers must check both. `WaitForChangesAsync(folderId, maxWait, ct)` returns `true` when the server
reported a change, `false` when `maxWait` elapsed or push is not usable (returning immediately), and throws
`MailProviderException` when the push connection fails. It uses its own connection and never blocks sync or operations.
Push only triggers a normal synchronization cycle; it never replaces `SynchronizeAsync`.

The `SyncCoordinator` uses it while waiting for the next scheduled cycle, only when the account has no consecutive
failures (backoff is unchanged). It races the push wait (bounded by the time until the next poll, watching the first
monitored folder or the inbox) against the timer and the worker's wake signal (pause, settings change, manual refresh).
After a push it waits until at least 5 s (`PushCoalesceInterval`) have passed since the last attempt, then runs a cycle.
Push failures are logged and the timer continues; they are not sync errors. Tests: `SyncCoordinatorTests.BackgroundLoop_*Push*`.

### 4.5 Providers without server-side change tracking

`SyncRequest` carries no list of already-cached IDs. POP3 and IMAP servers without CONDSTORE cannot report changes
since a cursor, so these providers:

- keep an in-memory map of known IDs (and IMAP flags) per provider instance, used to fetch headers only for new messages
  and to detect flag changes within one process lifetime;
- after an application restart (empty map), re-read headers of at most `InitialMessageLimit` newest messages;
- report `CompleteSnapshot` when the full ID list was obtained (POP3 `UIDL`, IMAP `UID SEARCH ALL`) — the snapshot
  covers all IDs even if headers were fetched only for some — and `Partial` otherwise;
- update the in-memory map only after the whole listing succeeded, and treat it as an unconfirmed cursor: POP3 issues
  an acknowledgement cursor (`"pop3-ack:{instance}:{generation}"`, opaque to the coordinator) with every result and
  re-offers new messages as `Upserts` until a request carries that cursor back, which the coordinator does only after
  the cache committed the result. A listing whose application failed therefore loses no message;
- **accepted risk (IMAP without CONDSTORE):** the flag window is updated when the snapshot is returned. If the cache
  then fails to commit, a flag change seen in that round is not re-reported until the next restart, because the IMAP
  cursor does not change between rounds and cannot confirm the commit. New and removed messages are unaffected (the
  next snapshot carries them again); only read/flag state can stay stale.

### 4.6 Per-provider mapping (planned providers)

| Provider | Cursor format | Initial / recovery | Steady state |
| --- | --- | --- | --- |
| IMAP | `"{uidValidity}:{highestModSeq}:{uidNext}"` (decimal; `highestModSeq` = 0 without CONDSTORE). Unparsable → `CursorInvalid`. | `UID SEARCH ALL` + headers of newest `InitialMessageLimit` → `CompleteSnapshot`. | UIDVALIDITY differs → `CursorInvalid`. QRESYNC: `Incremental` (VANISHED → `Removed`, changed flags → `Upserts`, new UIDs ≥ `uidNext`). CONDSTORE without QRESYNC: `CompleteSnapshot` (`UID SEARCH ALL` for expunges, `CHANGEDSINCE` for flags). Neither: `CompleteSnapshot` with flag refresh per 4.5. Folders are always opened read-only (EXAMINE) for sync. |
| POP3 | Acknowledgement cursor `"pop3-ack:{instance}:{generation}"` (opaque; a cursor from another instance or generation simply means "not acknowledged"; never `CursorInvalid`). | `UIDL` + `LIST` + `TOP n 0` for new UIDLs → `CompleteSnapshot`; unparsable headers → summary without headers. | Same every poll; effective interval ≥ `LOGIN-DELAY` and preset minimum. Never `RETR` during sync. |
| Microsoft Graph | Delta URL: `@odata.nextLink` while `HasMore`, `@odata.deltaLink` when the round is complete. Used verbatim, never modified. | First page `Partial` with `HasMore`; final page `CompleteSnapshot` only if the provider saw every page of the round (4.3), otherwise `Partial`. | `Incremental` (`@removed` → `Removed`; partial updates completed by a follow-up GET). `410`/`syncStateNotFound` → `CursorInvalid`. |
| Gmail API | Decimal `historyId` (unsigned 64-bit). | `users.getProfile` → H0 before listing; `messages.list` for the label up to the cap → `CompleteSnapshot` if not capped, else `Partial`; `NextCursor = H0`. | `history.list` pages: `Incremental` (`messagesDeleted` and monitored-label removal → `Removed`); `NextCursor` = response `historyId` after the last page. 404 → `CursorInvalid`. |
| Mock | Provider-defined. | Deterministic synthetic data. | Must be able to emit every `SyncResultKind` so the application paths can be tested. |

## 5. Operation contract

`MessageOperationRequest { OperationId, AccountId, Kind, Messages, TargetFolderId }`:

- Exactly one account. The application validates before the provider is called that every key belongs to
  `AccountId`, that the account's `AccessMode` is `Manage` (every `MessageOperationKind` is a write operation), that
  the provider declares `Kind.RequiredCapability()`, and that `TargetFolderId` is set for `MoveToFolder`. Failing
  checks yield `Rejected` outcomes without contacting the server. Providers repeat the read-only and capability checks
  defensively.
- `OperationId` is a client-generated GUID used for logging and idempotency tracking.
- `IsDestructive()`: `MoveToTrash`, `Archive`, `ReportSpam`, `MoveToFolder`, `DeletePermanently`.
  `IsIrreversible()`: `DeletePermanently` only. Irreversible operations require an explicit confirmation that names the
  consequence; rules can never trigger them (`RuleActionKind` has no permanent delete).

`MessageOperationResult(OperationId, Outcomes)` contains one `MessageOperationOutcome(Key, State, ErrorCode, Detail)`
per requested key:

| `OperationState` | When the provider reports it |
| --- | --- |
| `Confirmed` | The server confirmed the change for this message (IMAP tagged OK and, with UIDPLUS/MOVE, the UID listed as affected; Graph 2xx; Gmail 2xx; POP3 only after `QUIT` and a verifying reconnect showed the UIDL gone). |
| `Failed` | The server rejected it or it was never sent; server state is unchanged (IMAP NO/BAD for that UID, Graph/Gmail 4xx, POP3 session dropped **before** `QUIT` — RFC 1939 guarantees nothing was deleted). |
| `Ambiguous` | The outcome is unknown: connection lost after the command was sent, timeout after send, POP3 `QUIT` sent but not confirmed and verification impossible, batch response lost. |
| `Pending` | Sent, confirmation deferred (for example POP3 verification delayed by `LOGIN-DELAY`). |
| `Rejected` | Refused locally before contacting the server. |

Rules:

1. Report truthfully per message; never report `Confirmed` for a whole batch when only some items were confirmed.
2. **No blind retries of destructive operations.** A destructive operation with an unknown outcome (`Ambiguous`,
   `Pending`) is never retried automatically by the provider, the HTTP resilience pipeline or the application. The next
   synchronization resolves it (message gone → confirmed effect; still present → the user may retry explicitly).
   Idempotent non-destructive operations (mark read/unread, flag/unflag) may be retried within the transient-retry
   budget.
3. Messages whose operation is not `Confirmed` stay visible; the cache records the state
   (`IMailboxCache.RecordOperationStateAsync`) and the UI shows pending/failed/ambiguous distinctly.
4. IMAP: never issue a plain `EXPUNGE` implicitly and never use MailKit's subset-expunge emulation without UIDPLUS
   ([imap-pop3.md §5.6](../providers/imap-pop3.md#56-deletion-decision-table-spec-73-never-expunge-unrelated-messages)).
   Re-check UIDVALIDITY before every write; a mismatch fails the operation (`Failed`, "folder changed on server").
5. POP3: map UIDLs to message numbers in a fresh session, one `DELE` per message, never `DeleteMessages(...)`
   batches; verify after `QUIT` ([imap-pop3.md §6.4](../providers/imap-pop3.md#64-deletion-algorithm-spec-74)).
6. Graph "delete" = move to `deleteditems`; Gmail "delete" = `messages.trash`. Permanent deletion is never the default.

## 6. Errors

`MailProviderException(Category, Message, InnerException, RetryAfter)`:

| Category | Typical causes | Coordinator behaviour |
| --- | --- | --- |
| `Network` | DNS, connect, reset, timeout | Backoff with jitter (transient) |
| `Throttled` | IMAP `[UNAVAILABLE]`, HTTP 429/503, Gmail rate limits | Backoff; `RetryAfter` honoured (transient) |
| `TlsFailure` | Certificate/hostname validation, STARTTLS not offered | No silent retry; user action |
| `AuthenticationFailed` | Wrong password, revoked/expired token | `InteractionRequired`; user action |
| `PolicyBlocked` | Conditional Access, protocol disabled, consent missing | `BlockedByPolicy`; user/admin action |
| `Protocol` | Unexpected server response | Backoff |
| `NotFound` | Folder or message gone | Rediscovery / local removal |
| `NotSupported` | Operation not supported by the server | No retry |
| `LimitExceeded` | Size/time/depth limit | No retry |
| `CredentialStoreUnavailable` | Secret store unavailable or locked | `CredentialStoreUnavailable`; user action |
| `Configuration` | Missing OAuth registration, token audience violation, no factory | User action |
| `Unknown` | Anything else | Backoff |

Messages must be safe to log and display: no passwords, tokens, authorization headers, SASL payloads or message
content. Server response text is included only after sanitization and truncation.

`Throttled` delays are taken from `RetryAfter` when it is longer than the computed backoff, clamped to 6 hours
(`SyncCoordinator.MaxServerRetryDelay`). The persisted next attempt and failure count survive restarts, so a throttled
or failed account is not retried early after a restart. `AccountRuntimeStatus.LastError` is stored as
`"<Category>: <sanitized detail>"`; the UI parses it with `SyncCoordinator.TryParseLastError` and shows a localized
text per category.

For destructive operations the application records `Failed` only for categories that mean the server did not act
(`TlsFailure`, `AuthenticationFailed`, `PolicyBlocked`, `Throttled`, `NotFound`, `NotSupported`, `LimitExceeded`,
`CredentialStoreUnavailable`, `Configuration`). `Network`, `Protocol`, `Unknown` and unexpected exceptions are recorded
as `Ambiguous`, because the command may already have reached the server.

Account validation and cleanup failures are reported to the UI as codes, not text:
`AccountValidationException.Codes` (`AccountValidationError`) and `AccountCleanupException.Steps`
(`AccountCleanupStep`). The English `Errors`/`FailedSteps` texts are for logs only; the Desktop maps the codes to
localized resources (`AccountValidation_<code>`, `CleanupStep_<step>`).

## 7. Capability discovery and UI behaviour

- Before the first connection the UI uses `GetExpectedCapabilities`; afterwards `IMailProvider.Capabilities`.
- An action is offered only if the provider declares its capability **and** the account is in `Manage` mode. Missing
  capabilities hide or disable the action with an explanatory tooltip; they are never emulated.
- `ServerReadState` absent → read state is shown as "unknown" (not "unread"); `ExactSize` absent → sizes are shown as
  approximate; `MoveToTrash` absent but `PermanentDelete` present (POP3) → the delete command reads "Delete permanently
  from server (cannot be undone)" and always confirms.
- The full matrix is in [capabilities.md](../providers/capabilities.md).

## 8. Testing expectations for new providers

Each provider must have tests (xunit.v3, NSubstitute, `FakeTimeProvider`; scripted transcripts or recorded HTTP
responses — [ADR 0010](../adr/0010-testing-strategy.md)) covering at least:

1. Identity: keys are stable across reconnects; two accounts on the same server never share keys; sequence numbers are
   never persisted.
2. Every `SyncResultKind` the provider can return, including `CursorInvalid` (UIDVALIDITY change, 410, history 404),
   multi-page rounds with `HasMore`, and capped initial syncs returning `Partial`.
3. `Partial` results never cause removals; `CompleteSnapshot` only when the full ID set was seen.
4. Write operations: confirmed, rejected by server, connection drop before send (`Failed`), after send (`Ambiguous`);
   no automatic retry of destructive operations; read-only account rejected without network traffic.
5. Capability downgrade: servers lacking optional extensions (IMAP without MOVE/UIDPLUS/CONDSTORE/IDLE, POP3 without
   TOP/UIDL) produce the documented reduced capability set and never an unsafe fallback.
6. TLS: invalid certificate, hostname mismatch and stripped STARTTLS fail with `TlsFailure`; no credentials before TLS.
7. Authentication: expired/revoked token, wrong password, policy block map to the right categories; token audience
   violations send nothing.
8. Throttling: `Retry-After` propagated; cancellation honoured mid-operation.
9. Redaction: no secret or message body appears in exception messages or logs (canary test).
10. Untrusted input: malformed headers, oversized responses and hostile folder names are handled without crashes.
