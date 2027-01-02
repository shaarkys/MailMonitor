# Rule execution

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](dependencies.md).

How the rule engine (`src/MailMonitor.Core/Rules`) is run against the mailbox: spec 8.5 and Phase 6 (rule engine,
simulation, notification suppression, destructive-action safeguards). The rule model and its JSON form are described in
[configuration.md §3.7](configuration.md); execution settings in configuration.md §3.7.1; the cache tables in §8.4.

## 1. Components

| Component | Layer | Role |
| --- | --- | --- |
| `RuleEvaluator` (`IRuleEvaluator`) | Core | Pure evaluation of one message against the ordered rules: three-valued conditions, regex timeouts, safety filtering of destructive actions, warnings. Never performs I/O. |
| `RuleProcessingService` (`IRuleProcessingService`) | Application | Runs the evaluator after sync cycles and on demand, persists annotations, executes or simulates server actions, writes history. Hosted service. |
| `SqliteRuleStore` (`IRuleAnnotationStore`, `IRuleHistoryStore`, `IRuleActionLedger`) | Infrastructure | Tables `rule_annotations`, `rule_history`, `rule_action_ledger` in `cache.db`. |
| `SafeReaderBodyTextExtractor` (`IMessageBodyTextExtractor`) | Infrastructure | Bounded plain-text extraction from raw MIME through `SafeMessageReader` (no links, no attachments, 5 s timeout). |
| `JsonRuleTransferService` (`IRuleTransferService`) | Infrastructure | Rule export/import as versioned JSON. |
| `PopManRuleTextConverter` (`IRuleTextConverter`) | Infrastructure | PopMan `Rules.txt` text to rule drafts (same parser and mapper as the PopMan import). |

## 2. When rules run

1. **After each sync cycle.** `SyncCoordinator` implements `ISyncCycleProcessorRegistry`; `RuleProcessingService`
   registers itself in `StartAsync` (it is registered as a hosted service before `NotificationCoordinator`). At the end of
   every account cycle the coordinator builds a `SyncCycleReport` (new keys, whether they came from an initial sync,
   changed keys; at most 5000 changed keys) and **awaits** the processors before it raises `SyncCompleted`. A processor
   failure or cancellation is logged and never blocks `SyncCompleted`.
2. **Before notifications.** `NotificationCoordinator` reacts to `SyncCompleted`, so annotations of the cycle are already
   stored when it decides what to announce. As a second guard it calls `EnsureAnnotationsAsync` for the keys it is about to
   announce (evaluating only local actions for keys that have no current annotation). There is therefore no race between
   rule evaluation and notifications.
3. **On demand.** `RunAsync(RuleRunRequest)` evaluates given messages (or the newest cached messages of an account) and,
   when `ExecuteServerActions` is set, applies server actions with all safeguards below.
