# ADR 0011: Logging and redaction

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §15 (diagnostics and logging, never-log list, redaction at the source)
- **Related decisions:** [ADR 0001](0001-technology-stack.md)

## Context

The specification requires structured logging with configurable levels and rotating files, a sanitized diagnostic
export, and forbids logging passwords, authorization codes, tokens, authorization headers, cookies, raw authentication
exchanges, bodies, attachments, sensitive URL parameters and real e-mail addresses (unless explicitly enabled for a
diagnostic purpose). Secrets must be redacted at the source, not after writing.

## Decision

1. **API:** all libraries log through `Microsoft.Extensions.Logging` (`ILogger<T>`), with message templates and
   structured properties. No library references Serilog.
2. **Sink:** Serilog with `Serilog.Sinks.File` (rolling by size and day, retained-file limit) is configured only by the
   logging setup in `MailMonitor.Infrastructure` and wired by the Desktop composition root. Log files are written to
   the per-user log directory ([configuration.md §2](../architecture/configuration.md#2-file-locations)).
3. **Redaction before write, in two layers:**
   - *At the source:* code never passes secrets or bodies to a logger. Types that hold secrets override `ToString()`
     with a redacted form (`AccessToken` prints `value=[REDACTED]`); `SecretReference` is a non-secret handle and is
     safe to log; exception messages for providers, secret store and token acquisition are sanitized by contract
     (`MailProviderException`, `SecretStoreException`, `TokenAcquisitionException`).
   - *In the pipeline:* a redaction step (in `MailMonitor.Security`) runs before any sink and masks known secret
     patterns (bearer tokens, `Authorization` headers, `code=`/`access_token=`/`refresh_token=`/`client_secret=`
     parameters, SASL XOAUTH2 payloads, password fields) in rendered messages and properties.
4. **E-mail masking by default:** addresses in log output are masked (for example `j***@example.com`); full addresses
   are logged only when the user explicitly enables a time-limited diagnostic mode. Subjects and bodies are never
   logged.
5. **What is logged:** startup/shutdown, application version, OS and architecture, account connection state changes,
   sync duration and message counts, rule execution summaries, authentication error categories, throttling, cache and
   configuration migrations, import results, sanitized exceptions. Accounts are identified by `AccountId`, not address.
6. MailKit protocol logging (`ProtocolLogger`) is never enabled in Release builds. If a developer enables it, it must
   go through a redacting logger and is still forbidden for authentication commands.
7. Redaction is covered by tests that log canary secrets and assert they never reach a sink.
8. **No unredacted side channels.** No `Debug`/`Trace` logger provider and no Avalonia `LogToTrace`: both write to
   `OutputDebugString`/`Trace`, which any debugger or DebugView on the machine can read without redaction. Avalonia's
   internal diagnostics are routed through `AvaloniaLogSink` (Desktop) into the same redacting Serilog file sink, at
   level Warning and above, and only with the area, the constant message template and the source type; Avalonia's
   property values (binding values, which can contain subjects or addresses) are dropped.

## Consequences

- Diagnostic exports can be attached to bug reports without leaking credentials or mailbox content.
- Masked addresses make some support cases harder; the explicit diagnostic mode covers them.
- Pattern-based redaction is a safety net, not the primary control; the primary control is not logging secrets.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Serilog API throughout | Couples every library to one logging framework; MEL is the spec-mandated abstraction. |
| NReco.Logging.File / custom rolling writer | Smaller ecosystem / re-implements rotation and concurrency. |
| Redacting log files after writing | Forbidden by spec §15 ("redact at the source"). |

## References

- [Technology and dependency assessment §2.5, §3](../architecture/dependencies.md)
- [OAuth and transport security checklist §7](../security/oauth-security-checklist.md)
- [Threat model](../security/threat-model.md)
- Code: `src/MailMonitor.Core/Authentication/AccessToken.cs`, `src/MailMonitor.Core/Providers/MailProviderException.cs`
