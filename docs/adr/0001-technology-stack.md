# ADR 0001: Technology stack

- **Status:** Accepted
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §4 (preferred stack), §16 (distribution), §20 (stable dependencies only)
- **Related decisions:** D1 (Microsoft.Extensions train) in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required); ADR [0008](0008-typed-http-clients-for-graph-and-gmail.md), [0009](0009-message-list-control.md), [0010](0010-testing-strategy.md), [0011](0011-logging-and-redaction.md)

## Context

The specification prefers C#, .NET 10 LTS or newer LTS, Avalonia, MVVM with CommunityToolkit.Mvvm, MailKit/MimeKit,
MSAL.NET, Microsoft.Data.Sqlite, System.Text.Json and the Microsoft.Extensions hosting/DI/logging stack, and requires
stable releases, central package management and an SDK pinned with `global.json`.

Verified facts (2026-12-09, [dependencies.md §1–§3](../architecture/dependencies.md)):

- .NET 10 is the current LTS (EOL 2028-11-14). .NET 11 is STS and ends support on the same day, so it gains nothing.
  Latest SDK in the 10.0 line: 10.0.405; latest runtime 10.0.16.
- Avalonia 12.2.1 is the current stable major line. Compiled bindings are on by default in v12.
- MailKit 5.0.0 and MimeKit.Core 5.1.0 are current. The `MimeKit` meta-package pulls `MimeKit.Cryptography` and
  BouncyCastle, which the application does not need (no S/MIME, PGP, DKIM or ARC).
- The dotnet/runtime `Microsoft.Extensions.*` packages ship a 10.0.x (LTS) and an 11.0.x (STS) line. Both target
  `net10.0`. Mixing the two lines causes unification noise.
- The .NET 10 SDK creates `.slnx` (XML solution format) by default; `dotnet` CLI, MSBuild and Visual Studio support it.

## Decision

Use the following stack. Versions are pinned centrally in `Directory.Packages.props` with transitive pinning enabled;
that file, not this ADR, is the authoritative version list.

| Area | Choice |
|---|---|
| SDK / runtime | .NET 10 LTS. `global.json` pins SDK **10.0.405** with `rollForward: latestFeature`, `allowPrerelease: false`; target framework `net10.0` for every project (`Directory.Build.props`). |
| Solution format | `MailMonitor.slnx` (the .NET 10 SDK default) instead of `.sln`. |
| UI | Avalonia **12.2.1** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`), compiled bindings by default. |
| MVVM | CommunityToolkit.Mvvm 8.4.2 (source generators). |
| Mail protocols / MIME | MailKit **5.0.0** + MimeKit.Core **5.1.0**. The `MimeKit` meta-package and BouncyCastle are not referenced. |
| Hosting, DI, options, logging abstractions, HTTP factory | `Microsoft.Extensions.*` on the **10.0.x LTS train** (10.0.16 at the time of writing). This is decision **D1**: 11.0.x runtime packages are not used. Packages from the separately versioned dotnet/extensions repository (`Microsoft.Extensions.Http.Resilience`, `Microsoft.Extensions.TimeProvider.Testing`) are pinned independently, as long as their `net10.0` dependency groups only require 10.0.x runtime packages. |
| Log file sink | Serilog + Serilog.Extensions.Logging + Serilog.Sinks.File, wired only at the composition root (see [ADR 0011](0011-logging-and-redaction.md)). |
| Storage | Microsoft.Data.Sqlite 10.0.x with `SQLitePCLRaw.bundle_e_sqlite3` (ships `win-arm64`). System.Text.Json for configuration. |
| Microsoft authentication | Microsoft.Identity.Client, `.Broker` and `.Extensions.Msal`, all on the same version (see [ADR 0006](0006-authentication-architecture.md)). |
| Build hygiene | `Nullable` enabled, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `NuGetAudit` with `NuGetAuditMode=all` and `NuGetAuditLevel=low`. |

Stable releases only. A preview or release-candidate package requires a new ADR.

## Consequences

- One LTS runtime line until .NET 12 LTS; patch updates follow the monthly 10.0.x servicing train (every recent
  10.0.x release carried security fixes).
- Avalonia 12 removes `Avalonia.Diagnostics`; developer tools are optional and are never shipped in Release builds
  ([dependencies.md §3](../architecture/dependencies.md#3-recommended-stack-summary)).
- Excluding BouncyCastle removes a large crypto dependency and its advisory surface. Adding S/MIME or PGP later
  requires a new ADR.
- `.slnx` requires a current toolchain (the .NET 10 SDK and a current Visual Studio). Tools that only understand `.sln`
  cannot open the solution; this is accepted.
- `TreatWarningsAsErrors` with `latest-recommended` analyzers means analyzer findings block the build; suppressions
  must be narrow and justified.
- Native AOT is not planned for v1 (MSAL is not AOT-annotated); trimming is evaluated in CI only
  ([dependencies.md §4.5](../architecture/dependencies.md#45-trimming--native-aot-readiness-static-marker-scan)).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| .NET 11 (STS) | Same end-of-support date as .NET 10; no lifetime benefit; more churn. |
| Avalonia 11.3.x | Previous major; new work should start on v12. |
| `MimeKit` meta-package | Pulls BouncyCastle for features the application does not use. |
| `Microsoft.Extensions.*` 11.0.x | Follows the STS servicing line and mixes with 10.0.x runtime packages (D1). |
| Classic `.sln` | Verbose, merge-unfriendly format; `.slnx` is the SDK default and fully supported. |
| Electron / WebView-based UI | Forbidden by the specification (§4). |

## References

- [Technology and dependency assessment](../architecture/dependencies.md) (versions, licenses, advisories, D1–D8)
- [Architecture overview](../architecture/overview.md)
- `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `MailMonitor.slnx`