4. **Rule set changes.** The service fingerprints its evaluation inputs (`RuleFingerprint.ComputeEvaluationInputs`: the
   rule set plus each account's display name and rule assignment, which the evaluation reads). When they change
   (`RequestRecompute()` from the rules window after saving, from the import window after an import, on
   `IAccountService.AccountsChanged`, or detected at the start of every successful cycle, also one without new mail) a
   background recompute re-evaluates **local** actions for the cached messages of every configured account whose
   annotation is missing or carries another hash: per account, batches of 200, newest first, cancellable, one at a time,
   restarted when the inputs change again. Messages of an account that is no longer configured are skipped (they cannot
   hide the stale messages of the configured accounts). A recompute never executes server actions and never downloads
   bodies: body conditions only see bodies still held in memory and are otherwise unknown (the rule does not match).
5. **Messages listed already.** A rule acts on new and changed messages (`appliesTo: New`). With `Unread` or `All` it also
   acts on messages that are in the cache already, read or not: after a successful cycle, as a pass over at most 20 000
   messages of the account that starts when the rules changed, after the start of the program and then once per hour.
   It has the same safeguards and shares the destructive maximum with the cycle; what is over it follows after the next
   cycle. Texts are downloaded only in the first pass and within the limit. A rule with a narrower reach does nothing
   there but keeps its place: what it would move is not for the rules below it. Messages that were moved or may have been
   are left alone. Nothing of this hands messages over to agents.
6. **Selected messages.** "Apply rules to selected messages" evaluates with the texts but without server actions, shows
   the counts, and after the confirmation runs with exactly the confirmed (message, action) pairs
   (`RuleRunRequest::confirmed`). Such a run does not ask the ledger whether an action was done before.
7. **Simulation preview.** `SimulateAsync(rules, request)` evaluates an unsaved rule list against cached messages and returns
   what would happen. Nothing is stored or executed.

A failed sync cycle still annotates the messages it saw (locally, without downloading bodies from the provider that just
failed), but server actions for them are deferred (in memory, at most 1000 keys per account) to the next successful cycle
of that account. A cancelled cycle that already committed new messages (account reconfigured, refresh cancelled,
shutdown) is reported to the processors the same way, so its server actions are deferred too. The deferral does not
survive a restart; after a restart those actions run when the message is next reported as new or changed, or on demand.

Disabled accounts (`AccountSettings.IsEnabled = false`) are evaluated locally only, in every kind of run: rules never
download a body from them and never execute a server action on them.

## 3. Local actions and annotations

Display actions (`Highlight`, `AssignCategory`) apply for matches in **both** `Active` and `Simulation` mode: they change
only what MailMonitor shows, so a simulation rule's matches are visible. `SuppressNotification` and `PlaySound` apply
only for **active** rules: a rule in simulation never changes what is announced (it would otherwise silently and
permanently drop notifications, because suppressed messages are written to the notification ledger).

| Action | Annotation |
| --- | --- |
| `Highlight` (`#RRGGBB`) | `HighlightColor`: the first valid colour of the first matching rule wins. Invalid colours are ignored with a warning. |
| `AssignCategory` | `Categories`: de-duplicated, at most 16, each at most 100 characters, control characters removed. |
| `SuppressNotification` | `SuppressNotification = true`: no toast, sound or count increase for this message; it is still listed. The message is written to the notification ledger, so it is not announced later either. |
| `PlaySound` | `SoundRequested` and `SoundName` (a name, never a path): used by the notification for that message instead of the default sound. |

`MarkForDeletion` (PopMan `MarkForDelete`) is a local per-message action, not an annotation: in an **active** rule it sets the
message's mark for deletion in the cache (`messages.marked_for_delete`), exactly like the user marking it in mark mode. It
never contacts the server, is not destructive (no `DestructiveActionsAuthorized`, no Manage access needed, not counted by the
destructive cap) and runs once only through the ledger (`Executed: LocalOnly`); a message already marked is
`Skipped: AlreadyApplied`, and when the user unmarks it the rule does not mark it again. A `Protect` of an earlier matching
rule blocks it (`Protected`), and the validator notes a rule that contains both. In simulation it is only recorded. The
marked messages are deleted only by the user's "Delete marked" command (one confirmation, Move to Trash through
`IMessageOperationService`).

Every annotation also records the matched rule IDs and names (at most 32) and the rule-set hash. Annotations are stored per
account and message key; `CachedMessage.Local` (highlight colour, categories, matched rules) is read from them by
`IMailboxCache.QueryAsync`/`GetAsync`, so the existing message list shows them without further changes. Annotations are
rewritten only when their content changes; `IRuleProcessingService.AnnotationsChanged` reports the changed keys (or a
bulk change after a recompute or clear). An annotation is deleted with its message (foreign key) and with the account's
cache data.

## 4. Server actions and safeguards

