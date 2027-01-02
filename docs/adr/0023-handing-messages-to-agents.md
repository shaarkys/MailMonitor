# ADR 0023: Handing selected messages over to agents

- **Status:** Accepted (owner, 2026-12-30). Implemented; the first target is ChatGPT Dots ([ADR 0024](0024-chatgpt-dots.md))
- **Date:** 2026-12-30; text and attachments added 2026-12-31, selected messages added 2027-01-02 (owner)
- **Related:** [Instructions.MD](../../Instructions.MD) §8.5 and §19, [Rule execution](../architecture/rules.md), [Privacy](../privacy.md)

## Context

The owner wants a new message to start an action that the user prepared in an agent (ChatGPT Dots, Claude or an own automation), chosen by
rules and accounts. The specification excluded AI-based processing of email.

## Decision

The specification gets one exception: a rule may hand a **new** message over to a target the user chose. The application itself still
contains no AI, never writes or sends mail for an agent, and gives an agent no access to the mailbox.

1. **Off by default.** Without the main switch nothing is stored, checked or sent.
2. **Two consents.** The account and the rule must both be allowed. A consent is a hash of what was agreed to. It ends when the rule's
   conditions, actions, mode or accounts, the target, or the server, user or sign-in of the account change. A name, order or color does
   not matter. A copied, imported or exported rule has no consent, and settings restored from the backup file have none either.
3. **Checked twice:** when the message arrives and again immediately before it is sent. Withdrawing a consent cancels what still waits,
   also when it is given again, the main switch is turned off and on, or a changed rule is allowed: a waiting message belongs to the consents
   it was queued with.
4. **Little data:** name and address of the sender, subject and time of receipt. Codes and passwords recognized in the subject are masked;
   that cannot be complete. **Text and attachments** are passed only when the user chose them for the rule, each separately (owner, 2026-12-31).
   The choice is part of the consent, so a change ends it. The text is plain and masked like the subject; attachments are passed
   unchanged. HTML and other messages are never passed.
5. **New messages only:** found by a successful synchronization, not by the first listing of a folder, not by a re-evaluation or a run on
   demand, and not older than 7 days. A message the account already had under another key (moved between folders, back from the trash) is not new.
   This has two limits: a message to yourself is not handed over when its copy in the monitored Sent folder was found first, and a cache
   retention shorter than 7 days forgets moved messages sooner.
   **Exception (owner, 2027-01-02):** "Apply rules to selected messages" also hands over messages that the user selected, of any age, after
   a question that names the agent and the number of messages. Both consents are needed as before, and at most 30 are handed over at once.
6. **At most once.** A message is handed over once per rule, also when it returns under another key. The state "sending" is stored before
   sending. When the result is unknown (time limit, crash) it is reported as unconfirmed and never repeated. Only a target that certainly did
   not receive the message is tried again, for at most 24 hours. A target that is only notified and fetches the message may be notified repeatedly.
   Messages that the user selected may be handed over again, but not while the agent can still read the earlier case.
7. **Limits:** 30 messages per target and hour (more wait), at most 200 waiting.
8. **No Google sign-in.** Google's Limited Use policy restricts passing on data. Accounts with OAuth are therefore accepted only when they
   sign in at Microsoft; every other OAuth account is refused. Gmail with an app password is allowed (owner, 2026-12-30): the user decides,
   and no Google API is used.
9. **Storage:** the passed data is in the local database only while the message waits, or while a notified agent can still read it, and is deleted when it was sent, failed, was cancelled
   or expired. Text and attachments are never stored: they are downloaded when the agent reads the message. The history keeps time, rule, account, target and result for 30 days, never the content.

Rules still never start programs (§8.5). The application itself starts one program for this, the tunnel that the user chose ([ADR 0024](0024-chatgpt-dots.md)).

## Consequences

- The choice is an own optional property of the rule and not a new kind of action: an earlier version refuses a settings file with an unknown
  kind of action, but ignores an unknown property. Going back to an earlier version therefore only loses the choice.
- The message cache gets schema version 5. An earlier version moves a newer cache aside and fills a new one from the server.
- A new target needs an implementation of `HandoffTargetAdapter`, its entry in [Privacy](../privacy.md) and a review of its security.
- Dots read a message after they were notified. How long it stays readable is decided in [ADR 0024](0024-chatgpt-dots.md).
