# ADR 0012: Settings import policy

- **Status:** Accepted
- **Date:** 2026-12-09, shortened 2026-12-24

## Context

Users coming from PopMan or Thunderbird want to keep their accounts and rules. Import files are untrusted input, and stored passwords and sign-in
tokens belong to the other application.

## Decision

1. **Independent implementation.** MailMonitor contains no code, artwork, texts or OAuth registrations of other mail programs.
2. **One-way and read-only.** The other program's files and registry keys are never changed.
3. **Settings only.** Passwords and tokens are never decoded or imported. The import records only whether a password was saved.
   Imported accounts need a new password or sign-in.
4. **No plaintext protocols.** Unencrypted accounts are imported with encryption required ([ADR 0016](0016-no-plaintext-protocols.md)).
5. **Rules start safe.** Imported rules are in simulation, without authorization for destructive actions. "Delete" becomes move to Trash.
   Actions that run programs are not supported.
6. **Differences are shown, never silent.** The preview lists everything that is changed or left out.
7. **Integrity.** One atomic save per import, the source must be unchanged since the preview, and repeated imports are detected. Reports contain no secrets.

## Consequences

Users enter their passwords again. Some accounts that worked without encryption may fail until the server supports it; the preview says so.

## References

- [Importing from PopMan](../migration/popman.md)
- [Importing from Thunderbird](../migration/thunderbird.md)
