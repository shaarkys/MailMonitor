# ADR 0008: Typed HTTP clients for Microsoft Graph and the Gmail API

- **Status:** Accepted (decision D8; Graph SDK rejection per dependencies §4.4)
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §4 ("Microsoft Graph SDK or a typed HTTP client"; "official Google libraries or a well-maintained standards-compliant implementation"; `IHttpClientFactory`), §9 (throttling, Retry-After)
- **Related decisions:** D8 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); [ADR 0006](0006-authentication-architecture.md)

## Context

The application needs a small subset of each API: Graph `mailFolders`, `messages/delta`, message get, `$value`, move,
PATCH, `reportMessage`, `$batch`; Gmail `profile`, `messages.list/get/modify/trash/untrash`, `history.list`,
`labels.list`, batch.

Verified facts ([dependencies.md §2.4, §4, §4.4](../architecture/dependencies.md#24-provider-http-apis)):

- `Microsoft.Graph` 6.12.0 is a 55.9 MB package that pulls `Microsoft.Graph.Core` and seven Kiota packages. Kiota's
  redirect handler already had a header-leak advisory (CVE-2026-44503, fixed).
- `Google.Apis.Gmail.v1` is current and Apache-2.0, but brings its own HTTP stack, `Google.Apis.Core` with
  Newtonsoft.Json, and `System.Management` transitively; it is not trim-annotated.
- Both APIs are stable JSON over HTTPS; System.Text.Json source-generated contexts cover the DTOs.

## Decision

1. Graph and Gmail providers use **typed `HttpClient` classes** registered through `IHttpClientFactory`
   (`Microsoft.Extensions.Http`), with DTOs serialized by System.Text.Json source generation.
2. Resilience uses **`Microsoft.Extensions.Http.Resilience`** (version pinned in `Directory.Packages.props`): bounded
   retries with exponential backoff and jitter for transient failures (`408`, `429`, `5xx`, network), honouring
   `Retry-After`, per-attempt and total timeouts. Retries apply to idempotent requests only; destructive requests
   (move, trash, delete, report spam) are never retried automatically when the outcome is unknown
   ([ADR 0003](0003-provider-contract-and-message-identity.md)).
3. Bearer tokens are attached by a delegating handler that enforces the **token-audience guard**: the request host must
   be in the `AllowedHosts` of the token's `OAuthResource` (Graph: `graph.microsoft.com`; Gmail API:
   `gmail.googleapis.com`). Automatic redirects are disabled for authenticated requests to foreign hosts.
4. `Google.Apis.Gmail.v1` and `Microsoft.Graph` are **not** referenced. Adding either needs a new ADR.

## Consequences

- Small dependency surface, explicit control over headers (`Prefer: IdType="ImmutableId"`), redirects and token
  attachment.
- The application owns DTOs, paging and batch handling for the endpoints it uses; contract tests with recorded
  responses are required ([ADR 0010](0010-testing-strategy.md)).
- One resilience pipeline and one audience guard serve both providers.
- The version of `Microsoft.Extensions.Http.Resilience` must keep a `net10.0` dependency group that requires only
  10.0.x runtime packages (decision D1).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Microsoft Graph SDK 6.x | Package size, Kiota dependency chain, less explicit token/redirect control ([dependencies.md §4.4](../architecture/dependencies.md#44-graph-sdk-vs-typed-client-detail)). |
| `Google.Apis.Gmail.v1` | Separate HTTP stack outside `IHttpClientFactory`, Newtonsoft.Json and `System.Management` transitively, no trim annotations. |
| Hand-written retry loops | Duplicates solved concerns; the resilience package honours `Retry-After` and is bounded. |

## References

- [Technology and dependency assessment](../architecture/dependencies.md)
- [Microsoft Graph provider](../providers/microsoft-graph.md), [Gmail provider](../providers/gmail.md)
- [Authentication overview §6](../authentication/overview.md#6-token-audience-guard)
