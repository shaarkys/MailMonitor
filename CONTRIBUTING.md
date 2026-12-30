# Contributing

Thank you for your interest in MailMonitor. The project is in beta. The rules below keep it secure and maintainable. The authoritative engineering rules are in [AGENTS.md](AGENTS.md); this file summarizes the contribution workflow and points to the details.

Everyone taking part is expected to follow the [Code of Conduct](CODE_OF_CONDUCT.md).

## Reporting problems and ideas

Use the forms under [New issue](https://github.com/shaarkys/MailMonitor/issues/new/choose): an issue report asks for the version, the steps, the sanitized report from the Diagnostics window and the relevant log lines. Issues are public. **Check logs, reports and pictures for sensitive information before you send them**, such as addresses, subjects, names in folder paths, passwords and keys. Security problems are reported privately ([SECURITY.md](SECURITY.md)).

## Before you start

1. Read the [README](README.md), the relevant sections of the specification [Instructions.MD](Instructions.MD), and the design documents under [docs/](docs/).
2. Check [docs/implementation-status.md](docs/implementation-status.md) and [docs/backlog.md](docs/backlog.md). Pick a backlog item, or describe the problem you want to solve.
3. For larger changes, agree on the approach first. Write an ADR if the change makes an architectural or dependency decision (see below).
4. Set up your environment as described in [docs/development.md](docs/development.md).

## Workflow


1. Create a topic branch from the default branch.
2. Make small, focused commits. One logical change per commit, with a message that explains *why*.
3. Run the checks locally (commands below).
4. Update documentation, the implementation status, the backlog and the changelog in the same change.
5. Open a pull request that describes the change, how it was tested, and any security impact.
6. At least one maintainer review is required. Changes to authentication, secret storage, transport security, parsing of untrusted input or destructive mail operations need a security-focused review against the [threat model](docs/security/threat-model.md).

CI runs these checks for every pull request. Only the maintainer publishes releases ([docs/deployment/releasing.md](docs/deployment/releasing.md)).

## Coding standards

See [AGENTS.md](AGENTS.md) §2 to §5 for the full rules. In short:

- Respect the dependency direction. The `core` crate has no UI, database, network or platform dependencies.
- Never block the UI thread. Cancellation, timeouts and bounded retries for everything that uses the network.
- No warnings from `cargo clippy`, formatted with `cargo fmt`. `unsafe` only for calls into Windows, with a `SAFETY` comment.
- Parameterized SQL only. Versioned settings and schemas; data of published versions must keep working.
- No secrets in settings, logs, SQLite, error messages or source. Fail closed when no secure store is available. No plaintext mail transports.
- Texts for users in both resource files (English and Czech).
- New crates need an entry in [docs/architecture/dependencies.md](docs/architecture/dependencies.md) and, when material, an ADR.

## Tests

- Tests must be deterministic and must not use the network or real accounts.
- Cover failure paths, not only the happy path: invalid input, cancellation, timeouts, provider errors, ambiguous outcomes, read-only rejection, cross-account isolation, and secret-leak checks where relevant.
- Commands, in the folder `rust`:

  ```shell
  cargo fmt --all --check
  cargo clippy --workspace --all-targets -- -D warnings
  cargo test --workspace
  ```

## No real user data

- Fixtures and examples must be **synthetic**. Use reserved domains such as `example.com`, `example.net`, `example.org` and `.invalid`.
- Never commit real PopMan configuration files (`PopMan.ini`, `Rules.txt`, black or white lists), real email addresses, message content, passwords, tokens or OAuth client secrets.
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

The project is licensed under the [MIT License](LICENSE). By submitting a contribution you agree that it is distributed under the same license. Contribute only code you wrote yourself and have the right to contribute, and never copy code from projects with incompatible or unknown licenses.
