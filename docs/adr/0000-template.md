# ADR NNNN: Short title in the imperative or as a noun phrase

- **Status:** Proposed | Proposed — owner approval required | Accepted | Deprecated | Superseded by ADR NNNN (link to `NNNN-title.md`)
- **Date:** YYYY-MM-DD
- **Deciders:** project owner / maintainers (name the role, not a person, in public documents)
- **Related spec sections:** `Instructions.MD` §n
- **Related decisions:** dependency decision IDs (D1–D8 in [dependencies.md](../architecture/dependencies.md)), other ADRs

## Context

What forces are at play: requirements from `Instructions.MD` or the authentication amendment, verified facts from the
research documents, constraints from the existing code. State facts with their source. Mark anything not verified
against a primary source as **UNVERIFIED**.

## Decision

The decision in one or two sentences, then the binding rules that follow from it. Use "must" / "must not" for rules
that code review enforces.

## Consequences

- Positive consequences.
- Negative consequences and accepted risks.
- Follow-up work (with the phase in which it happens).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| ... | ... |

## References

- Relative links to the research and architecture documents that hold the evidence.
- Primary sources only where the research documents do not already cite them.

---

Conventions:

- File name: `NNNN-kebab-case-title.md`, numbered sequentially, never renumbered.
- An accepted ADR is not edited in substance. Write a new ADR that supersedes it and update the old one's status line.
- "Accepted" means the decision is in force and, where it concerns code, already reflected in the repository.
- "Proposed — owner approval required" means the text is the recommended decision, but it must not be treated as
  binding until the project owner approves it. Code may only depend on it where this is stated explicitly.
- Keep the ADR short. Detailed evidence belongs in the research documents; link to them.
