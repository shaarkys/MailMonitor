# Gmail Provider (Gmail API, IMAP, POP)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: research baseline, verified against primary sources on 2026-12-09 unless marked **UNVERIFIED**.
Authentication, scopes, verification and token handling: [`docs/authentication/google.md`](../authentication/google.md).
Spec: `Instructions.MD` §7.2 (Gmail API preferred, history sync, labels, trash, dedupe), §7.3/7.4 (generic IMAP/POP), §16 (polling + incremental sync, no Pub/Sub required).

---

## 1. Integration options

| Option | Auth | Scope | Mode (see google.md §9) | Recommendation |
|---|---|---|---|---|
| **Gmail API (REST)** | OAuth | `gmail.readonly` or `gmail.modify` (restricted) | Standard + Advanced | **Default** for all Gmail/Workspace accounts |
| Gmail IMAP + XOAUTH2 | OAuth | `https://mail.google.com/` (restricted, full incl. permanent delete) | Advanced only (proposed) | Only if user explicitly opts in |
| Gmail POP + XOAUTH2 | OAuth | `https://mail.google.com/` | Advanced only (proposed) | PopMan-style POP users; limited semantics |
| Gmail IMAP/POP + app password | App password | n/a | Legacy | Personal accounts with 2SV only |
| Gmail IMAP/POP + normal password | — | — | **Not supported** by Google ("less secure apps" off) | Do not offer |

---

## 2. Gmail API

Base URL `https://gmail.googleapis.com/gmail/v1/users/me/...`; batch endpoint **`https://gmail.googleapis.com/batch`**. The live discovery document (revision `20261201`) has `rootUrl` `https://gmail.googleapis.com/` and `batchPath` `batch` [discovery]. The generated .NET client hard-codes `BatchUri = "https://gmail.googleapis.com/batch"` and `BatchPath => "batch"` [dotnet-gmail-cs]. The batch guide's `/batch/api_name/api_version` is only "the default path"; requests go to "the batchPath specified in the API discovery document" [batch]. Use `Google.Apis.Gmail.v1` `BatchRequest` or the discovery values; do not hard-code `/batch/gmail/v1`.

### 2.1 Operations matrix

Quota units from [quota]; scopes from each method's reference page, cross-checked against the discovery document [discovery]. The table lists the documented classic scopes. Discovery also accepts the new granular scopes (`gmail.messages.readonly` for list/get/history, `gmail.messages.modify` for modify/batchModify, `gmail.labels.readonly` for labels, none for `getProfile`). Their evaluation and classification status (**UNVERIFIED**) are in google.md §4.

