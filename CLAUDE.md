# CLAUDE.md

Follow [AGENTS.md](AGENTS.md) (authoritative). This file only adds Claude Code workflow hints. If anything here seems to conflict with AGENTS.md, AGENTS.md wins.

## Workflow hints

- Start each session by reading `docs/implementation-status.md` and `docs/backlog.md`, then the spec sections and `docs/` research relevant to the task.
- Read the contract files in `src/MailMonitor.Core/` and `src/MailMonitor.Application/Abstractions/` before implementing against them. Their XML docs define the semantics.
- Use the Grep, Glob and Read tools for searching and reading files instead of shell `grep`, `find` or `cat`.
- The OS locale may be non-English. Set `DOTNET_CLI_UI_LANGUAGE=en` and `DOTNET_NOLOGO=1` before running `dotnet` so output is parseable.
- If `dotnet` is not on `PATH`, look for a user-local SDK (Windows: `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`). See `docs/development.md`.
- When subagents or parallel sessions build at the same time, give each one its own `--artifacts-path` (AGENTS.md §7).
- Prefer small, reviewable increments. Build and run the relevant tests after each one, and report real command output, not expectations.
- Report results honestly: list what was built, what was run with its actual outcome, and what is incomplete or unverified.
- Do not run `git` write commands unless the user asks for them in this session.
- Do not write summary or report `.md` files unless asked; put results in the reply. Persistent project status belongs in `docs/implementation-status.md`.
