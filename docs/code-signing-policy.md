# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

> **Current status (2026-12-24):** the project has not applied to SignPath Foundation yet, because the application requires an
> existing release. Until it is accepted, only prerelease versions are published, clearly marked **UNSIGNED PREVIEW**.
> A stable version is never published unsigned: the release workflow stops.

When a file is signed, Windows shows **SignPath Foundation** as its publisher. Every other publisher, and a stable version
without a signature, is not from this project.

## Team roles

| Role | Members |
| --- | --- |
| Committers and reviewers | [shaarkys](https://github.com/shaarkys) |
| Approvers | [shaarkys](https://github.com/shaarkys) |

Changes proposed by anyone else are reviewed by a committer before they are merged. Every signing request is approved by hand
by an approver. All members must use multi-factor authentication for GitHub and SignPath.

## What is signed

- The binaries built from this repository: `MailMonitor.exe`, `MailMonitor.dll`, `MailMonitor.*.dll` and the Czech resource
  library `cs/MailMonitor.resources.dll`.
- The setup programs `MailMonitor-<version>-win-x64-Setup.exe` and `MailMonitor-<version>-win-arm64-Setup.exe`.

All of them carry the product name `MailMonitor` and the version of the release; SignPath refuses files that do not
([build/signpath/](../build/signpath/)). They are built only by the
[release workflow](../.github/workflows/release.yml) on GitHub-hosted runners, from a tagged commit of the main branch.

Files of other projects are shipped as their authors published them and are **not** signed with our certificate. Some have
their own signature (.NET, for example), some have none. Among the unsigned ones are the updater and launcher of the installer
framework Velopack (`Update.exe` and the small launcher next to it in the installation folder).

## Third-party components

SignPath Foundation accepts only projects without proprietary components, except system libraries. Every shipped package was
checked against its declared licence; the build writes the complete list with the licence texts to `licenses/` in the
application folder. All packages declare MIT or Apache-2.0 and the bundled font is under the SIL Open Font License. Doubtful points to be
clarified in the application:

| Component | Doubt |
| --- | --- |
| `coreclr.dll` and `Microsoft.DiaSymReader.Native.*.dll` of the .NET runtime | Microsoft lists these Windows binaries under the [.NET Library License](https://dotnet.microsoft.com/dotnet_library_license.htm), not MIT ([source](https://github.com/dotnet/core/blob/main/license-information-windows.md)). The rest of the runtime is MIT. It is the platform runtime and may count as a system library; the alternative is an installer that requires an installed .NET runtime. |
| `msalruntime.dll` (package Microsoft.Identity.Client.NativeInterop 0.20.8) | The package is MIT-licensed and so may be distributed, but we found no public source code of this native library. It is used only for Microsoft sign-in through Windows; the alternative is sign-in in the browser only. |
| `av_libglesv2.dll` (ANGLE), `libSkiaSharp.dll`, `libHarfBuzzSharp.dll`, `e_sqlite3.dll` | Open-source libraries, but native builds made by the package authors. |

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the
person installing or operating it.

It connects to the mail servers and sign-in services of the accounts you set up, and it looks up server settings when you ask
for it in the account wizard. There is no telemetry and no update check. Details: [privacy.md](privacy.md). If the application
crashes, Windows Error Reporting may send a report to Microsoft according to your Windows settings; that is a function of
Windows and the .NET runtime.

## Reporting a problem

Report a file that is signed in the name of this project but does not come from it, or any other violation of this policy,
through [private vulnerability reporting](https://github.com/shaarkys/MailMonitor/security/advisories/new), and to SignPath
Foundation at the address given in its [terms](https://signpath.org/terms).