Server actions are `Flag`, `MarkRead` (non-destructive) and `MoveToTrash`, `MoveToFolder`,
`ReportSpam`, `DeletePermanently` (destructive).
They are executed only during a sync-cycle run or `RunAsync` with `ExecuteServerActions` on an enabled account, never by
recompute, `Ensure` or `Simulate`. A message that a rule (or the user) marked read, moved to the Trash, to another folder
or reported as spam, with the operation `Confirmed` or `Pending`, is not announced by the notification of that cycle: it is
written to the notification ledger instead (the cache still lists it as unread until the next sync). For each matching
rule, in rule order:

1. `StopProcessing` of an earlier active match ends evaluation (a simulation rule's `StopProcessing` does not stop later
   rules; see the evaluator).
2. `AccountScope` and the account's `RuleIds` assignment decide which rules apply to the account.
3. **Simulation mode:** the action is recorded once in history as `Simulated` ("would do X", including the reason it would
   be blocked, for example `NotAuthorized`). Nothing is sent to the server.
4. **Active mode:** the account must be in `Manage` access mode (otherwise `Skipped: ReadOnlyAccount`). Exception:
   `MarkRead` on a POP3 account (no server read state) only sets the local read state in the cache, never contacts the
   server and therefore also runs in read-only mode (`Executed: LocalOnly`, once only like every action).
   Destructive actions additionally need `DestructiveActionsAuthorized` (`NotAuthorized`), must not be preceded by a
   `Protect` of an earlier matching rule (`Protected`), and only one destructive action per message is allowed
   (`ConflictingDestructiveAction`). When an earlier active rule that would protect the message, stop the processing or
   move the message itself could not be decided (its text is unavailable or its regular expression timed out), a
   destructive action is held back (`ProtectionUnknown`). If the reason is temporary (body budget, connection, a rule
   suspended because of other messages), the message is decided in the next cycle and nothing is recorded. A text whose
   download failed 5 times, and a message on which the expression itself timed out, are decided at once: held back. The hourly pass over messages already listed downloads
   no texts, so such an action stays held back there; "Apply rules to selected messages" downloads them.
   `DeletePermanently` and a reach wider than `New` need the authorization again and one more confirmation when the rule
   is saved or turned on.
5. **Per-cycle cap:** at most `general.maxDestructiveRuleActionsPerRun` (default 25, clamped 0–1000) destructive actions per
   account run. Over the cap, further destructive actions of the run are skipped (`DestructiveLimitReached`), a warning is
   recorded and the summary flags it. These skips are **not** written to the ledger, so a later run can execute them.
   Non-destructive actions are applied first and do not count.
   For messages already listed one cycle sends at most 100 non-destructive actions, and it sends nothing more after a
   failure that the next message may share (connection, sign-in, unknown outcome); the pass goes on after the next cycle. An action
   of a rule that is not possible in the account is left out until the next pass. One pass writes at most 200 history entries about actions that
   were only simulated or skipped.
6. **Once only:** each (rule ID, rule content hash, account, message, action) is executed at most once. The ledger entry is
   claimed *before* the operation is sent, so a crash leads to a missed action rather than a repeated one; re-sync,
   re-evaluation or restart never repeat it, and a ledger hit writes nothing to history again. Skips are recorded once per
   reason through the same ledger. `MarkRead`/`Flag` on a message that is already read/flagged is skipped as
   `AlreadyApplied` without contacting the server, and the skip consumes the action: when the user later marks the message
   unread or unflags it, the rule does not undo that. Editing a rule's conditions or actions changes its content hash and
   makes it eligible again; renaming, reordering or enabling/disabling does not.
   A message is identified twice: by its provider key and by a **content identity** (SHA-256 of Message-ID, sender address
   and subject, stored in the same ledger table under a synthetic message ID that starts with a control character). An
   IMAP message moved back from the Trash gets a new UID, and a server UIDVALIDITY reset gives every message a new key;
   the content identity is unchanged, so the rule does not act on it again (history: `Skipped: AlreadyProcessed`, once).
   Limits: a message without a Message-ID has no content identity (only the provider key protects it), and two
   deliveries with the same Message-ID, sender and subject count as one message for each rule.
