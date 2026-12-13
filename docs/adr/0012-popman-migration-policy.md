# ADR 0012: PopMan migration policy

- **Status:** Accepted for items 1–7; **Proposed — owner approval required** for item 8 (password migration remains deferred pending this ADR's approval, a legal review and fixture verification)
- **Date:** 2026-12-09
- **Implementation note (2026-12-13):** The settings import for items 2 to 7 is implemented for PopMan and, with
  the same defaults, for Thunderbird. It imports no passwords: `Pass` is checked for presence only, and Thunderbird's
  `logins.json` and `key4.db` are never opened. Plaintext is upgraded to STARTTLS required, with an implicit-TLS
  alternative. Rules are imported in simulation, and delete becomes move to Trash. Duplicates can be skipped or
  added as new; merge and replace are not implemented. Verified with synthetic fixtures only. See
  [popman.md §11](../migration/popman.md#11-implementation-notes-2026-12-13) and
  [thunderbird.md](../migration/thunderbird.md). Item 8 is still not implemented.
- **Related spec sections:** `Instructions.MD` §2 (licensing, no reuse of assets or registrations), §11 (password migration), §12 (PopMan compatibility and migration), §8.5 (imported destructive rules)

## Context

PopMan's source code is licensed **GPL-2.0-or-later** ([popman-analysis.md §7](../research/popman-analysis.md#7-licensing-assessment-facts-not-legal-advice)).
PopMan 1.3.18 stores settings in `PopMan.ini` (portable) or `HKCU\Software\PopMan` (installed), rules in `Rules.txt`
and sender lists in `BlackList.dat`/`WhiteList.dat`. Stored passwords are reversible XOR+Base64 obfuscation with a key
hard-coded in PopMan; for Gmail OAuth accounts the stored value is a refresh token issued to PopMan's own Google
client. The mechanism is known from source only and has not been verified against the real binary's output
([popman.md §8](../migration/popman.md#8-credential-policy)).

## Decision

1. **Clean room.** PopMan source is used only to learn file formats and rule syntax as interoperability facts. No
   PopMan code, resources, icons, help text or translations are copied, translated or paraphrased into MailMonitor. No
   PopMan binary or plugin is redistributed or loaded. PopMan's OAuth client ID and secret are never extracted, recorded
   or used.
2. **One-way, read-only import.** Source files are opened read-only and the registry with `KEY_READ`; nothing in the
   PopMan installation is modified. Normal operation never depends on `PopMan.ini`.
3. **Settings-only by default.** Account names, servers, ports, protocols, usernames, addresses, intervals,
   notification preferences, ordering and rules are imported; every imported account starts with "credentials
   required". Microsoft and Google accounts require a fresh OAuth authorization through MailMonitor's own registrations;
   legacy tokens are never reused.
4. **No plaintext protocols.** PopMan `POP3` accounts (plaintext, typically port 110) are imported as POP3 with
   **STLS required** (`TransportSecurity.StartTlsRequired`) on the same port, marked "security upgraded — connection
   test required"; an upgrade to implicit TLS on 995 is offered. Plaintext IMAP plugin accounts are imported with
   STARTTLS required. APOP is not offered.
5. **Rules and lists start safe.** Imported rules are created in `RuleExecutionMode.Simulation` with
   `DestructiveActionsAuthorized = false`. The **black list** becomes sender rules with a **move-to-Trash** action in
   simulation mode (PopMan deleted immediately; the report says so). The white list becomes a protect rule
   (`RuleActionKind.Protect`).
6. **Semantic mappings that differ are reported, never silent.** `PrependSubject(t)` becomes a **local category**
   (`RuleActionKind.AssignCategory`); the subject is never modified on the server. `Open(...)` and `Print` actions are
   **unsupported** (spec forbids executing programs); rules containing them are imported disabled with the original text
   attached. PopMan's local `Read` action is not mapped to a server flag without confirmation.
7. **Integrity.** Repeatable import with duplicate detection (skip by default, merge or explicit replace), source
   hashes in a migration report without secrets, rollback of incomplete imports, no copies of password-bearing files.
8. **(Proposed — owner approval required) Password migration is deferred.** It may be implemented for generic
   POP3/IMAP accounts only when all of the following hold: this ADR (or a successor) is approved by the project owner;
   the decoding is verified against synthetic fixtures produced by a genuine PopMan 1.3.18 installation; a legal review
   is complete; the user opts in per account; the decoded secret goes directly into `ISecretStore` and is never shown,
   logged or persisted elsewhere; values beginning with `OAUTH2:` are refused. Until then the importer only records
   whether a password was saved (non-empty), without decoding it.

## Consequences

- Users re-enter passwords or re-authorize after migration; this is the safe default the specification requires.
- Some PopMan accounts that worked over plaintext may fail until the server's STLS/TLS support is confirmed; the report
  explains this.
- The final application license must still be selected with the knowledge that no PopMan code is incorporated
  (spec §19); a legal review of interoperability facts and the "imports PopMan settings" wording is pending.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Reuse PopMan code (GPL) | Would force GPL on the whole application and contradicts the clean-room decision. |
| Import plaintext POP3 as plaintext | Violates spec §10 ("never fall back silently to unencrypted connections"). |
| Import passwords by default | Mechanism unverified; spec §12 requires settings-only default. |
| Reuse PopMan's Gmail refresh tokens | Issued to PopMan's client; forbidden by spec §12 and the amendment. |

## References

- [PopMan migration design](../migration/popman.md)
- [Compatibility matrix](../migration/compatibility-matrix.md)
- [PopMan functional analysis and licensing](../research/popman-analysis.md)
- [Feature parity matrix](../research/feature-parity-matrix.md)
