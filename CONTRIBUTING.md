# Contributing

Thank you for your interest in MailMonitor (provisional name). The project is pre-alpha. The rules below keep it secure and maintainable. The authoritative engineering rules are in [AGENTS.md](AGENTS.md); this file summarizes the contribution workflow and points to the details.

## Before you start

1. Read the [README](README.md), the relevant sections of the specification [Instructions.MD](Instructions.MD), and the research under [docs/](docs/).
2. Check [docs/implementation-status.md](docs/implementation-status.md) and [docs/backlog.md](docs/backlog.md). Pick a backlog item, or describe the problem you want to solve.
3. For larger changes, agree on the approach first. Write an ADR if the change makes an architectural or dependency decision (see below).
4. Set up your environment as described in [docs/development.md](docs/development.md).

## Workflow

The project has no Git repository yet. Once one exists, the intended workflow is:

1. Create a topic branch from the default branch.
2. Make small, focused commits. One logical change per commit, with a message that explains *why*.
3. Build with zero warnings and run all tests locally (commands below).
4. Update documentation, the implementation status, the backlog and the changelog in the same change.
5. Open a pull request that describes the change, how it was tested, and any security impact.
6. At least one maintainer review is required. Changes to authentication, secret storage, transport security, parsing of untrusted input or destructive mail operations need a security-focused review against the [threat model](docs/security/threat-model.md).

Until Git is set up, coordinate changes with the project owner directly. If you create the repository, initialize it with the current tree as the first commit and keep the existing [.gitignore](.gitignore).

## Coding standards

See [AGENTS.md](AGENTS.md) §2 to §5 for the full rules. In short:

- Respect the dependency direction. `MailMonitor.Core` has no UI, database, network or platform dependencies.
- Async APIs with `CancellationToken`, `ConfigureAwait(false)` in libraries, never block on async code.
- Inject `TimeProvider` for time and delays.
- Zero warnings (warnings are errors). Suppress analyzer findings only with a narrow, justified suppression.
- Parameterized SQL only. Versioned configuration and schemas.
- No secrets in configuration, logs, SQLite, exceptions or source. Fail closed when no secure store is available. No plaintext mail transports.
- User-facing strings in localization resources (English and Czech).
- Central package management: versions live only in `Directory.Packages.props`. New packages need an entry in [docs/architecture/dependencies.md](docs/architecture/dependencies.md) and, when material, an ADR.

## Tests

- Use xUnit v3 with NSubstitute and `FakeTimeProvider`. Tests must be deterministic and must not use the network or real accounts.
- Cover failure paths, not only the happy path: invalid input, cancellation, timeouts, provider errors, ambiguous outcomes, read-only rejection, cross-account isolation, and secret-leak checks where relevant.
- Commands:

  ```shell
  dotnet build MailMonitor.slnx
  dotnet test --solution MailMonitor.slnx
  ```

## No real user data

- Fixtures and examples must be **synthetic**. Use reserved domains such as `example.com`, `example.net`, `example.org` and `.invalid`.
- Never commit real PopMan configuration files (`PopMan.ini`, `Rules.txt`, black or white lists), real email addresses, message content, passwords, tokens or OAuth client secrets.
- PopMan fixtures that must come from a genuine PopMan installation are generated only by a maintainer on a disposable machine with throwaway test accounts, as described in [docs/migration/popman.md](docs/migration/popman.md) §10.
- Do not paste real logs into issues without checking them for personal data first.

## Documentation

- Keep docs in sync with the code in the same change.
- Update [docs/implementation-status.md](docs/implementation-status.md) and [docs/backlog.md](docs/backlog.md) when a feature changes state.
- Add an entry under `[Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for user-visible changes.
- Mark facts you could not verify as **UNVERIFIED**. Do not claim support for a platform or provider without testing it.

## Architecture Decision Records (ADRs)

Record decisions that are hard to reverse or that affect several components: new dependencies with runtime, security or license impact, project structure, storage formats, authentication approach, packaging and update technology.

- Location: `docs/adr/`, one file per decision, named `NNNN-short-title.md` (for example `0001-message-list-control.md`).
- Content: status (proposed, accepted, superseded), context, decision, alternatives considered, consequences, and links to sources.
- An accepted ADR is not edited to change its meaning. Write a new ADR that supersedes it.
- Open decisions from the research (D1 to D8 and others) are tracked in [docs/backlog.md](docs/backlog.md). Their resolution should be recorded as ADRs.

## Security issues

Do not report vulnerabilities in public issues. Follow [SECURITY.md](SECURITY.md).

## Licensing of contributions

The project license is **not chosen yet** (see the README). Whether contributions will require a Developer Certificate of Origin (DCO) sign-off or a Contributor License Agreement (CLA) is also **undecided** and needs the project owner's approval. Until then, contribute only code you wrote yourself and have the right to contribute, and never copy code from PopMan or from projects with incompatible or unknown licenses.
