# Microsoft provider: Graph v1.0 mail (preferred) and Outlook IMAP/POP + OAuth (alternative)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: research baseline, verified 2026-12-09 against learn.microsoft.com (links inline). **UNVERIFIED** marks items to confirm in a spike. Authentication, scopes and token handling: see `docs/authentication/microsoft.md`.

Applies to personal Microsoft accounts (Outlook.com/Hotmail/Live) and Microsoft 365 / Exchange Online work/school accounts. Every Graph API listed below documents "Delegated (personal Microsoft account)" support unless noted.

Base URL: `https://graph.microsoft.com/v1.0`. All calls use `/me/...` (delegated). Beta endpoints are not used.

---

## 1. Required headers (every Graph mail request)

| Header | Value | Why |
| --- | --- | --- |
| `Authorization` | `Bearer {graph access token}` | Token whose audience is Microsoft Graph only (never an outlook.office.com token). |
| `Prefer` | `IdType="ImmutableId"` | Stable message/attachment IDs across folder moves. "This header only applies to the request it is included with" - send on **every** request (https://learn.microsoft.com/en-us/graph/outlook-immutable-id). |
| `Prefer` (delta only) | `odata.maxpagesize={n}` | Page size for delta (https://learn.microsoft.com/en-us/graph/api/message-delta?view=graph-rest-1.0#request-headers). Combine with IdType as one header `Prefer: IdType="ImmutableId", odata.maxpagesize=50` (RFC 7240 allows comma-separated preferences; **UNVERIFIED** that Graph honours both in one header - spike; fallback: two `Prefer` header lines). |
| `client-request-id` | new GUID per request | Correlation in logs/support. |
| `Content-Type` | `application/json` | For POST/PATCH. |

---

## 2. Identifiers

| ID | Properties | Design rule |
| --- | --- | --- |
| Message `id` (immutable) | Case-sensitive. Does not change when moved between folders of the same mailbox. Changes if moved to the **archive mailbox** (In-Place Archive) or exported/re-imported (https://learn.microsoft.com/en-us/graph/outlook-immutable-id#lifetime-of-immutable-ids). | Local key = `(accountKey, messageImmutableId)`. Never assume global uniqueness across accounts (spec 7.1). Compare ordinal, case-sensitive. |
| Message `id` (default, non-immutable) | "By default, this value changes when the item is moved from one container ... to another" (https://learn.microsoft.com/en-us/graph/api/resources/message?view=graph-rest-1.0). | Not stored. |
| Folder `id` | "Container types (mailFolder, calendar, etc.) don't support immutable ID, but their regular IDs were already constant." | Store folder id; also map well-known names (section 4). |
| `internetMessageId` | RFC 2822 Message-ID header | Secondary dedupe key; not unique (duplicates/forwards possible). |
| `changeKey` / `@odata.etag` | Version of the item | Optional optimistic concurrency (`If-Match`) on PATCH; **UNVERIFIED** whether messages honour `If-Match`. |
| `translateExchangeIds` | `POST /me/translateExchangeIds`, up to **1000** IDs, `sourceIdType`/`targetIdType` e.g. `restId` -> `restImmutableEntryId` | Only needed for migrating IDs stored without the header. |

Delta and IDs: "The `@odata.nextLink` and `@odata.deltaLink` values returned by delta queries are compatible with both ID formats" (immutable-id page). Use the header from the first delta call onward.

---

## 3. Synchronization algorithm (polling + delta, no webhooks)

Spec 7.1 / 15: local polling with incremental sync; no Graph change notifications required.

### 3.1 Folder discovery

1. `GET /me/mailFolders/delta?$select=displayName,parentFolderId,childFolderCount,totalItemCount,unreadItemCount` with `Prefer: odata.maxpagesize=100` (https://learn.microsoft.com/en-us/graph/api/mailfolder-delta?view=graph-rest-1.0). Follow `@odata.nextLink` until `@odata.deltaLink`; persist deltaLink per account.
   - **UNVERIFIED:** whether `/me/mailFolders/delta` returns the full hierarchy (all levels) or top-level folders only; doc wording "mail folders ... from the user's mailbox". Spike; fallback = recursive `GET /me/mailFolders/{id}/childFolders` on first sync.
   - Hidden folders: list endpoints exclude them unless `includeHiddenFolders=true` (https://learn.microsoft.com/en-us/graph/api/resources/mailfolder?view=graph-rest-1.0).
   - May return `403 ErrorQuotaExceeded` when the mailbox is over quota (delta writes sync state in the mailbox) - surface "Mailbox full" (mailfolder-delta page note).
2. Resolve well-known folders once per account: `GET /me/mailFolders/{wellKnownName}?$select=id,displayName` for `inbox`, `junkemail`, `deleteditems`, `archive` (may not exist for every mailbox - treat 404 as "not available").
3. User selects monitored folders (default: Inbox; optionally Junk Email).

### 3.2 Message delta per monitored folder

Delta is per folder: "To track the changes of the messages in a folder hierarchy, you need to track each folder individually" (https://learn.microsoft.com/en-us/graph/delta-query-messages).

Initial round:

```http
GET /me/mailFolders/{folderId}/messages/delta
    ?$select=subject,from,sender,toRecipients,ccRecipients,replyTo,receivedDateTime,sentDateTime,
             isRead,flag,importance,hasAttachments,internetMessageId,parentFolderId,
             conversationId,bodyPreview,inferenceClassification,categories,isDraft
    &$filter=receivedDateTime ge {initialWindowStartUtc}      (optional, see below)
    &$orderby=receivedDateTime desc                             (optional, only with filter)
Prefer: IdType="ImmutableId", odata.maxpagesize=50
```

Documented constraints (message delta page + delta-query-messages page):

| Item | Constraint |
| --- | --- |
| Supported OData | `$select`, `$top`, `$expand`; limited `$filter`, `$orderby`; **no `$search`**. `id` always returned. |
| `$filter` | Only `receivedDateTime ge {value}` or `receivedDateTime gt {value}`. "Applying `$filter` in a delta query returns only up to 5,000 messages." |
| `$orderby` | Only `receivedDateTime desc`. Without it "the return order isn't guaranteed". |
| Query params placement | All OData params and `changeType` must be in the **initial** request; they are encoded into nextLink/deltaLink. Never modify the links. |
| `changeType` | Custom option `created` / `updated` / `deleted`. MailMonitor does **not** use it (we need all three). |
| Page size | `Prefer: odata.maxpagesize={x}`. Max value **UNVERIFIED**; use 50-100 for header-only selects. |
| Filtered deltas | May still return `@removed` (deleted or moved out) and read-state changes that don't match the filter; clients must handle them. |
| `internetMessageHeaders` | "Requires `$select` to retrieve" on GET message; **UNVERIFIED** whether it can be selected in delta. Plan: fetch headers per message lazily (section 5). |

Paging loop:

```text
url = state.deltaLink ?? initialUrl
loop:
  resp = GET url (with Prefer headers, token for Graph)
  for item in resp.value:
     if item has "@removed": markRemoved(folder, item.id)      # deleted OR moved out of this folder
     else: upsert(folder, item)                                  # partial object on update: merge only present properties
  if resp has "@odata.nextLink": url = nextLink; persist nextLink as in-progress checkpoint; continue
  if resp has "@odata.deltaLink": state.deltaLink = deltaLink; commit transaction; break
```

Rules:

- A page contains either `@odata.nextLink` or `@odata.deltaLink`, never both; a page may be empty yet still have a nextLink (https://learn.microsoft.com/en-us/graph/delta-query-overview).
- **Updates are partial**: "Updated instances are represented by their id with at least the updated properties" -> merge, never overwrite absent fields with null.
- **Replays/duplicates**: the same item may appear multiple times in one round or across rounds; processing must be idempotent (upsert by id).
- **`@removed`** for messages: `"reason": "deleted"` covers both deletion and move out of the folder (delta-query-messages example and message-delta note). With immutable IDs, a moved message re-appears as a create in the destination folder delta (if monitored) with the **same id** -> move detection = same id seen in another folder.
- Commit the new deltaLink only after all items of the round are persisted (crash safety). Persist the in-progress nextLink to resume a long initial sync.
- Initial-sync window: for large mailboxes optionally use `$filter=receivedDateTime ge {now - N days}` (5,000 cap). Messages older than the window are invisible to this delta chain; document as limitation (monitoring use case doesn't need them).
- Polling interval: user configurable, default e.g. 2-5 minutes per account; jitter; skip when previous round still running; exponential backoff on errors. Change notifications/webhooks not used (no public endpoint).

### 3.3 Delta token expiry and resync

| Signal | Source | Action |
| --- | --- | --- |
| `410 Gone` with `Location` header containing an empty `$deltatoken` | delta overview "Synchronization reset" | Full resync of that folder: discard deltaLink, restart from initial URL. |
| `40X` with error code `syncStateNotFound` | delta overview "Token duration": Outlook entity tokens have **no fixed lifetime**; they depend on the internal delta-token cache and older tokens are evicted | Full resync of that folder. |
| Other 400/404 with codes like `syncStateInvalid`, `resyncRequired` | **UNVERIFIED** (not listed on https://learn.microsoft.com/en-us/graph/errors) | Treat any delta-specific 4xx (not 401/403/429) after one retry as resync. |
| Folder id returns 404 (`ErrorItemNotFound` - **UNVERIFIED** code) | folder deleted | Remove folder state; re-run folder discovery. |

Full resync must reconcile, not duplicate: mark all local items of the folder "unseen", run the initial round, upsert seen ones, then delete local items still unseen (they were removed while the token was invalid). Never re-fire "new mail" notifications/filters for items already known locally (key = immutable id; fallback `internetMessageId` + `receivedDateTime`).

### 3.4 Filters and rules engine interaction

Filter evaluation uses delta-provided fields. Fetch headers/MIME only when a filter rule requires them (section 5) to keep request counts low (Outlook limit 10,000 requests / 10 min per app per mailbox, section 7).

---

## 4. Well-known folder names (v1.0)

From https://learn.microsoft.com/en-us/graph/api/resources/mailfolder?view=graph-rest-1.0 ("Well-known names work regardless of the locale"):

| Name | Use in MailMonitor |
| --- | --- |
| `inbox` | Default monitored folder |
| `junkemail` | Optional monitored folder; target of "move to junk" |
| `deleteditems` | Target of normal delete (spec 7.1) |
| `archive` | One-Click Archive folder (not the Exchange archive mailbox); optional target |
| `recoverableitemsdeletions` | Soft-deleted items; shown only for "restore" diagnostics, never monitored |
| `drafts`, `sentitems`, `outbox`, `msgfolderroot`, `clutter`, `conflicts`, `conversationhistory`, `localfailures`, `scheduled`, `searchfolders`, `serverfailures`, `syncissues` | Not used (except `msgfolderroot` as hierarchy root) |

---

## 5. Operations matrix (Graph v1.0, delegated)

| Operation | Endpoint | Min scope | Notes / source |
| --- | --- | --- | --- |
| List folders (incremental) | `GET /me/mailFolders/delta` | Mail.Read (MailMonitor never requests Mail.ReadBasic) | mailfolder-delta |
| Get folder by well-known name | `GET /me/mailFolders/{name}` | Mail.Read | mailfolder resource |
| Message delta | `GET /me/mailFolders/{id}/messages/delta` | **Mail.Read** (not ReadBasic: the 3.2 `$select` includes `bodyPreview`, and size uses extended properties; delegated Mail.ReadBasic "Allows the app to read email in the signed-in user's mailbox except body, previewBody, attachments and any extended properties", https://learn.microsoft.com/en-us/graph/permissions-reference) | message-delta |
| Get message summary | `GET /me/messages/{id}?$select=...` | Mail.Read | message-get |
| Internet headers | `GET /me/messages/{id}?$select=internetMessageHeaders` | Mail.Read | message resource: "Requires $select to retrieve" |
| Body | `GET /me/messages/{id}?$select=body,uniqueBody` (optionally `Prefer: outlook.body-content-type="text"` - **UNVERIFIED** header name in current docs) | Mail.Read | message resource |
| Full MIME (.eml) | `GET /me/messages/{id}/$value` | Mail.Read | https://learn.microsoft.com/en-us/graph/outlook-get-mime-message ; stream, don't buffer; enforce max size |
| List attachments (metadata) | `GET /me/messages/{id}/attachments?$select=id,name,contentType,size,isInline` | Mail.Read | message-list-attachments; `attachment.size` exists |
| Attachment raw content | `GET /me/messages/{id}/attachments/{attId}/$value` | Mail.Read | attachment-get; never auto-open; quarantine rules |
| Message size | No `size` property on `message` in v1.0 (property list verified). Options: (a) MAPI `PidTagMessageSize` via `$expand=singleValueExtendedProperties($filter=id eq 'Integer 0x0E08')` - this is the Exchange storage size, **not** RFC 822 size (differs from IMAP `RFC822.SIZE`); syntax/behaviour sourced from Microsoft Q&A and community reports, **UNVERIFIED** in official docs, and in delta **UNVERIFIED**; (b) exact size = byte length of `$value` (costly). Display as "approx. size". | Mail.Read | https://learn.microsoft.com/en-us/answers/questions/1328328/ ; https://learn.microsoft.com/en-us/graph/api/singlevaluelegacyextendedproperty-get |
| Mark read / unread | `PATCH /me/messages/{id}` body `{"isRead": true}` | **Mail.ReadWrite** | message-update |
| Flag / unflag / complete | `PATCH /me/messages/{id}` body `{"flag": {"flagStatus": "flagged"}}` (`notFlagged`, `complete`, `flagged`); setting `dueDateTime` requires `startDateTime` else 400 | Mail.ReadWrite | https://learn.microsoft.com/en-us/graph/api/resources/followupflag?view=graph-rest-1.0 |
| **Delete (default)** = move to Deleted Items | `POST /me/messages/{id}/move` body `{"destinationId": "deleteditems"}` -> `201 Created` + message (new location) | Mail.ReadWrite | https://learn.microsoft.com/en-us/graph/api/message-move?view=graph-rest-1.0 ("destinationId: The destination folder ID, or a well-known folder name"). Store original `parentFolderId` for restore. |
| Restore from Deleted Items | `POST /me/messages/{id}/move` body `{"destinationId": "{originalFolderId}"}` | Mail.ReadWrite | No dedicated "restore" API in v1.0 for messages; restore = move back. Restore from `recoverableitemsdeletions`: **UNVERIFIED**. |
| Move to junk / other folder | `POST /me/messages/{id}/move` `{"destinationId":"junkemail"}` | Mail.ReadWrite | message-move |
| Report junk / phishing / not junk | `POST /me/messages/{id}/reportMessage` body `{"IsMessageMoveRequested": true, "ReportAction": "junk"}` (`unknown`, `junk`, `notJunk`, `phish`) -> 200 + message | Mail.ReadWrite | **v1.0 API** (https://learn.microsoft.com/en-us/graph/api/message-reportmessage?view=graph-rest-1.0, updated 2026-11-24). Global cloud only (not US Gov L4/L5, not 21Vianet). Older beta `markAsJunk` not used. |
| `DELETE` message | `DELETE /me/messages/{id}` -> 204 | Mail.ReadWrite | https://learn.microsoft.com/en-us/graph/api/message-delete?view=graph-rest-1.0. Doc does **not** state the target (Deleted Items vs. Recoverable Items). **Not used** for "delete"; we use explicit move to `deleteditems`. |
| Permanent delete (opt-in, off by default) | `POST /me/messages/{id}/permanentDelete` -> 204 | Mail.ReadWrite | Moves item to the Recoverable Items **Purges** folder; "Email clients such as outlook or outlook on the web can't access permanently deleted items" (https://learn.microsoft.com/en-us/graph/api/message-permanentdelete?view=graph-rest-1.0). Global cloud only. The doc's HTTP section lists only `/users/{id}/...` forms; `/me/...` form **UNVERIFIED** (use `/users/{userId}` with the signed-in user's id if `/me` fails). Requires explicit per-account enablement + confirmation. |
| Copy | `POST /me/messages/{id}/copy` | Mail.ReadWrite | Not needed in v1. |
| Batch | `POST /$batch` up to **20** requests; per-item status; 429 per item | as per inner calls | section 7 |

Read-only profile (`Mail.Read`): all write rows are disabled in the UI and the provider must refuse them before any HTTP call (defense in depth; Graph would return 403).

---

## 6. Error handling (Graph)

| HTTP / code | Meaning | Action |
| --- | --- | --- |
| 401 + `WWW-Authenticate ... error="insufficient_claims"` | CAE / CA claims challenge | `WwwAuthenticateParameters.GetClaimChallengeFromResponseHeaders` -> MSAL `.WithClaims` (see auth doc 7.2). |
| 401 (no claims) | Expired/invalid token | Acquire silently once (force refresh), retry once; then "Sign-in required". |
| 403 `ErrorAccessDenied` / `Authorization_RequestDenied` | Missing scope, mailbox policy, or read-only profile | Show "permission missing"; for write ops suggest switching to management profile. |
| 403 `ErrorQuotaExceeded` (folder delta) | Mailbox over quota | "Mailbox full" message. |
| 404 | Item/folder gone (moved/deleted elsewhere) | Remove locally; for folder, rediscover. |
| 410 Gone (delta) | Sync reset | Full resync (3.3). |
| 429 | Throttled | Wait `Retry-After` seconds; if absent, exponential backoff; "Avoid immediate retries" (https://learn.microsoft.com/en-us/graph/throttling). |
| 503 / 504 | Service unavailable / gateway timeout | Retry with `Retry-After` if present (https://learn.microsoft.com/en-us/graph/errors), capped backoff. |
| `MailboxNotEnabledForRESTAPI` / `MailboxNotSupportedForRESTAPI` | Mailbox not reachable by Graph mail: Graph supports mailboxes "in the cloud on Exchange Online as part of Microsoft 365, or on Exchange on-premises in a hybrid deployment" and does not support in-place archive mailboxes (https://learn.microsoft.com/en-us/graph/api/resources/mail-api-overview?view=graph-rest-1.0). The error code strings and their HTTP status are **UNVERIFIED** (not on https://learn.microsoft.com/en-us/graph/errors nor the Graph known-issues page, checked 2026-12-09). Personal Outlook.com mailboxes: the overview states Graph accesses mail "in a personal or organization account"; whether *every* Outlook.com/Hotmail mailbox is Graph-enabled (e.g. long-inactive or newly created) is **UNVERIFIED**. | Treat any 4xx with these codes (or a `/me/mailFolders/inbox` probe failing with a non-auth 4xx after successful sign-in) as "Graph not available for this mailbox"; offer IMAP+OAuth for the same account (same registration, new token for outlook.office.com). |

Never log access tokens, message bodies, or full headers at default log level (spec security).

---

## 7. Throttling and batching

Outlook service limits (https://learn.microsoft.com/en-us/graph/throttling-limits#outlook-service-limits, updated 2026-11-19), per **app ID + mailbox** combination, v1.0 and beta:

| Limit | Value |
| --- | --- |
| Requests | 10,000 per 10 minutes |
| Concurrency | 4 concurrent requests |
| Upload (PATCH/POST/PUT) | 150 MB per 5 minutes |

Design consequences:

- Standard-mode client ID is shared by all MailMonitor users, but limits are per mailbox, so one user does not affect another's mailbox. Per mailbox: max **3** concurrent requests (headroom for user actions), token-bucket below ~10 req/s average.
- JSON batching (https://learn.microsoft.com/en-us/graph/json-batching): max 20 requests per batch; each inner request is throttled individually and can fail with 429 while the batch returns 200; retry failed inner requests after the largest inner `Retry-After`. SDKs do not auto-retry inner batch requests (https://learn.microsoft.com/en-us/graph/throttling#throttling-and-batching).
- For Outlook, Graph sends up to 4 unordered inner requests in parallel; with `dependsOn` they run sequentially. Same-mailbox guidance: either one unordered batch at a time, or up to four `dependsOn`-ordered batches concurrently (throttling-limits page, "Outlook service limits for JSON batching").
- Use batching for bulk user actions (e.g. move 50 selected messages = 3 batches). Delta paging is not batched.

---

## 8. Limitations and caveats

- Delta tracks one folder per chain; N monitored folders = N delta chains per poll.
- Outlook delta token lifetime is not fixed (cache eviction) - resync must be cheap and correct (3.3).
- `$filter` delta capped at 5,000 messages; no `$search` in delta.
- No RFC 822 size property; `PidTagMessageSize` differs from wire size (section 5).
- Immutable IDs change when items move to the archive mailbox or are exported/imported.
- `reportMessage` and `permanentDelete` are global-cloud only; national clouds (US Gov, 21Vianet) unsupported for these two (and MailMonitor v1 targets the global cloud only: authority `login.microsoftonline.com`, Graph `graph.microsoft.com`).
- Shared/delegated mailboxes (`/users/{id}` + `Mail.Read.Shared`) are out of v1 scope (spec 7.1).
- Graph requires an Exchange Online mailbox or an Exchange on-premises mailbox in a hybrid deployment (mail-api-overview); in-place archive mailboxes are not supported; pure on-premises Exchange needs IMAP/POP.

---

## 9. Alternative: Outlook IMAP / POP3 with OAuth (XOAUTH2)

Use when the user prefers IMAP/POP semantics (PopMan parity, POP "leave on server"), when Graph is blocked by tenant policy but IMAP OAuth is allowed, or for diagnostics. Source: https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth (updated 2025-10-17) and https://support.microsoft.com/en-us/office/pop-imap-and-smtp-settings-for-outlook-com-d088b986-291d-42b8-9564-9c414e2aa040.

| Item | IMAP | POP3 |
| --- | --- | --- |
| Host (Microsoft 365 **and** Outlook.com) | `outlook.office365.com` | `outlook.office365.com` |
| Port / TLS | 993, implicit TLS | 995, implicit TLS |
| Scope | `https://outlook.office.com/IMAP.AccessAsUser.All` (+ `offline_access`, added by MSAL) | `https://outlook.office.com/POP.AccessAsUser.All` |
| SASL | `AUTHENTICATE XOAUTH2 <base64>` | `AUTH XOAUTH2` then `+` then `<base64>` on next line |
| SASL payload | `base64("user=" + mailbox + "\x01auth=Bearer " + accessToken + "\x01\x01")` | same |
| Enablement | Exchange Online: enabled by default per mailbox, but automatically disabled when security defaults are on; admin enables per mailbox (EAC / `Set-CASMailbox`). Outlook.com: "POP & IMAP access is disabled by default" - user must enable Settings > Mail > Forwarding and IMAP > "Let devices and apps use IMAP" > Save | Exchange Online: as IMAP. Outlook.com: **disabled by default**; user enables "Let devices and apps use POP" (same page) |
| Basic auth / app password | Not possible (Exchange Online basic auth disabled in all tenants; Outlook.com requires OAuth2) | same |

Implementation notes:

- Use MailKit's `SaslMechanismOAuth2` (XOAUTH2) rather than hand-building SASL (spec: don't implement protocols where libraries exist) - interface owned by the IMAP/POP provider docs.
- The IMAP/POP token is a **different resource** from Graph: separate `AcquireTokenSilent` with the outlook.office.com scope. Only send it to `outlook.office365.com` (registry host allow-list).
- Before first connect, verify server capability advertises `AUTH=XOAUTH2` (IMAP) / `SASL XOAUTH2` (POP); never fall back to `LOGIN`/`PLAIN` for Microsoft hosts.
- Shared mailbox via XOAUTH2: put the shared mailbox address in `user=` with the delegate's token (same Microsoft page) - post-v1.
- Failure `A01 NO AUTHENTICATE failed.` / `-ERR Authentication failure` with a fresh token usually means, in order: (1) IMAP/POP not enabled - for Outlook.com personal accounts this is the **default state** (both protocols off), so onboarding must ask the user to enable the matching toggle **before** first connect; for Exchange Online, security defaults or admin `Set-CASMailbox`; (2) wrong `user=` address; (3) token for wrong audience (Graph instead of outlook.office.com); (4) consent missing; (5) revoked long-lived CAE token (auth doc 7.2: force-refresh once). Show those causes in order.
- Outlook IMAP folder names are localized; map special folders via IMAP SPECIAL-USE where advertised. Pre-auth CAPABILITY on outlook.office365.com does **not** list SPECIAL-USE (probe below); post-auth advertisement **UNVERIFIED**. Fallback: match `LIST` names against a localized table and let the user confirm the Deleted Items / Junk mapping.

Observed capabilities (MailMonitor probe 2026-12-09, unauthenticated, read-only TLS connect; capabilities may change after authentication):

| Endpoint | Observed |
| --- | --- |
| `outlook.office365.com:993` greeting | `* OK Microsoft Exchange IMAP4 service ready. ... (tcpproxy/15.21.0709.009 BACKENDAUTHENTICATE)` |
| IMAP `CAPABILITY` (pre-auth) | `IMAP4 IMAP4rev1 AUTH=XOAUTH2 LOGINDISABLED SASL-IR UIDPLUS MOVE ID UNSELECT CHILDREN IDLE NAMESPACE LITERAL+` - **no** SPECIAL-USE, CONDSTORE, QRESYNC, `AUTH=PLAIN` |
| `outlook.office365.com:995` greeting | `+OK Microsoft Exchange POP3 server ready ...` |
| POP3 `CAPA` (pre-auth) | `TOP`, `UIDL`, `SASL XOAUTH2` - no `USER`, `STLS`, `PIPELINING` |

Design consequences: `MOVE` (RFC 6851) and `UIDPLUS` (RFC 4315, `UID EXPUNGE`) are available pre-auth, so IMAP delete = `UID MOVE` to the Deleted Items folder; fallback `UID COPY` + `\Deleted` + `UID EXPUNGE` only if `MOVE` is missing after auth. Assume no CONDSTORE/QRESYNC: incremental IMAP sync = UIDVALIDITY + UID range + periodic flag refresh. Re-read CAPABILITY after `AUTHENTICATE` and log it (no secrets).

Operational limits (Exchange Online IMAP/POP): concurrent connections per mailbox, bandwidth and command throttling are **UNVERIFIED** - no current Microsoft primary source found in this pass (the Exchange Online limits page, https://learn.microsoft.com/en-us/office365/servicedescriptions/exchange-online-service-description/exchange-online-limits, updated 2026-11-11, has no IMAP/POP connection figures in the fetched text). Design defensively: one connection per account per protocol, no parallel folder connections in v1, backoff on `NO`/`BYE` with server text logged.

POP3 delete semantics (PopMan parity): `DELE` + `QUIT` on Exchange Online / Outlook.com - whether it hard-deletes, moves to Deleted Items, or is overridden by an Outlook.com "what happens after a POP client downloads" setting - is **UNVERIFIED** (the Outlook.com settings page fetched 2026-12-09 does not describe it). Until verified in a spike with a test mailbox: POP mode treats `DELE` as irreversible, requires explicit confirmation, and recommends IMAP or Graph for "move to Deleted Items". POP sees Inbox only.

- IMAP with OAuth uses the same Entra registration; the `IMAP.AccessAsUser.All`/`POP.AccessAsUser.All` permissions need only user consent (auth doc section 3).

### 9.1 Graph vs IMAP/POP comparison

| Capability | Graph v1.0 | IMAP + OAuth | POP3 + OAuth |
| --- | --- | --- | --- |
| Incremental sync | Delta per folder | UIDVALIDITY/UID (CONDSTORE/QRESYNC not advertised pre-auth; post-auth UNVERIFIED) | UIDL only, Inbox only |
| Stable IDs | Immutable IDs (same mailbox) | UID per folder (changes on move) | UIDL |
| Headers only | `$select` fields; full headers via `internetMessageHeaders` | `FETCH BODY.PEEK[HEADER]` | `TOP n 0` |
| Message size | Not exact (section 5) | `RFC822.SIZE` exact | `LIST` exact |
| Move to Deleted Items | `move` to `deleteditems` | `UID MOVE` (advertised) to Deleted Items folder | Not possible (`DELE` semantics UNVERIFIED, see 9) |
| Report junk | `reportMessage` | Move to Junk only | No |
| Flags | `isRead`, `flag` | `\Seen`, `\Flagged` | None |
| Throttling | Documented Graph limits | Exchange IMAP limits (UNVERIFIED, see 9) | Exchange POP limits (UNVERIFIED) |

Recommendation: Graph is the default for Microsoft accounts; IMAP+OAuth is the supported fallback; POP+OAuth only for users who explicitly want POP behaviour.
