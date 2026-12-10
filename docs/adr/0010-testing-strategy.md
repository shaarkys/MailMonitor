# ADR 0010: Testing strategy

- **Status:** Accepted (decision D6, with the headless-UI caveat below still to be confirmed)
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §18 (unit, provider/integration, security and UI tests), §20
- **Related decisions:** D6 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); [ADR 0003](0003-provider-contract-and-message-identity.md)

## Context

The specification requires automated tests for all critical functionality, including failure paths (expired tokens,
throttling, invalid cursors, UIDVALIDITY changes, POP3 deletion commit failures, ambiguous deletes, cross-account
isolation), security tests (TLS failures, OAuth state mismatch, log redaction, malicious input) and UI tests. Real
production mailboxes must never be used for unattended destructive tests.

Verified facts ([dependencies.md §2.9](../architecture/dependencies.md#29-testing)): xunit.v3 4.0.4 runs on
Microsoft.Testing.Platform (MTP) v2; xunit v2 is deprecated; Moq is rejected (SponsorLink incident); NSubstitute 6.2.0
is BSD-3-Clause; `FakeTimeProvider` has no runtime dependencies; GreenMail (Docker) provides IMAP/POP3/SMTP with
STARTTLS; `Avalonia.Headless.XUnit` 12.2.1 is built against xunit.v3 3.2.2 extensibility.

## Decision

1. **Framework:** xunit.v3 (4.0.4) test projects as **self-hosted executables on Microsoft.Testing.Platform**;
   `global.json` sets `"test": { "runner": "Microsoft.Testing.Platform" }`. No `Microsoft.NET.Test.Sdk`/VSTest.
   Run with `dotnet test --project <csproj>` or `dotnet run --project <csproj>`.
2. **Mocking:** NSubstitute. **Moq is not used.**
3. **Time:** all production code takes an injected `TimeProvider`; tests use `FakeTimeProvider` for poll schedules,
   backoff, token expiry, retention and do-not-disturb windows. No `Thread.Sleep`/real delays in unit tests.
4. **Protocol tests:** IMAP/POP3 providers are unit-tested against **scripted protocol transcripts** (a fake stream
   replaying recorded server dialogues), including UID/UIDVALIDITY and UIDL edge cases, STARTTLS stripping, `-ERR`
   on DELE, dropped QUIT. Graph/Gmail providers are tested with recorded HTTP responses through a fake
   `HttpMessageHandler` (pagination, 410/404 cursor expiry, 429 with `Retry-After`, partial batch failures).
5. **Integration:** GreenMail in Docker via Testcontainers (`ContainerBuilder`) for end-to-end IMAP/POP3 tests in CI
   on Linux runners. Real-provider validation only with dedicated test accounts and never unattended destructive.
6. **UI:** `Avalonia.Headless.XUnit` in `MailMonitor.Desktop.Tests`. D6 caveat: compatibility of the headless package
   (built against xunit.v3 3.2.2 extensibility) with xunit.v3 4.x is **UNVERIFIED**; if it fails, the UI test project
   alone pins `xunit.v3.mtp-v2` 3.2.2 as described in D6.
7. **Mock provider:** `MailMonitor.Providers.Mock` gives deterministic synthetic accounts and messages for application,
   cache and UI tests without network or registrations.
8. **Fixtures are synthetic.** No real user configuration, real addresses or real tokens in the repository. Log
   redaction is tested with canary secrets.
9. Every test project builds with the same analyzer and warnings-as-errors settings as production code (test-specific
   `NoWarn` entries in `Directory.Build.props` only for naming and `ConfigureAwait` rules).

## Consequences

- Tests are fast and deterministic; time-dependent behaviour is testable without waiting.
- Transcript fixtures must be maintained when providers change command sequences.
- GreenMail tests need Docker; they run in CI, and locally only when Docker is available.
- Coverage collection must use an MTP v2–compatible extension.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| xunit v2 / VSTest | Deprecated / not needed with MTP. |
| Moq | Trust incident (GHSA-6r78-m64m-qwcf). |
| FluentAssertions 8 | Commercial license; plain `Assert` is sufficient. |
| Live mail servers in unit tests | Non-deterministic, needs credentials, risks real mailboxes. |

## References

- [Technology and dependency assessment §2.9, §5 (D6)](../architecture/dependencies.md)
- [Threat model §5 test traceability](../security/threat-model.md)
- [Provider contract §8 — testing expectations](../architecture/provider-contract.md#8-testing-expectations-for-new-providers)