7. Execution goes through `IMessageOperationService` (capability checks, POP3 deletion semantics including `Pending`,
   ambiguous outcomes, never expunging unrelated messages). Its outcome is recorded as `Executed`, `Skipped` (for example
   `PendingConfirmation`, `CapabilityMissing`) or `Failed` (sanitized category, never a server message).

Rules never start external programs (PopMan `Open`/`Print` are unsupported). The tunnel for ChatGPT Dots is started by the application, not by a rule.

### 4.1 Handing over to an agent

The optional rule property `agentHandoff` (`{ "targetId": ..., "includeText": true, "includeAttachments": true }`; the last two only when chosen) hands a matching message over to an agent
([ADR 0023](../adr/0023-handing-messages-to-agents.md)). It is not an action: it is not part of `actions`, and a rule may consist of it alone.

- Offered are only messages that a successful cycle reported as new, not those of an initial listing, a recompute or a run on demand.
  Messages of a failed cycle, or whose rules could not be processed, are offered after the next successful one. A message the account
  already had under another key (moved, back from the trash) is not offered.
- `agents::check` (Core) decides: main switch, active rule, known and reachable target, supported account, allowed account, allowed rule.
  It runs when the message is offered and again directly before it is sent. A skipped message is recorded with its reason.
  A permission given again in the meantime does not cover a message that already waits (`ConsentChanged`).
- `AgentHandoffService` (Application) works through the queue without a timer while nothing waits. The state `Sending` is stored before the
  target is contacted; a case found in this state after a restart, or whose target did not answer within 30 seconds, becomes `Unconfirmed` and is not repeated.
- A target that fetches the message itself (ChatGPT Dots, [ADR 0024](../adr/0024-chatgpt-dots.md), crate `mailmonitor-agents`) is only
  notified: the case is `Notified`, then `Read` when it was fetched, and is closed 30 minutes later. Every read checks all conditions again.
  Text and attachments are downloaded for the read and never stored (`HandoffReader`, `HandoffMessageParser`).
  Changed settings are applied by a task of their own, also while a message is being sent.
- "Apply rules to selected messages" hands over the messages the user confirmed (`RuleRunRequest::handoffs`, `offer_selected`): of any
  age, also again once the earlier case is closed, at most 30 at once. The permissions are checked as for new mail.
- In simulation the handover is only recorded (`Simulated`). The test in the rules window shows what would happen and the masked subject.
- `StopProcessing` and the account scope apply as for actions. `Protect` does not matter: nothing is changed in the mailbox.

## 5. Body and header conditions

- **Body (`RuleField.Body`, PopMan `Message`).** The body is fetched only when at least one enabled rule in scope for the
  account has a body condition, `ruleExecution.allowBodyFetchForRules` is `true`, the account is enabled, the run may
  download (a successful cycle, `Ensure` for messages a cancelled cycle did not process, or `RunAsync`; never a recompute,
  a failed cycle or `Simulate`), the provider supports raw MIME download, and the message's size is not known to exceed
  `maxBodyFetchBytes` (an unknown size is allowed: the download itself is bounded by `maxBodyFetchBytes`). It is downloaded through
  `IMailProvider.DownloadRawMessageAsync` (IMAP `BODY.PEEK[]`, POP3 `RETR`; neither changes the read state), limited to
  `maxBodyFetchBytes`, and reduced to at most `maxBodyTextChars` characters of plain text by the safe reader. At most
  `maxBodyFetchesPerCycle` bodies are fetched per run. Extracted text is kept only in a small in-memory cache (64 entries)
  and never written to disk. When the body is unavailable (switch off, too large, budget exhausted, download or extraction
  failure) the condition is *unknown*, the rule does not match on it, and a `BodyUnavailable` warning is recorded; the
  previous annotation of that message is kept rather than replaced by a weaker result.