| MailMonitor operation | HTTP | Body / params | Scopes accepted (from reference) | Quota units |
|---|---|---|---|---|
| Identify mailbox / get current historyId | `GET users/me/profile` | → `emailAddress`, `messagesTotal`, `threadsTotal`, `historyId` | mail.google.com, modify, compose, readonly, metadata [profile] | 1 |
| List message IDs in monitored scope | `GET users/me/messages` | `labelIds` (AND semantics), `q`, `maxResults` (default 100, max 500), `pageToken`, `includeSpamTrash` → `messages[{id,threadId}]`, `nextPageToken`, `resultSizeEstimate` | mail.google.com, modify, readonly, metadata (`q` not allowed with metadata) [list] | 5 |
| Fetch headers/size for list view | `GET users/me/messages/{id}?format=metadata&metadataHeaders=From&metadataHeaders=Subject&...` | `metadataHeaders` only applies to `METADATA` | same as list [get] | 20 |
| Fetch labels only (refresh) | `GET .../messages/{id}?format=minimal` | id + labels only [format] | same | 20 |
| Preview / download full source | `GET .../messages/{id}?format=raw` | base64url RFC 2822 in `raw`; not allowed with metadata scope [format] | mail.google.com, modify, readonly | 60 ("three times" metadata/minimal) |
| Incremental sync | `GET users/me/history` | `startHistoryId` (required), `historyTypes[]` ∈ `messageAdded`,`messageDeleted`,`labelAdded`,`labelRemoved`, `labelId`, `maxResults` (default 100, max 500), `pageToken` → `history[]`, `nextPageToken`, `historyId` | mail.google.com, modify, readonly, metadata [history] | 2 |
| List labels | `GET users/me/labels` | | mail.google.com, labels, labels.readonly, metadata, modify, readonly [discovery] | 1 |
| Delete (normal) | `POST users/me/messages/{id}/trash` | | mail.google.com, modify [trash]; discovery also lists messages, messages.delete (both grant permanent delete; not requested) | 20 |
| Undo delete | `POST users/me/messages/{id}/untrash` | | mail.google.com, modify, messages, messages.delete [discovery] (same set as `trash`; **not** `messages.modify`) | 5 |
| Mark read / unread | `POST .../messages/{id}/modify` | `removeLabelIds:["UNREAD"]` / `addLabelIds:["UNREAD"]` (≤100 labels each per call) | mail.google.com, modify [modify] | 5 |
| Star / unstar | `modify` | `addLabelIds/removeLabelIds:["STARRED"]` | same | 5 |
| Archive | `modify` | `removeLabelIds:["INBOX"]` | same | 5 |
| Move to inbox | `modify` | `addLabelIds:["INBOX"]` (and remove `SPAM`/`TRASH` as appropriate; prefer `untrash` for Trash) | same | 5 |
| Report spam / not spam | `modify` | add `SPAM` + remove `INBOX` / remove `SPAM` + add `INBOX` (INBOX/SPAM are manually applicable [labels]) | same | 5 |
| Apply user label | `modify` | `addLabelIds:["Label_123"]` (label ID, not name) | same | 5 |
| Bulk label change | `POST users/me/messages/batchModify` | `ids` (≤1000), `addLabelIds`, `removeLabelIds`; returns empty | mail.google.com, modify [batchModify] | 50 |
| Bulk trash | No batch trash endpoint. Use HTTP batch of `trash` calls (≤50 per batch recommended) or `batchModify` adding `TRASH` (**UNVERIFIED** equivalence to `trash` — prefer per-message `trash`) | | | 20 each |
| Permanent delete | `messages.delete` / `batchDelete` | requires `https://mail.google.com/` | — | **Not implemented** (spec: no permanent delete by default; scope not requested) |

Read-only profile: MailMonitor must disable all mutating operations in UI **and** in the provider layer (local enforcement, spec §10), independent of what the token allows.

### 2.2 Quotas and throttling

| Limit | Value | Source |
|---|---|---|
| Per project | 1,200,000 quota units / minute | [quota] |
| Per user per project | 6,000 quota units / minute | [quota] |
| Per-user concurrent requests | Enforced, shared by **all** clients of that user; error "Too many concurrent requests for user" (429) | [errors] |
| Batch size | max 100 calls; Google: "Don't send batches larger than 50 requests"; each inner call counts separately | [batch], [errors] |

Implications: `messages.get` with `format=metadata` costs 20 units ⇒ ≤300 metadata fetches/min/user at full budget. Target ≤50 % of budget per account (≈150 metadata gets/min) to leave room for other clients of the same user. Note older documentation listed 5 units for `messages.get`; current page states 20/60 — budget against current numbers.

Retry policy (per [errors]):

| Response | Action |
|---|---|
| 429, 403 `userRateLimitExceeded`, 403 `rateLimitExceeded` | Truncated exponential backoff with jitter, start ≥1 s (1, 2, 4, … cap 64 s), max N attempts, then mark account `Throttled` and wait for next poll. Reduce concurrency (per-account semaphore, default 1–2 in-flight requests or one ≤50 batch). Honour `Retry-After` if present (**UNVERIFIED** whether Gmail sends it). |
| 403 `dailyLimitExceeded` | Project-level; stop for that account until next day window; surface to user/maintainer |
| 403 `domainPolicy` | Admin disabled Gmail apps; stop, explain |
| 500/502/503/504 `backendError` | Backoff retry |
| 401 | Refresh access token once, then `ReauthRequired` |
| 400 | Bug / invalid parameter; do not retry; log `message` (no PII) |
| 404 on `history.list` | History expired ⇒ controlled full resync (§3) |
| 404 on message get/modify | Message gone (permanently deleted); remove locally |

Inner batch responses carry their own status codes; retry only failed parts. Batch execution order isn't guaranteed — never put dependent operations in one batch [batch].

---

## 3. Sync design (polling + History API)

Scope of monitoring: per account a **monitored label set** (default `INBOX`; optional additional labels, `SPAM` optional). PopMan semantics = new mail in inbox, so full mailbox sync is unnecessary.

