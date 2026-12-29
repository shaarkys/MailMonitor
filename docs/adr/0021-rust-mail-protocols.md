# ADR 0021: Mail protocols in the Rust version

- **Status:** Accepted (owner, 2026-12-29), implemented on the branch
- **Date:** 2026-12-29
- **Related:** `AGENTS.md` §4 (no own protocol code where an established library exists), [provider contract](../architecture/provider-contract.md)

## Context

The source of the candidate libraries was checked against the safety rules of this application.

| Library | Finding |
|---|---|
| async-imap 0.12 | Buffers up to 512 MiB for one answer; writes the raw protocol including credentials to the log at trace level; has no `VANISHED`/QRESYNC; **drops the `COPYUID` answer**. Without it nobody can tell which messages a move really copied. |
| async-pop 1.1.3 | Does not notice the end of the stream; can panic on server input; **hides whether the server accepted `QUIT`**. That answer decides whether messages were deleted. |

Both gaps concern the deletion of mail, so wrapping the libraries would not help.

## Decision

A small connection layer in `mailmonitor-providers` with limits for lines, literals and answers, and explicit command sequences. The
difficult parts stay with established libraries: `imap-proto` parses IMAP answers, `mail-parser` decodes messages and headers, `rustls`
does TLS, `ring` the cryptography of SCRAM. Nothing sent or received is ever logged.

Rules that every change must keep:

- No plain `EXPUNGE`, only `UID EXPUNGE` of the selected messages. Without MOVE and UIDPLUS nothing is moved.
- After `COPY` only messages confirmed by a readable `COPYUID` are removed from the source folder.
- UIDVALIDITY is compared after `SELECT`; a changed or missing value stops the operation.
- POP3 maps UIDL again in the deleting session. A deletion counts as confirmed only when a new session no longer lists the message.
- A write command is never repeated after a lost connection; the result is then *ambiguous*.
- TLS 1.2 or newer before any credential. Data received before the TLS handshake is refused. Certificates are checked against the
  system store including online revocation; an unknown revocation status fails, as in the .NET version.

## Consequences

- This is an exception to the rule in `AGENTS.md` §4, approved by the owner on 2026-12-29 for the Rust version.
- Protocol changes need tests against the loopback servers in `rust/crates/providers/tests`, including lost connections.
- Real servers have not been tested yet.
