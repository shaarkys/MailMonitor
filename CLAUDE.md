# CLAUDE.md

Follow [AGENTS.md](AGENTS.md) (authoritative). This file only adds Claude Code workflow hints. If anything here seems to conflict with AGENTS.md, AGENTS.md wins.

## Workflow hints

- Start each session by reading `docs/implementation-status.md` and `docs/backlog.md`, then the spec sections and `docs/` research relevant to the task.
- Read the contracts in `rust/crates/core/src/` and [rust/CONTRACT.md](rust/CONTRACT.md) before implementing against them.
- Use the Grep, Glob and Read tools for searching and reading files instead of shell `grep`, `find` or `cat`.
- If `cargo` is not on `PATH`, use `%USERPROFILE%\.cargo\bin\cargo.exe`.
- The .NET SDK is needed only for packaging (`build/Build-Installer.ps1`). The scripts also find a user-local SDK.
- When subagents or parallel sessions build at the same time, give each one its own `--target-dir` (AGENTS.md §7).
- Prefer small, reviewable increments. Build and run the relevant tests after each one, and report real command output, not expectations.
- Report results honestly: list what was built, what was run with its actual outcome, and what is incomplete or unverified.
- Do not run `git` write commands unless the user asks for them in this session.
- Do not write summary or report `.md` files unless asked; put results in the reply. Persistent project status belongs in `docs/implementation-status.md`.
