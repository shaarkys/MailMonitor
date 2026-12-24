# Technology and Dependency Assessment

Status: research baseline. Verified on 2026-12-09 against NuGet registration data (`https://api.nuget.org/v3/registration5-gz-semver2/{id}/index.json`), the OSV API (`https://api.osv.dev/v1/query`, ecosystem `NuGet`), GitHub repository metadata, and the official docs cited below. Version and date values come from the NuGet API unless a row says otherwise. Anything marked **UNVERIFIED** was not confirmed against a primary source and must be checked before anyone relies on it.

Scope: the MailMonitor desktop app (C# / .NET 10 LTS / Avalonia). It runs on Windows first and on Linux and macOS second. See `Instructions.MD` sections 4, 15 and 16.

Conventions:

- "Advisories" lists OSV/GHSA entries for the package. "none" means OSV returned no records on 2026-12-09. NuGet's own `vulnerabilities` field was empty for every selected version.
- GHSA cross-check (2026-12-09): the GitHub Advisory Database REST API (`https://api.github.com/advisories?ecosystem=nuget&affects={id}`) was queried directly for Avalonia, Avalonia.Desktop, Avalonia.Controls.DataGrid, CommunityToolkit.Mvvm, MailKit, MimeKit, MimeKit.Core, Microsoft.Identity.Client(.Broker/.Extensions.Msal), Google.Apis.Auth, Duende.IdentityModel(.OidcClient), Microsoft.Data.Sqlite, SQLitePCLRaw.lib.e_sqlite3, Geralt, libsodium, Serilog, Serilog.Sinks.File, Tmds.DBus.Protocol, Velopack, SkiaSharp, xunit.v3, NSubstitute, Testcontainers, AngleSharp, Microsoft.Kiota.Abstractions, Microsoft.Extensions.Http.Resilience and Microsoft.WindowsAppSDK. The results matched OSV exactly: no GHSA entry exists that OSV lacks, and every GHSA listed below has a fixed version lower than the selected version.
- "TFMs" lists the target frameworks the package declares in its NuGet dependency groups. A `net8.0` or `netstandard2.0` asset is consumable from `net10.0`.
- Project names follow the intended solution layout: `Core`, `Infrastructure` (DB, logging, secrets), `Providers.*` (Mail, Microsoft, Google), `Auth`, `App` (Avalonia), `Platform.Windows`/`Platform.Linux`/`Platform.MacOS`, and `Tests.*`.

---

## 1. Runtime and SDK

| Item | Verified value | Source |
|---|---|---|
| .NET 10 channel | `release-type: lts`, `support-phase: active`, EOL **2028-11-14** | https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json |
| Latest .NET 10 runtime | **10.0.16**, released 2026-12-08, `security: true` (23 CVEs listed in metadata) | same |
| Latest .NET 10 SDK | **10.0.405** (4xx feature band). **10.0.116** is also shipped (1xx band). | same |
| .NET 11 | `release-type: sts`, active, latest 11.0.1 / SDK 11.0.101, EOL **2028-11-14** (the same date as .NET 10) | https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json |
| .NET 8 / .NET 9 | both EOL 2026-11-10 | same |

Conclusion: **.NET 10 is the current LTS.** .NET 11 is STS and ends support on the same day as .NET 10, so moving to it gains no support lifetime. Target `net10.0` and keep the app on the 10.0.x servicing train. Update the patch level monthly: every 10.0.x release in the last three months carried security fixes.

Recommended `global.json` (JSON, no comments):

```json
{
  "sdk": {
    "version": "10.0.405",
    "rollForward": "latestFeature",
    "allowPrerelease": false
  },
  "test": {
    "runner": "Microsoft.Testing.Platform"
  }
}
```

- `latestFeature` accepts 10.0.405 or any higher 10.0.xxx SDK and never rolls to 11.x. To get bit-for-bit reproducible CI with package lock files, use `"rollForward": "disable"` in CI only. Microsoft recommends that combination with lock files. Source: https://learn.microsoft.com/en-us/dotnet/core/tools/global-json
- The `test.runner = Microsoft.Testing.Platform` setting opts `dotnet test` into MTP mode, which needs the .NET 10 SDK. Source: https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-with-dotnet-test (updated 2026-11-11). MTP mode requires every test project to support MTP. See section 6.
- Ship release builds self-contained (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`, `osx-x64`) with the runtime current at build time. Self-contained builds ignore `RollForward`, so CI must use the latest SDK patch.

---

## 2. Package inventory

### 2.1 UI and MVVM

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| Avalonia | 12.2.1 (2026-12-01) | MIT | net10.0, net8.0 | UI framework | App | none | https://www.nuget.org/packages/Avalonia/12.2.1 |
| Avalonia.Desktop | 12.2.1 (2026-12-01) | MIT | net10.0, net8.0 | Win32/X11/macOS backends | App | none | https://www.nuget.org/packages/Avalonia.Desktop |
| Avalonia.Themes.Fluent | 12.2.1 (2026-12-01) | MIT | net10.0, net8.0 | Theme (12.2 adds Fluent 2) | App | none | https://github.com/AvaloniaUI/Avalonia/releases |
| Avalonia.Fonts.Inter | 12.2.1 (2026-12-01) | MIT (package code). **Bundled font files: SIL OFL-1.1** | net10.0, net8.0 | Bundled font for the same look on every OS. The package embeds `Assets/Inter-{Thin,Light,Regular,Medium,SemiBold,Bold}.ttf`. Inter is licensed under "SIL OPEN FONT LICENSE Version 1.1" (copyright The Inter Project Authors). The Avalonia package folder has no OFL text, so release `THIRD-PARTY-NOTICES` and the SBOM must list `OFL-1.1` for the Inter font separately from the MIT package. | App | none | https://www.nuget.org/packages/Avalonia.Fonts.Inter ; https://github.com/AvaloniaUI/Avalonia/tree/master/src/Avalonia.Fonts.Inter/Assets ; https://github.com/rsms/inter/blob/master/LICENSE.txt |
| Avalonia.Controls.DataGrid | 12.1.2 (2026-08-03) | MIT | net10.0, net8.0 | Message list grid | App | none | https://www.nuget.org/packages/Avalonia.Controls.DataGrid/12.1.2 |
| Avalonia.Controls.WebView | 12.1.2 | MIT | net10.0, net8.0 | Formatted message view ([ADR 0017](../adr/0017-formatted-message-view.md)); uses the WebView2 runtime installed with Windows, which is not shipped | App | none | https://www.nuget.org/packages/Avalonia.Controls.WebView |
| AvaloniaUI.DiagnosticsSupport | 2.2.3 (2026-06-21) | not declared on NuGet (**UNVERIFIED**) | net10.0, net8.0 | Bridge to Avalonia Developer Tools, which replaces `Avalonia.Diagnostics` in v12. Debug builds only. | App (Debug) | none | https://docs.avaloniaui.net/docs/avalonia12-breaking-changes |
| CommunityToolkit.Mvvm | 8.4.2 (2026-03-25) | MIT | net8.0, netstandard2.0/2.1 | Source-generated MVVM | App, Core (ViewModels only) | none | https://www.nuget.org/packages/CommunityToolkit.Mvvm |

### 2.2 Mail protocols and MIME

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| MailKit | 5.1.0 (2026-12-09) | MIT | net10.0, net8.0, netstandard2.0/2.1, net462+ | POP3/IMAP (and SMTP, unused) | Providers.Mail | GHSA-9j88-vvj5-vhgr / CVE-2026-41319 (STARTTLS buffer injection, SASL downgrade, moderate 6.5). Fixed in 4.16.0, **not affected** (only GHSA entry for MailKit, re-queried 2026-12-13) | https://github.com/advisories/GHSA-9j88-vvj5-vhgr ; https://api.nuget.org/v3/registration5-gz-semver2/mailkit/5.1.0.json |
| MimeKit.Core | 5.1.0 (2026-12-09) | MIT | net10.0, net8.0, netstandard2.0/2.1 | MIME parsing, header decoding, HtmlToText / TextToHtml | Providers.*, Core.Filtering | none on `MimeKit.Core` | https://www.nuget.org/packages/MimeKit.Core |
| MimeKit (meta) | 5.1.0 (2026-12-09) | MIT | same | Meta-package: MimeKit.Core + MimeKit.Cryptography (BouncyCastle). **Do not reference** unless S/MIME, PGP, DKIM or ARC verification is needed. | n/a | GHSA-g7hc-96xr-gvvx / CVE-2026-30227 (fixed 4.15.1); GHSA-gmc6-fwg3-75m5 (fixed 4.7.1). Neither affects 5.x | https://raw.githubusercontent.com/jstedfast/MimeKit/master/ReleaseNotes.md |

Notes:

- MailKit 5.x depends on `MimeKit.Core` and `System.Formats.Asn1`, not on BouncyCastle (5.0.0: `MimeKit.Core ≥ 5.0.0`; 5.1.0 on net10.0: `MimeKit.Core ≥ 5.1.0`, `System.Formats.Asn1 ≥ 10.0.0`, NuGet catalog entry re-read 2026-12-13). Its release notes say: "MailKit no longer depends on BouncyCastle". Source: https://raw.githubusercontent.com/jstedfast/MailKit/master/ReleaseNotes.md
- MimeKit 5.1.0 has breaking behavior changes. Bare addresses without a domain are rejected by default (`ParserOptions.AllowAddressesWithoutDomain` is obsolete). `TextToHtml` output changed. `MaxHeaderLength` was raised to 32 KiB. The legacy-mail parser path must set the option explicitly. The 5.1.0 package was published on 2026-12-09, the same day as this review. The master `ReleaseNotes.md` now dates the release header "MimeKit 5.1.0 (2026-12-08)" and does not mark it "unreleased". The one-day gap with NuGet is a timezone or publish-lag effect. Pin it, and fall back to 5.0.x if regressions appear.
- **MailKit 5.1.0 is pinned** (moved from 5.0.0 on 2026-12-13 in an authorized dependency task). Re-verified that day: NuGet registration published 2026-12-09T15:47:40Z and listed, still the newest version in the flat-container index; MIT; net10.0 dependencies `MimeKit.Core ≥ 5.1.0` (already pinned at 5.1.0) and `System.Formats.Asn1 ≥ 10.0.0`; the GitHub Advisory Database lists only GHSA-9j88-vvj5-vhgr for MailKit (`< 4.16.0`), and nothing for `MimeKit.Core`. Release notes (section "MailKit 5.1.0 (2026-12-09)"): after STARTTLS, IMAP now requires a successful `CAPABILITY` over TLS (verified in `ImapClient.cs` and `AsyncImapClient.cs` at tag 5.1.0: `ImapProtocolException` otherwise); POP3 re-issues `CAPA` after `STLS` as before; client-side `OrderBy.Arrival` now needs `InternalDate` (the providers do not use client-side `OrderBy`); UIDVALIDITY truncation and header-name validation. No API used by the providers changed: the solution builds with zero warnings and the provider suite passed 5 of 5 runs. The providers keep their own `IsSecure`/`IsEncrypted`/TLS-version check after connecting as defence in depth ([providers/imap-pop3.md](../providers/imap-pop3.md) §1, §2.1).

### 2.3 Authentication

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| Microsoft.Identity.Client (MSAL.NET) | 4.93.0 (2026-12-01) | MIT | net8.0, netstandard2.0, net462/472, android, ios | Microsoft identity platform: auth code + PKCE, loopback redirect | Auth.Microsoft | GHSA-m5vv-6r4h-3vj9 / CVE-2024-35255 (fixed 4.60.4/4.61.3); GHSA-x674-v45j-fwxw / CVE-2024-27086 (Android only). Neither affects 4.93 | https://www.nuget.org/packages/Microsoft.Identity.Client |
| Microsoft.Identity.Client.Broker | 4.93.0 (2026-12-01) | MIT | netstandard2.0, net462 | Windows WAM broker | Auth.Microsoft (Windows) | none | https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam |
| Microsoft.Identity.Client.NativeInterop (transitive, pinned) | 0.20.8 (2026-12-09), pinned centrally; Broker 4.93.0 asks for 0.20.7 | MIT in 0.20.8 (LICENSE read from the nupkg on 2026-12-13). 0.20.6 and 0.20.7 carry the proprietary Microsoft Software License Terms (§3 e) forbids distribution); never use them (issue AzureAD/microsoft-authentication-library-for-dotnet#6118) | netstandard2.0, net9.0 | WAM native runtime. Ships `win-x64`, `win-x86`, **`win-arm64`**, `osx-x64`, `osx-arm64` and `linux-x64` RIDs. **There is no `linux-arm64` RID** in 0.20.7 or 0.20.8. This is irrelevant while WAM is used on Windows only, but the broker path must never be enabled on Linux ARM64. | transitive | none | NuGet catalog `packageEntries` for 0.20.7 and 0.20.8 |
| Microsoft.Identity.Client.Extensions.Msal | 4.93.0 (2026-12-01) | MIT | net8.0, netstandard2.0 | Cross-platform encrypted token-cache persistence (DPAPI / Keychain / libsecret) and the generic `Storage` blob API | Auth.Microsoft, Infrastructure.Secrets | none | https://learn.microsoft.com/en-us/entra/msal/dotnet/how-to/token-cache-serialization |
| Google.Apis.Auth | 1.79.0 (2026-12-04) | Apache-2.0 | net6.0, netstandard2.0, net462 | Google OAuth installed-app flow (PKCE) | Not used (D3 decided B) | none | https://github.com/googleapis/google-api-dotnet-client |
| Duende.IdentityModel.OidcClient | 7.1.1 (2026-10-16) | Apache-2.0 | net10.0, net8.0, net9.0, netstandard2.0 | Generic RFC 8252 native-app OAuth/OIDC client (PKCE, loopback) for the "advanced/custom provider" mode | Not used (D3 decided B: own code) | none. OSV and the GHSA API were both queried on 2026-12-09 for `Duende.IdentityModel.OidcClient` and its dependency `Duende.IdentityModel`, and neither returned records. | NuGet registration API ; https://api.osv.dev/v1/query ; https://api.github.com/advisories |

### 2.4 Provider HTTP APIs

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| Microsoft.Graph | 6.12.0 (2026-12-03) | MIT (license file; no SPDX expression on NuGet) | net10.0, net8.0, netstandard2.0/2.1 | Full typed Graph v1.0 SDK. **Not recommended** (see §4.4). | n/a | none | https://www.nuget.org/packages/Microsoft.Graph/6.12.0 |
| Microsoft.Graph.Core | 4.0.1 (2026-05-09) | MIT (license file) | net10.0, net8.0, netstandard2.0/2.1, net462 | Graph runtime: pulls Kiota ×7 and Microsoft.IdentityModel.* | n/a | none | same |
| Microsoft.Kiota.Abstractions (transitive of Graph) | 2.2.0 (2026-11-17) | MIT | net10.0, net8.0, netstandard2.0/2.1 | Kiota runtime | n/a | GHSA-7j59-v9qr-6fq9 / CVE-2026-44503 (redirect leaks Cookie/Proxy-Authorization). Fixed 1.22.0 | https://api.osv.dev/v1/query |
| Google.Apis.Gmail.v1 | 1.79.0.4352 (2026-12-08) | Apache-2.0 | net6.0, netstandard2.0, net462 | Generated Gmail API client | Providers.Google (optional, **decision**) | none | https://www.nuget.org/packages/Google.Apis.Gmail.v1 |
| Google.Apis / Google.Apis.Core | 1.79.0 (2026-12-04) | Apache-2.0 | net6.0, netstandard2.0, net462 | Google client runtime | transitive | none | https://github.com/googleapis/google-api-dotnet-client/releases |

Note on Microsoft.Graph v5: the task brief named "Microsoft.Graph v5". The current major line is v6. The first stable v6 release on NuGet is 6.0.3 (2026-05-14), and the latest is 6.12.0. The last v5 release is 5.105.0 (2026-04-30), which NuGet does not mark as deprecated. Only v6 was assessed here. A new project should not start on v5, and the SDK is rejected anyway (§4). Source: `https://api.nuget.org/v3-flatcontainer/microsoft.graph/index.json` and the registration entries for 5.105.0 and 6.0.3.

Note: `Google.Apis.Auth` 1.79.0 on `net6.0`/`netstandard2.0` depends on `System.Management` 7.0.2, a Windows-only WMI package (source: NuGet dependency group). It loads lazily for GCE detection (**UNVERIFIED** that it is never touched on the desktop path). This is one more reason to keep Google auth behind the `Auth` abstraction.

### 2.5 Hosting, DI, configuration, logging

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| Microsoft.Extensions.Hosting | **10.0.16** (2026-12-08) | MIT | net10.0, net8.0, net9.0, netstandard2.0/2.1, net462 | Generic host, lifetime, BackgroundService | App, Infrastructure | none | https://www.nuget.org/packages/Microsoft.Extensions.Hosting/10.0.16 |
| Microsoft.Extensions.DependencyInjection | 10.0.16 | MIT | same | DI | all | none | NuGet |
| Microsoft.Extensions.Logging (+ `.Abstractions`) | 10.0.16 | MIT | same | Logging abstractions | all (`Core` uses Abstractions only) | none | NuGet |
| Microsoft.Extensions.Http | 10.0.16 | MIT | net10.0, …, netstandard2.0 | IHttpClientFactory, typed clients | Providers.*, Infrastructure (account discovery named client, Phase 2) | none | NuGet |
| DnsClient | **1.8.0** (2024-07-01; latest stable, re-checked 2026-12-10) | Apache-2.0 (NuGet `licenseExpression`, GitHub repo license) | net472, net6.0, net8.0, netstandard2.0/2.1; the net8.0 group used on net10.0 has **no dependencies** | MX lookup for account discovery (ADR 0015, `docs/providers/autoconfig.md` §5). .NET 10 has no MX/SRV API (`Dns.ResolveMxAsync` is .NET 11 only). Uses the OS-configured name servers; no DNS-over-HTTPS. Wrapped behind `IMxResolver` so it can be replaced by the BCL API later. DNSSEC validation: none assumed | Infrastructure | none (GitHub Advisory API `affects=DnsClient` and OSV query for 1.8.0 both empty, 2026-12-10) | https://api.nuget.org/v3-flatcontainer/dnsclient/index.json ; https://github.com/MichaCo/DnsClient.NET (not archived, last push 2026-11-01) |
| Microsoft.Extensions.Options | 10.0.16 | MIT | same | Options pattern | all | none | NuGet |
| Microsoft.Extensions.Http.Resilience | **10.11.1** (2026-11-20) is the version actually pinned in `Directory.Packages.props` (not yet referenced by any project). 11.1.0 (2026-12-08) was evaluated and is the intended pin once a provider first references the package; moving requires a dependency task that re-verifies it (2026-12-10 reconciliation). | MIT | net10.0, net9.0, netstandard2.0, … | Bounded retry, timeout and circuit breaker for Graph/Gmail HTTP (Polly v8 based). Ships from `dotnet/extensions` on its own versioning, not the runtime train. Its `net10.0` group (including the transitive `Resilience`, `Http.Diagnostics`, `Telemetry*`, `Compliance.*`, `AmbientMetadata.Application`, `DependencyInjection.AutoActivation`, `Diagnostics.ExceptionSummarization` 11.1.0) depends only on **≥10.0.16** runtime packages (`Http`, `ObjectPool`, `Diagnostics`, `Options.ConfigurationExtensions`, `Logging.Configuration`, `Hosting.Abstractions`, …) and on Polly.Extensions/Polly.RateLimiting ≥8.7.0. It therefore does **not** pull 11.x runtime packages into the 10.0.16 graph. | Providers.* | none | https://api.nuget.org/v3/registration5-gz-semver2/microsoft.extensions.http.resilience/11.1.0.json ; https://api.nuget.org/v3-flatcontainer/microsoft.extensions.http.resilience/index.json |
| Serilog | 4.4.2 (2026-12-04) | Apache-2.0 | net10.0, net8.0, … netstandard2.0 | Structured logging core | App (composition root only) | none | https://www.nuget.org/packages/Serilog |
| Serilog.Extensions.Logging | **10.0.0** (2025-11-21) | Apache-2.0 | net10.0, net8.0, netstandard2.x | MEL provider. 10.0.0 depends on `Microsoft.Extensions.Logging ≥10.0.0`. 11.0.1 requires MEL ≥11.0.0, so stay on 10.0.0. | App | none | NuGet dependency groups |
| Serilog.Sinks.File | 8.0.0 (2026-12-04) | Apache-2.0 | net10.0, … netstandard2.0 | Rolling files (size/day roll, retained file count) | App | none | Source moved into the `serilog/serilog` monorepo. The old `serilog/serilog-sinks-file` repo is archived. |

The 11.0.1 lines of `Microsoft.Extensions.*`, `Microsoft.Data.Sqlite` and `System.Security.Cryptography.ProtectedData` exist (published 2026-12-08) and also target `net10.0`. See decision D1. This applies to the **dotnet/runtime** packages only. The **dotnet/extensions** packages (`Microsoft.Extensions.Http.Resilience`, `Microsoft.Extensions.TimeProvider.Testing`, and others) use their own 10.x/11.x numbering, which does not follow the runtime. Their 11.1.0 `net10.0` groups need only 10.0.16 runtime packages, so 11.1.0 is allowed. `Directory.Packages.props` still pins 10.11.1 for both (reconciled 2026-12-10); the move to 11.1.0 is a separate dependency task.

### 2.6 Storage and cryptography

| Package | Version (date) | License | TFMs | Purpose | Project(s) | Advisories | Source |
|---|---|---|---|---|---|---|---|
| Microsoft.Data.Sqlite | **10.0.16** (2026-12-08) | MIT | netstandard2.0 (one group) | ADO.NET SQLite provider | Infrastructure.Data | none | https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.16 |
| SQLitePCLRaw.bundle_e_sqlite3 (transitive of 10.0.16) | ≥ **2.1.14** (2026-10-13) | Apache-2.0 | netstandard2.0, net461, … | Native SQLite bundle. 2.1.14 `lib.e_sqlite3` ships `win-arm64` | transitive | `SQLitePCLRaw.lib.e_sqlite3` GHSA-2m69-gcr7-jv3q / CVE-2025-6965 (SQLite), last affected 2.1.11. **2.1.14 not affected** | https://github.com/ericsink/SQLitePCL.raw/releases |
| System.Security.Cryptography.ProtectedData | 10.0.16 (2026-12-08) | MIT | net10.0, …, netstandard2.0 | DPAPI (`DataProtectionScope.CurrentUser`), Windows only | Platform.Windows | none | NuGet |
| BCL `System.Security.Cryptography.AesGcm` | in-box (.NET 10) | MIT | n/a | AES-256-GCM for the portable vault. Supported on Windows, Linux and macOS. **12-byte nonce only.** On Apple, **tag must be 16 bytes** (CryptoKit). | Infrastructure.Secrets | n/a | https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography (updated 2026-12-08) |
| Geralt | 4.5.0 (2026-10-31) | MIT | **net10.0 only** (+ mobile) | libsodium binding: `Argon2id` (crypto_pwhash) | Infrastructure.Secrets (recommended Argon2id provider, **decision D4**) | none | https://www.geralt.xyz/ ; repo `samuel-lucas6/Geralt` pushed 2026-10-31 |
| libsodium (transitive of Geralt) | 1.0.22 (2026-04-09), Geralt pins `[1.0.22, 1.0.23)` | ISC | native RIDs: `win-x64`, `win-x86`, **`win-arm64`**, `linux-x64`, **`linux-arm64`**, `linux-arm`, `linux-musl-{x64,arm64,arm}`, `osx-x64`, **`osx-arm64`** (+ android/ios/tvos/maccatalyst) | Native crypto | transitive | none (OSV + GHSA) | NuGet catalog `packageEntries` for libsodium 1.0.22 |
| Konscious.Security.Cryptography.Argon2 | 1.3.1 (2024-06-19) | MIT | net8.0, net6.0, netstandard1.3, net46 | Managed Argon2. **Rejected/fallback only**: no release since 2024-06, 21 open issues, no published audit | n/a | none | https://github.com/kmaragon/Konscious.Security.Cryptography |
| Isopoh.Cryptography.Argon2 | 2.0.0 (2023-08-17) | CC0-1.0 (repo LICENSE) | net7.0, net6.0, netcoreapp3.1, netstandard2.0 | Managed Argon2 with SecureArray. **Rejected**: last NuGet release 2023 | n/a | none | https://github.com/mheyman/Isopoh.Cryptography.Argon2 |

Note: SQLitePCLRaw 3.x moved native binaries to a package ID named `SourceGear.sqlite3` (3.0.1) and then to the `SQLite` package ID (from bundle 3.0.5). `Microsoft.Data.Sqlite` **11.0.1** uses `SQLitePCLRaw.bundle_e_sqlite3 ≥3.0.5`, which depends on `SQLite ≥3.53.4` (bundle 3.0.5 published 2026-07-27). The `SQLite` package ID is versioned by SQLite version and already ships **3.55.0** (published 2026-12-07; 3.54.0 and 3.54.1 also exist). If D1 moves to the 11.x / SQLitePCLRaw 3.x line, pin `SQLite` centrally (transitive pinning) to the newest SQLite instead of the 3.53.4 floor. Source: `https://api.nuget.org/v3-flatcontainer/sqlite/index.json` and the registration entry for `sqlitepclraw.bundle_e_sqlite3` 3.0.5. The exact SQLite version inside `lib.e_sqlite3` 2.1.14 is **UNVERIFIED**: 2.1.12 bundled 3.53.3 and 2.1.13/2.1.14 have no notes on the releases page. Mitigation: log `SELECT sqlite_version()` at startup and assert ≥ 3.50.2 (the CVE-2025-6965 fix) in an integration test.

### 2.7 HTML to text

| Package | Version (date) | License | TFMs | Advisories | Maintenance | Source |
|---|---|---|---|---|---|---|
| (preferred) MimeKit.Core `HtmlToText` / `HtmlTokenizer` | 5.1.0 | MIT | (see 2.2) | none | 5.1.0 adds `EnableFormattingRecovery` (off by default) and `LimitExceededBehavior` (`HtmlLimitExceededBehavior.Throw` raises `FormatException` on a structural limit) to **`HtmlTokenizer`, `HtmlToHtml` and `RtfToHtml` only**. The 5.1.0 notes do **not** list `HtmlToText` among them. For `HtmlToText`, do not assume these options exist; check the 5.1.0 API before coding against it, and cap input size in the app. | https://raw.githubusercontent.com/jstedfast/MimeKit/master/ReleaseNotes.md (section "MimeKit 5.1.0 (2026-12-08)") |
| AngleSharp | 1.11.1 (2026-12-06) | MIT | net10.0, net8.0, netstandard2.0, net462/472 | GHSA-pgww-w46g-26qg / CVE-2026-54570 (mXSS, fixed 1.5.0). Not affected | Active (pushed 2026-12-06) | https://github.com/AngleSharp/AngleSharp |
| HtmlAgilityPack | 1.13.1 (2026-10-12) | MIT | netstandard2.0, net40/45, uap10.0 | none | Active but 84 open issues; not an HTML5 spec parser | https://github.com/zzzprojects/html-agility-pack |

Recommendation: use the MimeKit.Core HTML tokenizer and `HtmlToText` converter, which the app already has through MailKit. Set explicit limits, and never execute or render remote content. Add AngleSharp 1.11.1 only if a DOM is needed, for example for filter rules on HTML structure. AngleSharp is preferred over HtmlAgilityPack because it is a spec-compliant HTML5 parser with an active security response.

### 2.8 Notifications, tray and platform integration

| Option | Version (date) | License | Platforms | Status | Source |
|---|---|---|---|---|---|
| Avalonia `TrayIcon` (built in) | 12.2.1 | MIT | Windows ✔, macOS ✔, Linux: needs a StatusNotifierItem/AppIndicator host (Ubuntu confirmed; GNOME needs the AppIndicator extension) | Use | https://docs.avaloniaui.net/docs/reference/controls/tray-icon (updated 2026-04-20) |
| Avalonia `WindowNotificationManager` (in-app toasts) | 12.2.1 | MIT | all | In-window only. Not OS notifications. The source exists at tag `12.2.1` (`src/Avalonia.Controls/Notifications/WindowNotificationManager.cs`, with `INotificationManager`, `IManagedNotificationManager`, `Notification`, `NotificationCard`, `NotificationPosition`, `NotificationType`). Open issue #22993 (2026-11-26): "Fluent 2 informational notifications let underlying controls show through". A current v12 docs page could not be located: `docs/reference/controls/notifications` returns 404 (**docs UNVERIFIED**, code verified). | https://github.com/AvaloniaUI/Avalonia/tree/12.2.1/src/Avalonia.Controls/Notifications ; https://github.com/AvaloniaUI/Avalonia/issues/22993 |
| Microsoft.WindowsAppSDK (`AppNotificationManager`) | 2.7.2 (2026-12-08) | MS license (not SPDX) | Windows 10+ | Supports unpackaged apps: `Register()` sets up COM activation automatically. Not supported in elevated processes. The meta-package pulls WinUI, AI and ML. Use `Microsoft.WindowsAppSDK.Foundation` 2.7.2 if that is enough (**UNVERIFIED** that AppNotifications lives in Foundation). | https://learn.microsoft.com/en-us/windows/apps/develop/notifications/app-notifications/app-notifications-quickstart ; https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.windows.appnotifications.appnotificationmanager.register |
| Microsoft.Toolkit.Uwp.Notifications (`ToastNotificationManagerCompat`) | 7.1.3 (**2022-11-01**) | MIT | Windows | **Stale**. The source repo `CommunityToolkit/WindowsCommunityToolkit` is archived. Fallback only. | NuGet; GitHub API |
| CommunityToolkit.WinUI.Notifications | 7.1.2 (2021) | MIT | Windows | **Deprecated (Legacy)** on NuGet. Reject. | NuGet |
| DesktopNotifications / DesktopNotifications.Avalonia | 1.3.1 (2023-06-23) | MIT | Windows, Linux (no macOS) | **Repository archived 2026-01-12.** Reject. | https://github.com/pr8x/DesktopNotifications |
| Linux: `org.freedesktop.Notifications` via Tmds.DBus.Protocol | 0.95.2 (2026-10-27) | MIT | Linux | Avalonia.FreeDesktop 12.2.1 already depends on `Tmds.DBus.Protocol ≥0.94.1`. GHSA-xrw6-gwf8-vvr9 / CVE-2026-39959 was fixed in 0.92.0, so it is not affected. | NuGet; OSV |
| macOS: `UNUserNotificationCenter` via ObjC interop | n/a | n/a | macOS | Needs a signed `.app` bundle. No maintained .NET wrapper was found (**UNVERIFIED**). | n/a |

Single instance: use the BCL only. Take a per-user named `Mutex` (`Local\` prefix on Windows) plus a `NamedPipeServerStream` or `NamedPipeClientStream` to forward activation and arguments to the running instance. On Linux and macOS, pipes map to Unix domain sockets. Scope the name per user and validate the pipe peer, for example with `PipeOptions.CurrentUserOnly`. No package is needed.

Linux Secret Service and macOS Keychain: `Microsoft.Identity.Client.Extensions.Msal` P/Invokes `libsecret-1.so.0` on Linux (source: `src/client/Microsoft.Identity.Client.Extensions.Msal/Shared/Linux/Libsecret.cs`) and uses the macOS Keychain (`WithMacKeyChain`). It exposes a public, generic `Storage` class: `Storage.Create(StorageCreationProperties)`, `ReadData()`, `WriteData(byte[])`, `Clear()`, `VerifyPersistence()` (source: `src/client/Microsoft.Identity.Client.Extensions.Msal/Storage.cs`, main branch). **Recommendation:** implement `ISecretStore` on top of `Storage` for all three OSes, with one blob per secret reference. Call `VerifyPersistence()` at startup. If it fails, fail closed or offer the portable vault. **Never** use `WithUnprotectedFile()`, because the spec forbids silent plaintext. Standalone alternative `KeySharp` 1.0.5 (2022) is stale and has no SPDX license. Rejected.

### 2.9 Testing

| Package | Version (date) | License | TFMs | Purpose | Advisories | Source |
|---|---|---|---|---|---|---|
| xunit.v3 | 4.0.4 (2026-12-04) (3.x line: 3.2.2, 2026-01-14) | Apache-2.0 | net8.0, net472 | Test framework. 4.0 defaults to MTP v2. MTP v1 support discontinued. **Package wiring:** `xunit.v3` 4.0.4 → `xunit.v3.mtp-v2` 4.0.4. `xunit.v3` **3.2.2** → `xunit.v3.mtp-v1` 3.2.2 → `xunit.v3.core.mtp-v1` → `Microsoft.Testing.Platform ≥1.9.1` (**MTP v1**). `xunit.v3.mtp-v2` 3.2.2 → `xunit.v3.core.mtp-v2` → `Microsoft.Testing.Platform ≥2.0.2` (MTP v2). | none | https://xunit.net/releases/v3/4.0.0 ; NuGet registration entries for `xunit.v3`, `xunit.v3.mtp-v1`, `xunit.v3.mtp-v2`, `xunit.v3.core.mtp-v1`, `xunit.v3.core.mtp-v2` 3.2.2 |
| xunit (v2) | 2.9.3 (2025-01-08) | Apache-2.0 | n/a | **Deprecated "Legacy" on NuGet**. v2 is in maintenance mode. Reject. | none | https://xunit.net/releases/ |
| xunit.runner.visualstudio | 4.0.2 (2026-12-04) | Apache-2.0 | net8.0, net472 | VS Test Explorer / VSTest adapter. Not needed in pure MTP mode (**UNVERIFIED** for VS Test Explorer with MTP v2) | none | NuGet |
| Microsoft.NET.Test.Sdk | 18.13.0 (2026-12-08) | MIT | net8.0, net462 | VSTest host. **Not needed** with MTP mode (xunit.v3 is a self-hosted MTP exe). Keep only if using `xunit.v3.mtp-off`. | none | https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-with-dotnet-test |
| Microsoft.Testing.Extensions.CodeCoverage | 18.12.0 (2026-10-06) | no SPDX expression on NuGet (`licenseUrl` is the deprecated placeholder; **UNVERIFIED**) | net8.0, netstandard2.0 | MTP-native coverage (Cobertura). **Requires `Microsoft.Testing.Platform ≥2.5.0` (MTP v2).** It must not be combined with an MTP v1 xunit core (`xunit.v3` 3.x). | none | https://api.nuget.org/v3/registration5-gz-semver2/microsoft.testing.extensions.codecoverage/18.12.0.json |
| coverlet.MTP / coverlet.collector | 10.1.1 (2026-11-15) | MIT | n/a | Coverlet for MTP / for VSTest | none | NuGet |
| Avalonia.Headless.XUnit | 12.2.1 (2026-12-01) | MIT | net10.0, net8.0 | Headless UI tests. **Depends on `xunit.v3.extensibility.core ≥3.2.2`.** Compatibility with xunit.v3 **4.x is UNVERIFIED**: 4.0 has extensibility breaking changes, and a third-party `ProTest.Avalonia.Headless.XUnit.v4` exists to fill the gap. The dependency is an open range `[3.2.2, )` on `xunit.v3.extensibility.core` only. It does not pull an MTP flavour itself; the runner package chosen by the test project decides MTP v1 or v2. | none | https://xunit.net/releases/v3/4.0.0 ; NuGet registration entry for `avalonia.headless.xunit` 12.2.1 |
| NSubstitute | 6.2.0 (2026-08-11) | BSD-3-Clause | net8.0, netstandard2.0 | Mocking (depends on Castle.Core ≥5.1.1) | none | https://nsubstitute.github.io/ |
| Moq | 4.21.0 (2026-09-24) | BSD-3-Clause | net6.0, netstandard2.x, net462 | **Rejected.** GHSA-6r78-m64m-qwcf: 4.20.0-rc to 4.20.1 shipped SponsorLink, which collected hashed user e-mail data (fixed 4.20.2). The trust incident is the reason for rejection. | GHSA-6r78-m64m-qwcf | https://api.osv.dev/v1/query |
| Microsoft.Extensions.TimeProvider.Testing | **10.11.1** is the pinned version (`Directory.Packages.props`). 11.1.0 (2026-12-08) was evaluated and is allowed (see the note after the table in 2.5); not yet moved. | MIT | net10.0, net9.0, … | `FakeTimeProvider` for poll scheduling, backoff and token-expiry tests. The `net10.0` group has **no dependencies**, so it cannot cause runtime-package mixing. | none | https://api.nuget.org/v3/registration5-gz-semver2/microsoft.extensions.timeprovider.testing/11.1.0.json |
| AwesomeAssertions (optional) | 9.6.0 (2026-08-20) | Apache-2.0 | net8.0, netstandard2.x | Fluent assertions. Apache fork of FluentAssertions. FluentAssertions 8.x uses a commercial Xceed license (no SPDX on NuGet), so it is rejected. | none | NuGet |
| Testcontainers | 4.17.0 (2026-11-16) | MIT | net10.0, net8.0, netstandard2.x | Starts GreenMail in Docker for integration tests | none | NuGet |
| GreenMail (Docker `greenmail/standalone`) | 2.1.17 (GitHub "Latest", 06 Dec; year not shown, assumed 2026, **UNVERIFIED**) | Apache-2.0 | Java/Docker | SMTP/POP3/IMAP test server. 2.1.16 added STARTTLS for all three. No .NET module package (`Testcontainers.Greenmail` does not exist on NuGet); use `ContainerBuilder` directly. | n/a | https://github.com/greenmail-mail-test/greenmail/releases |

MailKit's own test approach: MailKit's repo tests protocol clients against scripted server transcripts (mock stream replay) instead of live servers (**UNVERIFIED**: inferred from repository layout, not re-read today). Use the same pattern. Put unit tests over a fake `Stream` with recorded POP3/IMAP dialogues, including UIDL/UID edge cases, and keep GreenMail for end-to-end tests in CI (Linux runners with Docker).

### 2.10 Packaging, installers and updates

| Tool | Version (date) | License | Per-user install | ARM64 | Signing / updates | Source |
|---|---|---|---|---|---|---|
| **Velopack** (`Velopack` NuGet + `vpk` CLI) | 1.2.161 (2026-09-29). 1.3.x builds on NuGet are prerelease only. | MIT | **Default**: `Setup.exe` installs to `%LocalAppData%\{packId}` with no admin. Optional MSI (`--msi`, built with Velopack's own WiX v7 fork, where "OSMF doesn't apply") supports PerUser/PerMachine. | Yes, inferred from package contents: `vpk` 1.2.161 ships `vendor/setup_arm64.exe`, `update_arm64.exe`, `stub_arm64.exe`, `velopack_wix_arm64.dll` (Windows ARM64) and `UpdateNix_arm64` (Linux ARM64). The docs page `packaging/operating-systems/windows` does not mention architectures. An explicit win-arm64 statement in docs.velopack.io was **not found (UNVERIFIED)**. Confirm with a win-arm64 smoke install. **In use since 2026-12-23:** library in the Desktop project (install hooks only; net10.0 group without dependencies) and `vpk` as local tool, both 1.2.161; library re-checked that day: MIT, newest stable version; `win-arm64` setup built, not installed. | Built-in signing hooks, macOS sign and notarize, delta updates, Linux AppImage | https://docs.velopack.io/packaging/installer ; https://docs.velopack.io/packaging/operating-systems/windows ; https://velopack.io/ ; NuGet catalog `packageEntries` for `vpk` 1.2.161 |
| Inno Setup | 7.1.1 and 6.7.4 (both 2026-10-28) | Inno Setup License (free for commercial use; binary copies must keep the copyright notice). Commercial users are "requested" to buy a license, which is not required. | Yes (non-admin installs supported; `PrivilegesRequired=lowest`, directive name **UNVERIFIED** on the page read) | x64 and Arm64 supported | Sign via `SignTool`. No updater. | https://jrsoftware.org/isinfo.php ; https://jrsoftware.org/files/is/license.txt |
| WiX Toolset | v7.0.1 (2026-10-26); v6.0.2 (2025-08-28) | Source under MS-RL (**UNVERIFIED** today). **Binary releases from v6 onward require accepting the OSMF EULA (Open Source Maintenance Fee).** | MSI per-user possible | **UNVERIFIED** | No updater | https://github.com/wixtoolset/wix/releases |
| MSIX | OS feature | n/a | Per-user by design | Yes | Requires a trusted signing certificate. Store or sideload. The sandboxed package identity changes notification/AUMID handling and file paths. | (not re-verified today) |

---

## 3. Recommended stack (summary)

| Area | Choice | Rationale |
|---|---|---|
| Runtime | .NET 10.0.16 / SDK 10.0.405, `net10.0` | Current LTS, EOL 2028-11-14 |
| UI | Avalonia 12.2.1 + Fluent theme + Inter font | Only stable major line. Compiled bindings are now **on by default** (`AvaloniaUseCompiledBindingsByDefault=true`). Keep that and fix all binding errors at build time. |
| Message list | Avalonia.Controls.DataGrid 12.1.2 (MIT), **for now** | Deprecated: "DataGrid is deprecated and only receives bug fixes", and the NuGet page recommends TableView or TreeDataGrid. TreeDataGrid ≥11.2.0 needs an **Avalonia Accelerate commercial license** (rejected). Wrap the grid behind a view so the planned FOSS "Table/TableView" control can replace it. **Decision D2.** |
| DevTools | AvaloniaUI.DiagnosticsSupport (Debug only), or none | `Avalonia.Diagnostics` is removed in v12 (latest is 11.3.23, incompatible). The new Dev Tools come "with Avalonia Plus or higher" (v12 breaking-changes page). The `AvaloniaUI.DiagnosticsSupport` package "doesn't require any license", but "to actually open the Developer Tools, you need the license and an Avalonia portal account" (tools FAQ). "For non-commercial use, the Community license gives you free access to Avalonia Plus tools", and paid subscriptions cover larger teams and organisations (tools page). The current docs publish **no numeric eligibility thresholds**; the FAQ refers only to "eligibility thresholds" and points to the pricing page (**UNVERIFIED**). **Treat commercial use of Dev Tools as needing a paid license.** It is optional. Never ship it in Release. Sources: https://docs.avaloniaui.net/tools/ ; https://docs.avaloniaui.net/tools/faq ; https://docs.avaloniaui.net/docs/avalonia12-breaking-changes |
| MVVM | CommunityToolkit.Mvvm 8.4.2 | MIT, source generators, AOT/trim friendly |
| POP3/IMAP/MIME | MailKit 5.1.0 + MimeKit.Core 5.1.0 | Reference counted, actively maintained (pushed 2026-12-09). Avoids BouncyCastle. |
| Microsoft auth | MSAL 4.93.0 + Broker (Windows) + Extensions.Msal | Official. Handles authority/tenant, PKCE, loopback (`http://localhost`), WAM (`ms-appx-web://microsoft.aad.brokerplugin/{client_id}` must be registered), and the encrypted cache |
| Google auth | Google.Apis.Auth 1.79.0 **or** a generic native-app OAuth client (Decision D3) | `GoogleWebAuthorizationBroker.AuthorizeAsync` uses **PKCE by default** since commit "Makes GoogleWebAuthorizationBroker use PKCE by default" (2023-06-20). Implemented by `PkceGoogleAuthorizationCodeFlow` with `code_challenge_method=S256`. Loopback receiver prefers `http://127.0.0.1:{port}/authorize/` and falls back to `localhost`. **The default `IDataStore` is `FileDataStore` (plaintext JSON in the user profile)**, so a custom `IDataStore` backed by `ISecretStore` must always be passed. |
| Graph | Typed `HttpClient` against Graph v1.0 (no SDK) | See §4.4 |
| Gmail API | Typed `HttpClient` (recommended) or Google.Apis.Gmail.v1 | Small surface (list/get metadata/batch delete/trash, history). Shares the same resilience pipeline and token-audience guard as Graph. |
| HTTP resilience | Microsoft.Extensions.Http + Http.Resilience | Bounded retries, honours `Retry-After` |
| Host/DI/logging | Microsoft.Extensions.* 10.0.16 | Spec-mandated. LTS-aligned. |
| Log files | Serilog 4.4.2 + Serilog.Extensions.Logging 10.0.0 + Serilog.Sinks.File 8.0.0 | Mature rolling (size + day), retained-count limit, shared-file safety. MEL stays the only API used outside the composition root. Add a redaction enricher or destructuring policy for tokens, passwords and headers. |
| DB | Microsoft.Data.Sqlite 10.0.16 (SQLitePCLRaw 2.1.14) | LTS-aligned. Native win-arm64 is present. |
| OS secrets | DPAPI (ProtectedData 10.0.16) on Windows, **or** MSAL.Extensions `Storage` on all OSes | Use one implementation everywhere to reduce surface (`Storage` uses DPAPI on Windows itself). |
| Portable vault | Argon2id via Geralt 4.5.0 (libsodium 1.0.22) + BCL AesGcm (256-bit key, 96-bit random nonce, 128-bit tag) | libsodium is the de-facto audited implementation. Geralt targets net10.0 and is actively released. Pure-managed alternatives are stale (2023/2024). Store KDF params (ops/mem limits, salt, algo id, version) in the vault header. |
| Notifications | Windows: Windows App SDK `AppNotificationManager` (unpackaged), behind `INotificationService`. Linux: D-Bus `org.freedesktop.Notifications` via Tmds.DBus.Protocol. macOS: native interop or a degraded tray balloon. | **Decision D5** |
| Tests | xunit.v3 + MTP mode, NSubstitute, FakeTimeProvider, Testcontainers + GreenMail, Avalonia.Headless.XUnit | See D6 for the xunit 3 vs 4 pin |
| Installer/update | **Velopack** (per-user Setup.exe, optional MSI, delta updates, signing hooks, Linux AppImage, macOS bundle) plus a portable ZIP | **Decision D7.** Fallback: Inno Setup 6.7.4/7.1.1 for a classic per-user installer without auto-update. |

### Rationale highlights

- **MimeKit.Core instead of MimeKit**: the meta-package adds `MimeKit.Cryptography`, which pulls `BouncyCastle.Cryptography ≥2.7.0`. The app does not need S/MIME, PGP, DKIM or ARC, so leave out a large crypto dependency and its advisory surface.
- **Microsoft.Extensions 10.0.x instead of 11.0.x** (dotnet/runtime packages: Hosting, DI, Logging, Options, Http, Data.Sqlite, ProtectedData): the 11.0.x packages target net10.0 and are allowed. But their servicing follows the .NET 11 STS line, and mixing 10.0.x and 11.0.x runtime packages causes downgrade and unification noise. The 10.0.x patch train is shipped on the same day as the runtime (both 2026-12-08). This rationale does **not** apply to the dotnet/extensions packages (`Http.Resilience`, `TimeProvider.Testing`). Their 11.1.0 `net10.0` groups depend only on ≥10.0.16 runtime packages, so 11.1.0 may be used; the current pin is still 10.11.1.
- **Serilog over NReco.Logging.File or custom**: NReco.Logging.File 1.4.0 (MIT per license URL, no SPDX expression) is adequate but smaller. A custom rolling writer would duplicate solved concurrency and rotation problems, which the spec forbids. Serilog's only cost is three packages.
- **NSubstitute over Moq**: equivalent features, with no telemetry or trust incident.

---

## 4. Rejected or deferred alternatives

| Candidate | Decision | Reason |
|---|---|---|
| Avalonia 11.3.x | Rejected | v12 is current. 11.3.23 still receives patches, but new work should not start on the old major. |
| Avalonia.Diagnostics | Rejected | Removed in v12. Replaced by `AvaloniaUI.DiagnosticsSupport` + Dev Tools. |
| Avalonia.Controls.TreeDataGrid ≥11.2 (12.3.3) | Rejected | Requires an Avalonia Accelerate license. No SPDX license on NuGet. https://github.com/AvaloniaUI/Avalonia/discussions/19804 |
| ProDataGrid / CodeWF DataGrid forks | Deferred | Third-party forks of the MIT DataGrid with unclear long-term maintenance. Reconsider only if the official DataGrid regresses. |
| Microsoft.Graph 6.12.0 SDK | Rejected | The `.nupkg` is **55.9 MB** (measured `Content-Length` on 2026-12-09). It pulls Microsoft.Graph.Core plus 7 Kiota packages and Microsoft.IdentityModel.* for about 6 endpoints. A typed client keeps token-audience checks explicit: Graph tokens are only attached to `https://graph.microsoft.com/`. `Microsoft.Graph.Core` 4.0.1 declares `IsTrimmable` but not `IsAotCompatible` (§4.5). The trimming effectiveness of the 6.12.0 `Microsoft.Graph` assembly itself was not checked (**UNVERIFIED**). |
| Google.Apis.Gmail.v1 | Deferred (optional) | Fine technically (Apache-2.0, current). Brings Google.Apis + System.Management transitively and its own HTTP stack instead of IHttpClientFactory. |
| MimeKit (meta) / BouncyCastle | Rejected for v1 | Not needed (see above). |
| HtmlAgilityPack | Rejected | Not an HTML5-spec parser. AngleSharp or MimeKit's tokenizer preferred. |
| Konscious / Isopoh Argon2 | Rejected (fallback only) | Stale (2024-06 / 2023-08). No audit found. |
| NSec.Cryptography 26.4.0 / Sodium.Core 1.4.1 | Not selected (NSec is a **viable alternative**) | NSec 26.4.0 (2026-04-30, MIT) **does expose Argon2id**: `src/Cryptography/Argon2id.cs` and `Argon2Parameters.cs`, under `PasswordBasedKeyDerivationAlgorithm`. It targets `net9.0` (usable from `net10.0`) and depends on the same native `libsodium [1.0.22, 1.0.23)` as Geralt. Neither its TFM nor a missing API is a reason to reject it. Geralt is kept as the D4 choice for project preference only: it is already in use and actively released. NSec is an equal-risk drop-in fallback. Sodium.Core was not re-assessed. Sources: https://github.com/ektrah/nsec/tree/master/src/Cryptography ; https://api.nuget.org/v3/registration5-gz-semver2/nsec.cryptography/26.4.0.json |
| KeySharp | Rejected | 2022, no SPDX license. |
| DesktopNotifications | Rejected | Repository archived 2026-01-12. No macOS support. |
| Microsoft.Toolkit.Uwp.Notifications / CommunityToolkit.WinUI.Notifications | Rejected / fallback | Last release 2022/2021. Source repo archived. |
| xunit v2 | Rejected | Deprecated "Legacy" on NuGet. Maintenance mode. |
| Moq | Rejected | SponsorLink incident (GHSA-6r78-m64m-qwcf). |
| FluentAssertions 8.x | Rejected | Commercial Xceed license for v8. |
| WiX v6/v7 (direct) | Rejected unless MSI is mandatory | OSMF EULA on binary releases. Velopack's MSI path uses its own WiX fork, and Velopack states OSMF does not apply. |
| MSIX as primary | Deferred | Needs a trusted code-signing cert and changes paths, notifications and identity. It could be added later as a Store channel. |
| Electron / WebView-based UI | Rejected | Spec prohibits it. |

### 4.4 Graph: SDK vs typed client (detail)

The endpoints needed are `GET /me/mailFolders`, `GET /me/mailFolders/{id}/messages?$select=…`, `GET …/messages/delta`, `DELETE /me/messages/{id}`, `POST /me/messages/{id}/move`, and `POST /$batch`. All are stable v1.0 JSON with a small DTO set, so `System.Text.Json` source-generated contexts are enough and trim-safe. The SDK's value is mostly model coverage the app does not need. Kiota's `RedirectHandler` already had one header-leak advisory (CVE-2026-44503). With a typed client, the app's own redirect policy is used, and it should be set to **disable automatic redirects to foreign hosts for authenticated requests**.

### 4.5 Trimming / Native AOT readiness (static marker scan)

Method (2026-12-09): each `.nupkg` was downloaded from the NuGet flat container into a scratch directory. The library DLL for the TFM this app consumes was scanned for the `AssemblyMetadata` strings `IsTrimmable` and `IsAotCompatible`, and `RequiresUnreferencedCode` references were counted. No code was executed. This only shows what the **authors declare**. It is not a trim-warning analysis. Run `dotnet publish -p:PublishTrimmed=true` (and `-p:PublishAot=true` for an AOT experiment) with `TrimmerSingleWarn=false` and treat new IL2xxx/IL3xxx warnings as findings.

| Package (version, asset) | `IsTrimmable` | `IsAotCompatible` marker | Notes |
|---|---|---|---|
| MailKit 5.1.0 (`lib/net10.0`) | yes | yes | 0 `RequiresUnreferencedCode` references (re-scanned 2026-12-13) |
| MimeKit.Core 5.1.0 (`lib/net10.0`) | yes | yes | 1 `RequiresUnreferencedCode` reference |
| Microsoft.Identity.Client 4.93.0 (`lib/net8.0`) | yes | no | Trim-annotated. Not declared AOT-compatible. |
| Microsoft.Identity.Client.Extensions.Msal 4.93.0 (`lib/net8.0`) | yes | no | |
| Avalonia 12.2.1 (`lib/net10.0`: Avalonia.Base, .Controls, .Markup, .Markup.Xaml, .Dialogs, .OpenGL, .Vulkan, .Metal, .MicroCom) | yes | yes | `Avalonia.dll` itself has no marker. `Avalonia.DesignerSupport` is trimmable but not AOT-marked (design-time only). Compiled bindings (default in v12) are a prerequisite for trimming. |
| CommunityToolkit.Mvvm 8.4.2 (`lib/net8.0`) | yes | no | |
| Duende.IdentityModel.OidcClient 7.1.1 (`lib/net10.0`) | yes | yes | |
| Microsoft.Graph.Core 4.0.1 (`lib/net10.0`) | yes | no | `Microsoft.Graph` 6.12.0 not scanned (55.9 MB package, SDK rejected) |
| Google.Apis / Google.Apis.Core / Google.Apis.Auth 1.79.0 (`lib/net6.0`) | **no** | **no** | No trim annotations. `Google.Apis.Core` 1.79.0 depends on `Newtonsoft.Json ≥13.0.4` (NuGet dependency group), which uses reflection-based serialization (**UNVERIFIED** as a concrete trim blocker). This is one more reason to prefer D3 option B and D8 typed `HttpClient`. |
| Geralt 4.5.0 (`lib/net10.0`) | no marker | no marker | Thin P/Invoke wrapper over libsodium. Expected to trim safely, but not author-declared (**UNVERIFIED**). |

Size notes: Microsoft.Graph 6.12.0 `.nupkg` is 55.9 MB (§4). Avalonia and SkiaSharp native assets dominate the self-contained output; per-RID sizes are not measured here (**UNVERIFIED**). Recommendation: ship v1 with `PublishTrimmed=false` (or `TrimMode=partial`) and keep a CI job that publishes trimmed to track warnings. Do not plan on Native AOT for v1 while MSAL is not AOT-marked.

### 4.6 Native rendering stack (SkiaSharp) security note

Avalonia.Skia 12.2.1 uses SkiaSharp 3.119.4 (§6). On 2026-12-09, OSV and the GHSA API both list only **GHSA-j7hp-h8jx-5ppr / CVE-2023-4863** (libwebp heap overflow) for `SkiaSharp`, affecting `>= 2.0.0, < 2.88.6` and fixed in 2.88.6. 3.119.4 is **not affected**. No CVE review of the bundled native Skia/libwebp/libpng/freetype builds inside `libSkiaSharp` 3.119.4 was performed: upstream Skia CVEs are not mapped to the NuGet package by OSV/GHSA (**UNVERIFIED**). Mitigation: the app never renders remote HTML or images from mail (§2.7), which removes the main attacker-controlled decode path. Track SkiaSharp releases in the monthly re-verification.

---

## 5. Decisions required

| ID | Decision | Options | Recommendation |
|---|---|---|---|
| D1 | Microsoft.Extensions / Data.Sqlite / ProtectedData line | 10.0.16 (LTS train, SQLitePCLRaw 2.1.14) vs 11.0.1 (STS train, SQLitePCLRaw 3.0.5 / SQLite 3.53.4, net10.0 only) | **10.0.x.** Revisit when .NET 12 LTS ships (expected Nov 2027, **UNVERIFIED**). |
| D2 | Message list control | Deprecated MIT DataGrid 12.1.2 / wait for the FOSS Table control / custom `ListBox` + virtualization | DataGrid behind an abstraction for v1. Track the Avalonia "Table" control. |
| D3 | Google OAuth implementation | (A) Google.Apis.Auth `PkceGoogleAuthorizationCodeFlow` + custom `IDataStore` + custom `ICodeReceiver`; (B) one generic RFC 8252 client (Duende.IdentityModel.OidcClient 7.1.1 or own thin code over `HttpClient` + loopback `HttpListener`) used for Google **and** for "advanced/custom provider" mode; MSAL stays for Microsoft | **Decided: B**, own thin RFC 6749/7636/8252 code over `HttpClient` and a loopback listener (`src/MailMonitor.Authentication.Google`). Neither Google.Apis.Auth nor Duende.IdentityModel.OidcClient is referenced. See docs/authentication/google.md. |
| D4 | Portable vault KDF | Geralt (libsodium, native) vs managed Konscious | Geralt (NSec 26.4.0 is an equal-risk fallback with the same libsodium, see §4). **Closed:** libsodium 1.0.22 ships `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` and more (NuGet catalog `packageEntries`). |
| D5 | Windows notifications (for now an own popup window without a dependency, [ADR 0014](../adr/0014-windows-notifications.md)) | Windows App SDK 2.7.2 (unpackaged, adds runtime/bootstrap or self-contained WinAppSDK; **size impact UNVERIFIED**) vs raw WinRT `Windows.UI.Notifications` via `net10.0-windows10.0.19041.0` TFM + Start-menu shortcut AUMID (installer-created) | Prototype both. Prefer raw WinRT if the installer creates the shortcut/AUMID, because it adds no extra runtime. Keep the platform TFM only in `Platform.Windows`. |
| D6 | xunit.v3 major version | 4.0.4 everywhere (risk: Avalonia.Headless.XUnit built against 3.2.2 extensibility) vs 3.2.2 everywhere vs 4.0.4 elsewhere + a 3.2.2 core in the UI test project | **`Tests.App.Headless` references `xunit.v3.mtp-v2` 3.2.2, not `xunit.v3` 3.2.2. Other test projects reference `xunit.v3` 4.0.4.** Reason: `xunit.v3` 3.2.2 resolves to `xunit.v3.mtp-v1` → `Microsoft.Testing.Platform ≥1.9.1` (MTP v1). `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 needs `Microsoft.Testing.Platform ≥2.5.0` (MTP v2), and xunit 4.0 discontinues official MTP v1 support, so an MTP v1 core would run against MTP 2.5.x. `xunit.v3.mtp-v2` 3.2.2 needs MTP ≥2.0.2 and is consistent with CodeCoverage. The MTP v1/v2 conflict is inferred from dependency groups and was not reproduced in a build. **Verify with a smoke test** (`dotnet test` in MTP mode with coverage on the headless project) before relying on it. Keep this until Avalonia confirms 4.x support. |
| D7 | Windows installer | Velopack (installer + updater + signing) vs Inno Setup (installer only) vs MSIX | **Decided: Velopack** for the installer, plus a portable ZIP ([ADR 0013](../adr/0013-packaging-and-updates.md)); no updater yet. Code signing is open. |
| D8 | Gmail data API | Typed HttpClient vs Google.Apis.Gmail.v1 | Typed HttpClient |

---

## 6. Configuration notes for implementers

- `Directory.Build.props`: `<TargetFramework>net10.0</TargetFramework>`, `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>` (audits transitive packages too), `<NuGetAuditLevel>low</NuGetAuditLevel>`, `<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>`. NuGetAudit property names come from current NuGet docs (**UNVERIFIED** today).
- `Directory.Packages.props`: `<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>` and `<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>`. Use transitive pinning to force patched transitive packages such as SQLitePCLRaw and Tmds.DBus.Protocol.
- `Core` may reference only `Microsoft.Extensions.*.Abstractions`, `CommunityToolkit.Mvvm` (if ViewModels live there) and `MimeKit.Core` (filter evaluation over headers). It must not reference UI, DB, network or platform packages (spec §5).
- Avalonia 12: Direct2D1 removed (use Skia), `BinaryFormatter` removed, compiled bindings on by default. Source: https://docs.avaloniaui.net/docs/avalonia12-breaking-changes
- Windows ARM64: SkiaSharp 3.119.4 (used by Avalonia.Skia 12.2.1) ships `runtimes/win-arm64/native/libSkiaSharp.dll`. SQLitePCLRaw `lib.e_sqlite3` 2.1.14 ships `win-arm64/e_sqlite3.dll`. MSAL NativeInterop ships `win-arm64` (no `linux-arm64`). libsodium 1.0.22 ships `win-arm64` and `linux-arm64`. Velopack `vpk` 1.2.161 ships `*_arm64` setup/update/stub binaries. No Avalonia 12 ARM64-specific known issue was found in the 12.2.0/12.2.1 notes. A GitHub issue search (`repo:AvaloniaUI/Avalonia is:issue is:open arm64`, 54 hits on 2026-12-09, titles reviewed) found these relevant open items: **#21689** (2026-07-02) "Windows on ARM: blanket Adreno DXGI blocklist forces WARP software rendering on all Snapdragon devices" (performance risk on Snapdragon laptops, so test GPU vs WARP); #20853 (2026-03-10) "Avalonia build fails on Windows arm64" (building Avalonia itself, not consuming the packages; **UNVERIFIED** impact); #13206 (2023, 11.0 preview era) font not displayed on win-arm64 (age suggests stale; **UNVERIFIED** for v12); #21758 (2026-07-11) Linux ARM64 window freeze above 4096 px height. Only titles were reviewed, not issue bodies.
- MSAL WAM requires an interactive user session and a parent window handle (`WithParentActivityOrWindow`). On macOS, Linux and older Windows it falls back to the browser. WAM supports Entra ID only. MSA personal accounts are supported through WAM with the `common`/`consumers` authority (account picker). Source: https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam (updated 2026-11-02)
- Windows App SDK notifications fail silently when the process is elevated, so the app must never run elevated. This matches spec §16.

---

## 7. Ready-to-paste `Directory.Packages.props`

```xml
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>

  <!-- UI -->
  <ItemGroup>
    <PackageVersion Include="Avalonia" Version="12.2.1" />
    <PackageVersion Include="Avalonia.Desktop" Version="12.2.1" />
    <PackageVersion Include="Avalonia.Themes.Fluent" Version="12.2.1" />
    <PackageVersion Include="Avalonia.Fonts.Inter" Version="12.2.1" />
    <PackageVersion Include="Avalonia.Controls.DataGrid" Version="12.1.2" />
    <PackageVersion Include="Avalonia.Controls.WebView" Version="12.1.2" />
    <PackageVersion Include="AvaloniaUI.DiagnosticsSupport" Version="2.2.3" />
    <PackageVersion Include="CommunityToolkit.Mvvm" Version="8.4.2" />
  </ItemGroup>

  <!-- Mail -->
  <ItemGroup>
    <PackageVersion Include="MailKit" Version="5.1.0" />
    <PackageVersion Include="MimeKit.Core" Version="5.1.0" />
  </ItemGroup>

  <!-- Authentication -->
  <ItemGroup>
    <PackageVersion Include="Microsoft.Identity.Client" Version="4.93.0" />
    <PackageVersion Include="Microsoft.Identity.Client.Broker" Version="4.93.0" />
    <PackageVersion Include="Microsoft.Identity.Client.Extensions.Msal" Version="4.93.0" />
    <!-- Decision D3: keep one of the two following lines -->
    <PackageVersion Include="Google.Apis.Auth" Version="1.79.0" />
    <PackageVersion Include="Duende.IdentityModel.OidcClient" Version="7.1.1" />
    <!-- Decision D8: only if Gmail SDK chosen -->
    <PackageVersion Include="Google.Apis.Gmail.v1" Version="1.79.0.4352" />
  </ItemGroup>

  <!-- Hosting / DI / config / logging / HTTP (LTS 10.0.x train) -->
  <ItemGroup>
    <PackageVersion Include="Microsoft.Extensions.Hosting" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.DependencyInjection" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.DependencyInjection.Abstractions" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.Logging" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.Options" Version="10.0.16" />
    <PackageVersion Include="Microsoft.Extensions.Http" Version="10.0.16" />
    <!-- dotnet/extensions package; 11.1.0 is allowed (net10.0 group depends only on >=10.0.16 runtime packages) but not yet moved -->
    <PackageVersion Include="Microsoft.Extensions.Http.Resilience" Version="10.11.1" />
    <!-- MX lookup for account discovery (ADR 0015) -->
    <PackageVersion Include="DnsClient" Version="1.8.0" />
    <PackageVersion Include="Serilog" Version="4.4.2" />
    <PackageVersion Include="Serilog.Extensions.Logging" Version="10.0.0" />
    <PackageVersion Include="Serilog.Sinks.File" Version="8.0.0" />
  </ItemGroup>

  <!-- Storage / crypto / platform -->
  <ItemGroup>
    <PackageVersion Include="Microsoft.Data.Sqlite" Version="10.0.16" />
    <PackageVersion Include="SQLitePCLRaw.bundle_e_sqlite3" Version="2.1.14" />
    <PackageVersion Include="System.Security.Cryptography.ProtectedData" Version="10.0.16" />
    <PackageVersion Include="Geralt" Version="4.5.0" />
    <PackageVersion Include="Tmds.DBus.Protocol" Version="0.95.2" />
    <!-- Decision D5: only if Windows App SDK notifications are chosen -->
    <PackageVersion Include="Microsoft.WindowsAppSDK" Version="2.7.2" />
    <!-- Optional: only if a DOM is required for HTML filtering -->
    <PackageVersion Include="AngleSharp" Version="1.11.1" />
  </ItemGroup>

  <!-- Updates / packaging -->
  <ItemGroup>
    <PackageVersion Include="Velopack" Version="1.2.161" />
  </ItemGroup>

  <!-- Tests (MTP mode via global.json) -->
  <ItemGroup>
    <PackageVersion Include="xunit.v3" Version="4.0.4" />
    <!-- Decision D6: referenced ONLY by Tests.App.Headless (MTP v2 flavour of xunit.v3 3.2.2) -->
    <PackageVersion Include="xunit.v3.mtp-v2" Version="3.2.2" />
    <PackageVersion Include="Avalonia.Headless.XUnit" Version="12.2.1" />
    <PackageVersion Include="NSubstitute" Version="6.2.0" />
    <PackageVersion Include="Microsoft.Extensions.TimeProvider.Testing" Version="10.11.1" />
    <PackageVersion Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.12.0" />
    <PackageVersion Include="Testcontainers" Version="4.17.0" />
    <PackageVersion Include="AwesomeAssertions" Version="9.6.0" />
  </ItemGroup>
</Project>
```

The XML comments above are valid in MSBuild files. The "no comments" rule applies only to JSON. Per decision D6, the headless UI test project (`Tests.App.Headless`) references `<PackageReference Include="xunit.v3.mtp-v2" />` (central version 3.2.2) together with `Avalonia.Headless.XUnit`, and **must not** reference `xunit.v3`. All other test projects reference `xunit.v3` (4.0.4). Do **not** use `<PackageReference Include="xunit.v3" VersionOverride="3.2.2" />`: `xunit.v3` 3.2.2 maps to the MTP v1 core (`xunit.v3.mtp-v1` → `Microsoft.Testing.Platform ≥1.9.1`), which conflicts with `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 (`Microsoft.Testing.Platform ≥2.5.0`). Keep this until Avalonia.Headless.XUnit compatibility with xunit.v3 4.x is confirmed. Smoke-test the headless project in MTP mode with coverage enabled before relying on this setup. Source: NuGet registration entries for `xunit.v3`, `xunit.v3.mtp-v1`, `xunit.v3.mtp-v2`, `xunit.v3.core.mtp-v1/-v2` 3.2.2, and `microsoft.testing.extensions.codecoverage` 18.12.0.

---

## 8. Re-verification procedure

Run monthly (Patch Tuesday) and before each release:

1. `dotnet list package --outdated --include-transitive` and `dotnet list package --vulnerable --include-transitive`.
2. Query `https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json` and bump `global.json` and the 10.0.x packages to `latest-sdk` / `latest-runtime`.
3. OSV batch query (`POST https://api.osv.dev/v1/querybatch`, ecosystem `NuGet`) for every ID in `packages.lock.json`, cross-checked against the GitHub Advisory API (`GET https://api.github.com/advisories?ecosystem=nuget&affects={id}`). Include `SkiaSharp` and the `SQLite`/`SQLitePCLRaw.lib.e_sqlite3` native package even though they are transitive.
4. Check the Avalonia release notes for DataGrid/Table status, and the xunit release notes for headless compatibility (D6).