- **Headers (`RuleField.Header`).** Only headers the provider already returns in `MessageSummary.Headers` can be matched.
  For IMAP/POP3 these are `MailKitProviderOptions.RuleHeaderNames` (From, Reply-To, Return-Path, To, Cc, Subject, Date,
  Message-ID, List-Id, Authentication-Results, Content-Type); Microsoft Graph and Gmail return their own selection. A
  header that is not present evaluates as unknown and does not match. PopMan's raw areas `Mail`, `Header` and `HTML`
  (whole source or whole header block) are not supported and are reported as unsupported by the converter.

## 6. Robustness

- Regex conditions run with a timeout; a timeout or invalid pattern produces a warning (`RegexTimeout`/invalid pattern),
  the condition is unknown, and processing continues. A rule that times out 3 times in one run is suspended for the rest
  of that run (it does not match, exactly like a timed-out condition; a warning says so), so a catastrophic pattern costs a
  bounded time per run (about 3 × patterns × the 100 ms timeout) instead of one timeout per message. When the suspended
  rule is an active rule with `Protect`, `StopProcessing` or an authorized destructive action, destructive actions of the rules below it are held back for the rest of the run (no ledger entry) and
  deferred to the next successful cycle for the messages that were not tried, because the rule might have protected them. The same breaker applies
  to `SimulateAsync`; the rules window's test run is cancelled when another rule is selected or the window closes.
- Body downloads: after the first provider failure (network, authentication, timeout) no further body is downloaded for
  that account in the same run, so a dead connection costs one connect timeout per run, not one per message.
- All work is bounded: 5000 messages per run, 2000 history entries per run, 100 warnings in a summary, batches of 200.
- An exception in one account's processing is logged with the category only; it does not affect other accounts, sync or
  notifications. Notifications fail open: if annotations cannot be read, messages are announced normally.

## 7. History and ledger

Handovers have their own history in the table `agent_handoffs` ([configuration.md §8.6](configuration.md)), shown in Settings > Handover to agents.

`rule_history` keeps at most 5000 entries and nothing older than 30 days (pruned on every append). Entries hold time, rule
ID and name, account, message key, action, outcome, a short reason code and the subject truncated to 120 characters.
Never bodies, addresses or server messages. `rule_action_ledger` keeps at most 200 000 keys and nothing older than 400
days. Both are removed with the account's cache data.

## 8. Import, export and PopMan text

- **JSON export** writes `{ "format": "rules-export", "version": 1, "exportedUtc": ..., "rules": [...] }`; each rule uses the
  settings.json representation.
- Neither export nor import of rules carries `agentHandoff` or a permission for it. The export of all settings
  ([configuration.md §7](configuration.md)) carries the choice, never the permission.
- **JSON import** (untrusted input): at most 4 MiB, 2000 rules, nesting depth 64, comments refused; newer versions refused.
  Missing properties take the model defaults. Every rule is made safe: server-changing rules are set to `Simulation`
  with `destructiveActionsAuthorized = false`; conflicting or empty IDs are replaced; unknown accounts are removed from the
  scope (a rule whose whole scope is unknown is disabled, so it never widens to all accounts); rules failing validation
  (for example an invalid regex or colour) are imported disabled; unreadable rules are skipped with a notice. Nothing is
  saved; the caller merges the result.
- **PopMan text** (`IRuleTextConverter.ConvertPopManRules`): the same parser and mapping as the PopMan import, at most
  `ImportLimits.MaxRulesBytes` characters, `Account="..."` matched against account display names, all rules in
  simulation without destructive authorization. Mapping: Read → MarkRead, NotNew → SuppressNotification,
  MarkForDelete → MarkForDeletion, Delete → MoveToTrash (a rule with both keeps only MoveToTrash), Color → Highlight, PrependSubject → AssignCategory, PlaySound → PlaySound (no path);
  Open/Print are unsupported.