### 3.1 Local model

- Primary key: `(accountId, gmailMessageId)`. Gmail message `id` is "Unique, unchangeable"; IDs are not assumed unique across accounts (spec). One row per message regardless of how many labels it has; labels stored as a set (`labelIds`). Views (Inbox, label X) are filters on that set ⇒ **no duplicates** when a message carries multiple labels.
- Cached fields: `threadId`, `labelIds`, `historyId` (per message), `internalDate` (epoch ms, determines inbox order), `sizeEstimate`, `snippet` (only with readonly/modify; metadata format does return snippet **UNVERIFIED**), selected headers (`From`, `To`, `Cc`, `Subject`, `Date`, `Message-ID`, `Reply-To`, `Return-Path`, `List-Unsubscribe`, `Authentication-Results`, `Received` first N for spam rules). [messages]
- Per account sync state: `lastHistoryId` (string, compare as unsigned 64-bit), `lastFullSyncUtc`, label ID→name map, `syncStatus`.

### 3.2 Full (initial / recovery) sync

1. `GET profile` → record `H0 = historyId` **before** listing (any change after H0 will appear in history; re-applying is idempotent). Guide alternative: newest message's `historyId` [sync]; using profile first avoids gaps. **Note:** `users.getProfile` accepts none of the granular scopes (`gmail.messages.readonly` etc.) [discovery]. If a granular profile is ever adopted (google.md §4), use the guide alternative: record the max `historyId` of the fetched messages, accepting a small gap risk that the first `history.list` page covers.
2. For each monitored label: `GET messages?labelIds=<label>&maxResults=500` paginated, stop at configurable cap (e.g. newest 2,000 per label; spec monitoring use-case). Union IDs.
3. For IDs not cached: batch (≤50) `messages.get format=metadata&metadataHeaders=…`; for cached IDs: `format=minimal` only if label refresh needed. (Google's sync guide suggests full/raw on first fetch for clients that cache content [sync]; MailMonitor only needs headers, so `metadata` is cheaper.)
4. Reconcile: local messages in monitored scope not returned ⇒ remove from scope (keep row if still referenced by another monitored label).
5. Set `lastHistoryId = H0`.

### 3.3 Partial (incremental) sync each poll

1. `GET history?startHistoryId=lastHistoryId&maxResults=500` (all four `historyTypes`; do **not** filter by `labelId` server-side so label removals like archive are seen — filtering behavior for removal events is **UNVERIFIED**). Page until no `nextPageToken`.
2. Apply records in order:
   - `messagesAdded` → fetch metadata if any of its `labelIds` intersects monitored set (history messages typically contain only `id`, `threadId` [history]; labels may be included — if absent, fetch `minimal` first).
   - `labelsAdded` / `labelsRemoved` → update label set; entering/leaving monitored scope triggers fetch/removal. `TRASH` added ⇒ show as deleted/trashed.
   - `messagesDeleted` → permanent deletion only ("Trashed messages are not included") ⇒ delete row.
3. After last page, set `lastHistoryId = response.historyId` (mailbox's current history record) — commit atomically with applied changes.
4. HTTP 404 ⇒ history out of range ("typically available for at least one week", sometimes less) ⇒ run §3.2 then continue [sync], [history].
5. Cheap idle check: optionally `GET profile` (1 unit) and skip `history.list` when `historyId` unchanged (optimization; history.list is only 2 units, so optional).

Polling interval: user-configurable, default e.g. 2–5 min per account; enforce a minimum (e.g. 60 s). Push (`users.watch` + Cloud Pub/Sub) is not required (spec §16) and would need a cloud project topic — out of scope.

### 3.4 Message identity across protocols

`X-GM-MSGID` (IMAP) is the same 64-bit ID shown as hex in the Gmail API/web UI [imap-ext]. If an account is switched between API and IMAP, map `X-GM-MSGID` (decimal) ↔ API `id` (hex) to preserve local state (rules, "seen" markers).

---

## 4. Labels model

- Labels are not folders: a message can carry many labels; adding a label to a message doesn't add it to the thread's other messages; removing from a message removes from the thread only if it was the last carrier [labels].
- System labels (IDs equal names): `INBOX`, `SPAM`, `TRASH`, `UNREAD`, `STARRED`, `IMPORTANT` (manually applicable); `SENT`, `DRAFT` (automatic, not manually applicable); `CATEGORY_PERSONAL`, `CATEGORY_SOCIAL`, `CATEGORY_PROMOTIONS`, `CATEGORY_UPDATES`, `CATEGORY_FORUMS` (manually applicable; inbox tabs). "The preceding list isn't exhaustive and other reserved label names exist." [labels] ⇒ treat unknown system label IDs gracefully.
- User labels: opaque IDs (`Label_…`), names may contain `/` for nesting; refresh `labels.list` on start and when history references unknown label IDs.
- Read/unread = `UNREAD` label; archive = absence of `INBOX`; trash = `TRASH` label (auto-purged by Gmail after 30 days per Gmail help [imap-delete]).
- Category filtering: "Primary only" = `INBOX` and not any `CATEGORY_*` other than `CATEGORY_PERSONAL` (exact Gmail semantics of Primary **UNVERIFIED**; expose as rule option, not default).
- `messages.list labelIds` is AND-semantics ("labels that match all of the specified label IDs") [list] — use separate queries for OR.

---

## 5. Gmail IMAP / POP with OAuth (Advanced mode)

| Item | Value | Source |
|---|---|---|
| IMAP | `imap.gmail.com:993`, implicit TLS | [imap-smtp] |
| POP | `pop.gmail.com:995`, implicit TLS | [imap-smtp] |
| SMTP (not used) | `smtp.gmail.com:465` TLS / `587` STARTTLS | [imap-smtp] |
| SASL | `XOAUTH2` via IMAP `AUTHENTICATE`, POP `AUTH` | [imap-smtp], [xoauth2] |
| Initial response | `base64("user=" EMAIL "\x01auth=Bearer " TOKEN "\x01\x01")` | [xoauth2] |
| Failure | Server challenge = base64 JSON (`status`, `schemes`, `scope`); client must send empty response, then gets tagged NO | [xoauth2] |
| Scope | `https://mail.google.com/` **only**; `gmail.imap_admin` works only with Workspace domain-wide delegation + service accounts | [xoauth2] |
| OAUTHBEARER (RFC 7628) | Not documented on Google's pages, but **advertised** by the live servers (pre-auth capability probe, 2026-12-09, see below). XOAUTH2 remains the documented and preferred mechanism; OAUTHBEARER is a possible fallback, untested | [probe] |
| Advertised capabilities (pre-auth, 2026-12-09) | IMAP `imap.gmail.com:993`: `IMAP4rev1 UNSELECT IDLE NAMESPACE QUOTA ID XLIST CHILDREN X-GM-EXT-1 XYZZY SASL-IR AUTH=XOAUTH2 AUTH=PLAIN AUTH=PLAIN-CLIENTTOKEN AUTH=OAUTHBEARER`. POP `pop.gmail.com:995` `CAPA`: `USER RESP-CODES EXPIRE 0 LOGIN-DELAY 300 TOP UIDL X-GOOGLE-RICO SASL PLAIN XOAUTH2 OAUTHBEARER` | [probe] |
| Session lifetime | "Gmail POP sessions last up to approximately 7 days. Gmail IMAP sessions last up to approximately 24 hours. If you authenticated the session using OAuth credentials, it lasts approximately the validity period of the access token used (usually 1 hour)." When it expires, Gmail closes the connection with a session-expired message; the client may reconnect and re-authenticate | [imap-smtp] |
| Connection limit | up to 15 simultaneous client connections per account ("Too many simultaneous connections") | [imap-help] |

OAuth session handling: an IDLE / long-lived IMAP connection authenticated with XOAUTH2 is closed by Gmail about when the access token expires. MailMonitor must:

- proactively end IDLE and reconnect with a freshly refreshed token shortly before the token's `expires_in` elapses (e.g. 5 min early);
- treat a server-initiated close or `BYE` mentioning session expiry as a normal reconnect, not an auth failure and not `ReauthRequired`.

POP polls are short sessions and are unaffected.

`[probe]` = unauthenticated TLS connection by the research agent on 2026-12-09. IMAP sent `CAPABILITY` then `LOGOUT`; POP sent `CAPA`. No credentials were sent. Capabilities may change after authentication (RFC 3501 / RFC 2449) and over time. Re-check at runtime from the server's actual capability list.
| IMAP enable switch | Personal accounts: "IMAP access is always turned on" (since Jan 2025) | [imap-help] |

MailKit (`MailKit` latest on NuGet 2026-12-09: **5.0.0**; owned by the dependency doc) provides `SaslMechanismOAuth2` (XOAUTH2) — API names to be verified by the IMAP/POP doc owner (**UNVERIFIED** here).

### 5.1 Gmail IMAP specifics

- Capability `X-GM-EXT-1` ⇒ extensions: `X-GM-MSGID` (64-bit stable message ID across folders), `X-GM-THRID`, `X-GM-LABELS` (FETCH/STORE/SEARCH), `X-GM-RAW` (Gmail search syntax in SEARCH). Send IMAP `ID`. [imap-ext]
- Special-use (RFC 6154) on every LIST: `\All` = `[Gmail]/All Mail`, `\Junk` = `[Gmail]/Spam`, `\Trash`, `\Sent`, `\Drafts`, `\Flagged` (Starred), plus `\Important`. Folder names are localized — **always resolve by special-use attribute, not name**. XLIST is deprecated. [imap-ext]
- Labels appear as folders ⇒ the same message appears in INBOX, each label folder and All Mail with **different UIDs**. Dedupe by `X-GM-MSGID` per account (spec §7.2).
- Monitor `INBOX` (UIDVALIDITY/UIDNEXT, IDLE) — not All Mail — for PopMan semantics.
- IMAP folder size option: user can limit folders to ≤10,000 messages in Gmail settings [imap-help]. API `ImapSettings.maxFolderSize` legal values: `0` (no limit), `1000`, `2000`, `5000`, `10000` [discovery]. A limited INBOX may hide older messages from IMAP.

### 5.2 Gmail IMAP deletion semantics

Gmail settings (Forwarding and POP/IMAP) control what an IMAP expunge does; Gmail API exposes them as `ImapSettings.autoExpunge` ("If this value is true, Gmail will immediately expunge a message when it is marked as deleted in IMAP") and `expungeBehavior` ∈ `expungeBehaviorUnspecified`, `archive`, `trash`, `deleteForever` ("action … when it is marked as deleted and expunged from the last visible IMAP folder"; `deleteForever` = "Immediately and permanently delete … cannot be recovered") [discovery], [imap-settings]. With the common default, `\Deleted`+EXPUNGE in INBOX merely **archives** (message remains in All Mail). The default value is **UNVERIFIED** from a primary source (third-party reports only; neither discovery nor the reference page states a default). Because a user may have set `deleteForever`, an EXPUNGE outside Trash can also permanently delete. With the Manage profile, the provider may read `users.settings.getImap` (scopes: mail.google.com, modify, readonly, settings.basic [discovery]) to show the effective behavior. Therefore:

- "Delete" over Gmail IMAP = `MOVE` (RFC 6851) / `UID COPY`+`\Deleted`+`UID EXPUNGE` to the `\Trash` special-use folder. Never rely on EXPUNGE in INBOX to delete.
- Messages in Trash are deleted by Gmail after 30 days [imap-delete].
- Expunging from `\Trash` permanently deletes — MailMonitor must not do this by default.
- "Delete permanently" (Shift+Delete or a rule with its own authorization; owner's decision of 2027-01-01) = `UID MOVE` to `\Trash`, then `\Deleted` + `UID EXPUNGE` there of exactly the UIDs in `COPYUID`, after `UIDVALIDITY` was compared. Without a certain `COPYUID` the message stays in the Trash and is reported as `MovedToTrash`. Google's help does not describe what an expunge in the Trash does, so the result is **UNVERIFIED** with a real account.

### 5.3 Gmail POP specifics

- Must be enabled by the user: Settings → See all settings → Forwarding and POP/IMAP → POP download (all mail / from now on) [pop-help].
- Server-side behavior after POP retrieval is a Gmail setting: keep in Inbox, mark read, archive, or delete Gmail's copy [pop-help]. The API's `PopSettings.disposition` enum is `dispositionUnspecified`, `leaveInInbox`, `archive`, `trash` ("Move the message to the `TRASH`"), `markRead` [discovery]. Gmail's "delete" option therefore means **move to Trash** (auto-purged after 30 days), not an immediate purge. `PopSettings.accessWindow` ∈ `disabled`, `fromNowOn`, `allMail` [discovery]. **POP `DELE` effect is governed by that setting, not by the client.** A PopMan-style "delete on server" via POP may only archive or mark read. Warn in UI. The server also advertises `EXPIRE 0` [probe]. RFC 2449 §6.7: "EXPIRE 0 indicates the client is not permitted to leave mail on the server; when the session enters the UPDATE state the server MAY assume an implicit DELE for each message which was downloaded with RETR" [rfc2449]. For Gmail this means a message fetched with `RETR` should be expected to disappear from the POP maildrop after `QUIT`, whatever MailMonitor intends, and Gmail then applies `disposition`. MailMonitor's POP monitoring must use `UIDL`/`LIST`/`TOP` for headers and previews and use `RETR` only for an explicit user "download/preview full message" action, with a UI warning. Whether `TOP` also counts as "downloaded" for Gmail is **UNVERIFIED**; test before release.
- POP exposes all sent/received mail except Chats, Spam, Trash; `recent:user@gmail.com` username = last 30 days "recent mode" [pop-help].
- UIDL-based tracking; "Account exceeded POP command or bandwidth limits" ⇒ reduce poll frequency [pop-help].
- `CAPA` advertises **`LOGIN-DELAY 300`** before authentication [probe]. Per RFC 2449 §6.5, this is the "number of seconds after an '+OK' response to a PASS, APOP, or AUTH command before another authentication will be accepted". Clients "SHOULD use this capability to determine the minimum permissible interval", and servers "SHOULD enforce it" [rfc2449]. Gmail POP polling therefore defaults to **≥ 5 min**, and the UI enforces **300 s as the minimum** per Gmail POP account. If a server appends `USER` to the pre-auth value, re-read `CAPA` after auth (per-user value) and use the larger interval. Gmail did not append `USER` on 2026-12-09. Gmail POP polls must never run in parallel, including manual "check now" during an active poll.
- OAuth-authenticated POP sessions end after about one access-token lifetime [imap-smtp]. That is irrelevant for short polls, but a single poll must not reuse a token that is about to expire.
- POP+XOAUTH2 uses the same `mail.google.com` scope.

---

## 6. App passwords (Legacy mode)

| Fact | Source |
|---|---|
| Normal-password ("less secure apps") access is gone. Workspace: "Starting May 1, 2025, Google Workspace accounts no longer support less secure apps"; the admin setting no longer exists. Consumer: "Gmail no longer supports third-party apps … that require your Google username and password" | [lsa-admin], [imap-help] |
| App passwords require 2-Step Verification; 16-character code | [app-pw] |
| Option may be unavailable when: 2SV uses security keys only, work/school/organization account, Advanced Protection enrolled | [app-pw] |
| App passwords revoked when the Google account password changes | [app-pw] |
| Google: app passwords "not recommended and are unnecessary in most cases" | [imap-help] |
| Workspace admin page mentions app passwords only for devices such as scanners | [lsa-admin] |

Implementation: over implicit TLS, authenticate with IMAP `LOGIN` command or `AUTHENTICATE PLAIN`, or POP `USER`/`PASS` or `AUTH PLAIN`, using the app password stored in `ISecretStore`. Do **not** use SASL `LOGIN`: the pre-auth IMAP capability does not advertise `AUTH=LOGIN`, and POP's `SASL` line lists only `PLAIN XOAUTH2 OAUTHBEARER` [probe]. Label the mode "Legacy (app password)". Auth failure ⇒ `ReauthRequired` with hint about password change revoking app passwords.

---

## 7. Scope implications summary

| Feature need | Gmail API scope | IMAP/POP |
|---|---|---|
| Headers + size, read-only monitoring | `gmail.readonly` (or `gmail.metadata`, not used) | `mail.google.com` |
| Preview body / source | `gmail.readonly` | `mail.google.com` |
| Trash, mark read, star, archive, spam, labels | `gmail.modify` | `mail.google.com` |
| Permanent delete (not planned) | `mail.google.com` | `mail.google.com` |

All of these are **restricted** scopes ⇒ verification for public distribution in Standard mode (google.md §5.3). The consent text for `gmail.modify` reads "Read, compose, and send emails from your Gmail account" [discovery], although MailMonitor never sends. Granular alternatives (`gmail.messages.readonly` / `gmail.messages.modify` / `gmail.labels.readonly`) are evaluated in google.md §4. Their classification is **UNVERIFIED**, and `messages.trash`/`untrash` are not covered by `gmail.messages.modify`. IMAP/POP OAuth always needs the broadest scope ⇒ proposed Advanced-mode-only (google.md §9).

---

## 8. Test plan pointers (mocked provider)

- History 404 ⇒ full resync; multi-page history; `messagesDeleted` vs trash (`labelsAdded: TRASH`).
- Same message in INBOX + user label ⇒ single row.
- 429 concurrency and 403 rate-limit backoff; batch with mixed inner statuses.
- Granular consent: token `scope` missing Gmail scope.
- `sub` mismatch on re-auth.
- IMAP: duplicate UIDs across folders deduped by `X-GM-MSGID`; delete moves to `\Trash` by special-use, localized folder names.

---

## Sources

- [list] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/list
- [get] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/get
- [format] https://developers.google.com/workspace/gmail/api/reference/rest/v1/Format
- [messages] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages
- [modify] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/modify
- [batchModify] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/batchModify
- [trash] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/trash
- [history] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.history/list
- [profile] https://developers.google.com/workspace/gmail/api/reference/rest/v1/users/getProfile
- [sync] https://developers.google.com/workspace/gmail/api/guides/sync
- [labels] https://developers.google.com/workspace/gmail/api/guides/labels
- [quota] https://developers.google.com/workspace/gmail/api/reference/quota
- [batch] https://developers.google.com/workspace/gmail/api/guides/batch
- [errors] https://developers.google.com/workspace/gmail/api/guides/handle-errors
- [imap-settings] https://developers.google.com/workspace/gmail/api/reference/rest/v1/ImapSettings (field semantics via search excerpt; not fully fetched)
- [imap-smtp] https://developers.google.com/workspace/gmail/imap/imap-smtp
- [xoauth2] https://developers.google.com/workspace/gmail/imap/xoauth2-protocol
- [imap-ext] https://developers.google.com/workspace/gmail/imap/imap-extensions
- [imap-help] https://support.google.com/mail/answer/7126229
- [imap-delete] https://support.google.com/mail/answer/78892
- [pop-help] https://support.google.com/mail/answer/7104828
- [app-pw] https://support.google.com/accounts/answer/185833
- [lsa-admin] https://knowledge.workspace.google.com/admin/apps/control-access-to-less-secure-apps
- NuGet: https://api.nuget.org/v3-flatcontainer/mailkit/index.json, …/google.apis.gmail.v1/index.json
- [discovery] https://gmail.googleapis.com/$discovery/rest?version=v1 (revision `20261201`, fetched 2026-12-09; method scopes, `ImapSettings`, `PopSettings`, `rootUrl`, `batchPath`)
- [dotnet-gmail-cs] https://raw.githubusercontent.com/googleapis/google-api-dotnet-client/main/Src/Generated/Google.Apis.Gmail.v1/Google.Apis.Gmail.v1.cs
- [rfc2449] https://www.rfc-editor.org/rfc/rfc2449 (POP3 extension mechanism: `LOGIN-DELAY`, `EXPIRE`)
- [probe] Live unauthenticated capability probe of `imap.gmail.com:993` / `pop.gmail.com:995`, 2026-12-09 (see §5)

## Open items / UNVERIFIED

1. Gmail default `expungeBehavior` (believed `archive`; enum and `autoExpunge` semantics now verified from discovery, default still not in any primary source).
2. Whether `history.list?labelId=` returns label-removal events for that label.
3. ~~`labels.list` and `untrash` accepted scope lists~~ Resolved from discovery (§2.1).
4. Whether `modify`/`batchModify` adding `TRASH` is equivalent to `messages.trash` (now also decisive for the granular Manage candidate, google.md §4).
5. Whether Gmail sends `Retry-After`.
6. ~~OAUTHBEARER support~~ Advertised by live servers [probe]; still undocumented by Google and untested. XOAUTH2 stays primary.
7. `snippet` presence in `format=metadata` responses.
8. Whether POP `TOP` (not only `RETR`) marks a message as downloaded for Gmail's `disposition` / `EXPIRE 0`.
9. Whether `format=raw` is permitted with `gmail.messages.readonly`.
