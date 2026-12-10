# Development guide

This guide covers setting up a development environment, building, testing and running MailMonitor (provisional name), configuring developer OAuth registrations, and common problems. The engineering rules are in [../AGENTS.md](../AGENTS.md).

## 1. Environment setup

### 1.1 .NET SDK

[`global.json`](../global.json) pins **SDK 10.0.405** with `rollForward: latestFeature`, so any 10.0 SDK at feature band 10.0.4xx (patch 405 or later) or a later 10.0 feature band is accepted. Previews are not allowed. Check with:

```shell
dotnet --version
```

Install options:

- **System-wide installer or package manager.** Download the .NET 10 SDK from <https://dotnet.microsoft.com/download/dotnet/10.0>, or on Windows use `winget install Microsoft.DotNet.SDK.10`. On Linux use your distribution's packages or Microsoft's package feed; on macOS the official installer.
- **User-local install without administrator rights.** Use Microsoft's `dotnet-install` scripts (<https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script>):

  Windows (PowerShell):

  ```powershell
  Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$env:TEMP\dotnet-install.ps1"
  & "$env:TEMP\dotnet-install.ps1" -Version 10.0.405
  ```

  The default install directory is `%LOCALAPPDATA%\Microsoft\dotnet`. Either add it to `PATH` for your user, or call it by full path, for example `& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" build MailMonitor.slnx`.

  Linux and macOS (bash):

  ```bash
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --version 10.0.405
  export PATH="$HOME/.dotnet:$PATH"
  ```

  The scripts can also read the version from the repository: `-JSonFile global.json` (PowerShell) or `--jsonfile global.json` (bash).

Review downloaded scripts before running them, and only download them from the official URLs above.

### 1.2 Recommended settings

- On a non-English OS, set `DOTNET_CLI_UI_LANGUAGE=en` so build and test output is in English (easier to search and to share in issues). `DOTNET_NOLOGO=1` hides the first-run banner.
- IDE: any editor with C# support (Visual Studio 2026, JetBrains Rider, or VS Code with the C# Dev Kit). Avalonia offers IDE extensions for XAML preview; they are optional.
- Avalonia Dev Tools are optional and need a license for commercial use; they must never ship in Release builds ([architecture/dependencies.md](architecture/dependencies.md) §3).

### 1.3 Version control

There is no Git repository yet. When you create one, start with the current tree and keep the provided [`.gitignore`](../.gitignore), which already excludes build output, `*.local.json` developer configuration, databases, logs and `PopMan.ini` files.

## 2. Build, test and run

All commands run from the repository root.

```shell
dotnet restore MailMonitor.slnx
dotnet build MailMonitor.slnx
dotnet build MailMonitor.slnx -c Release
```

- `TreatWarningsAsErrors` is on: any warning fails the build.
- NuGet audit runs on restore and reports known vulnerabilities in direct and transitive packages.
- Product name: `dotnet build MailMonitor.slnx -p:ProductName=OtherName` changes the product, company and derived identity. The executable name is set in `src/MailMonitor.Desktop/MailMonitor.Desktop.csproj` (`AssemblyName`).

### Tests

The test projects are xUnit v3 self-hosted executables running on **Microsoft.Testing.Platform**, selected in `global.json` (`"test": { "runner": "Microsoft.Testing.Platform" }`). With this runner, `dotnet test` takes `--project` or `--solution` instead of a positional path.

```shell
dotnet test --solution MailMonitor.slnx
dotnet test --project tests/MailMonitor.Core.Tests
dotnet test --project tests/MailMonitor.Infrastructure.Tests
dotnet test --project tests/MailMonitor.Security.Tests
dotnet test --project tests/MailMonitor.Desktop.Tests
```

A test project can also be run directly, which is handy for debugging: `dotnet run --project tests/MailMonitor.Core.Tests`. Pass runner options after `--`; list them with `dotnet run --project tests/MailMonitor.Core.Tests -- --help`.

| Test project | Covers |
| --- | --- |
| `MailMonitor.Core.Tests` | Core model, Application services, mock provider |
| `MailMonitor.Infrastructure.Tests` | Configuration store, SQLite cache, logging |
| `MailMonitor.Security.Tests` | Secret store, redaction, safe text and link handling |
| `MailMonitor.Desktop.Tests` | View models and headless Avalonia UI tests |

### Run the app

```shell
dotnet run --project src/MailMonitor.Desktop
```

### Isolated output for parallel work

If several people or agents build the same working tree at the same time, give each one its own output directory so builds do not overwrite each other:

```shell
dotnet build MailMonitor.slnx --artifacts-path <private-dir>
dotnet test --project tests/MailMonitor.Core.Tests --artifacts-path <private-dir>
dotnet run --project src/MailMonitor.Desktop --artifacts-path <private-dir>
```

Do not run `dotnet clean` on a shared tree.

## 3. Demo mode with mock accounts

Phase 1 has no real provider integration. The app runs against the **mock provider** (`MailMonitor.Providers.Mock`, protocol `Mock`), a deterministic, in-process source of synthetic accounts, folders and messages. It makes no network connections and needs no credentials, so it is safe for demos, UI work and tests.

- The synthetic data uses reserved domains (`example.com` and similar). It never contains real addresses or content.
- The mock provider can simulate provider behaviour that is hard to reproduce with real servers (capabilities, read-only rejection, failures, throttling, ambiguous operation outcomes). See its tests in `tests/MailMonitor.Core.Tests` for the scenarios it supports.
- How the demo accounts are created on first start, and how to reset them, is recorded in [implementation-status.md](implementation-status.md). Deleting the app data directory (or the application folder data in portable mode) always resets the app to a clean first start.

### Portable mode for development

Create an empty file named `portable.flag` next to the built executable (in the build output folder) to keep configuration, cache and logs in that folder instead of your user profile. This is useful to keep experiments isolated. Remove the file to go back to normal mode.

## 4. Developer OAuth registrations

Phase 1 does not sign in to any provider. From Phase 3 (Microsoft) and Phase 4 (Google), contributors who test real sign-in need **their own** developer registrations. Never use client IDs from Thunderbird, Outlook, PopMan or any other application.

- **Microsoft:** register an app in your own Entra dev tenant with the "Mobile and desktop applications" platform, redirect URIs `http://localhost` and `ms-appx-web://microsoft.aad.brokerplugin/{client_id}`, delegated `Mail.Read` / `Mail.ReadWrite` and `offline_access`, and no client secret. Step by step: [authentication/microsoft.md](authentication/microsoft.md) §3 and §3.1.
- **Google:** create a dedicated Google Cloud project, enable the Gmail API, configure the consent screen as External/Testing (or a Personal audience project), and create a **Desktop app** OAuth client. Testing-mode grants expire after 7 days. Step by step: [authentication/google.md](authentication/google.md) §5.2 and §8.

How to supply the client IDs to a developer build is defined by the OAuth registry loader in `MailMonitor.Infrastructure` and recorded in [implementation-status.md](implementation-status.md) when it lands. The research proposes user-secrets, environment variables (for example `MAILMONITOR_MS_CLIENT_ID`) or an untracked `*.local.json` file (already excluded by `.gitignore`), plus the in-app advanced mode. Whatever the mechanism:

- client IDs are public identifiers, but **never commit** developer registrations, client secrets, tokens or test-account passwords;
- use dedicated test accounts, never your production mailbox, for anything that changes mailbox state.

## 5. Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| `A compatible .NET SDK was not found` or `global.json` version error | Install SDK 10.0.405 or a later 10.0 feature band (§1.1). If you installed user-locally, make sure that `dotnet` on `PATH` is the user-local one, or call it by full path. |
| Tool output is in another language | Set `DOTNET_CLI_UI_LANGUAGE=en`. |
| Build fails on a warning (`error CAxxxx`, `error CS8xxx`) | Warnings are errors by design. Fix the cause. Suppress only with a narrow, justified suppression (AGENTS.md §5). |
| Restore fails with a `NU190x` vulnerability warning | NuGet audit found an advisory. Do not disable the audit: update or pin the affected package centrally in `Directory.Packages.props` and document it in [architecture/dependencies.md](architecture/dependencies.md). |
| `dotnet test` rejects a positional project path or VSTest options | The repository uses Microsoft.Testing.Platform. Use `dotnet test --project <path>` or `--solution MailMonitor.slnx`, and pass runner options after `--`. |
| Build fails with "file is being used by another process" for `MailMonitor.exe` or a DLL | The app (or a test host) is still running from the output folder. Exit it, including from the tray once that exists, or build into a separate `--artifacts-path`. |
| Random build errors while someone else is building the same tree | Concurrent builds share `bin/` and `obj/`. Use a private `--artifacts-path`. |
| A compile error appears in a file you did not change | Possibly another contributor's work in progress in a shared tree. Do not edit their file; retry later or ask. |
| App reports that the credential store is unavailable | The OS vault could not be used. On Windows check that you run as a normal user with a loaded profile (not as a service). By design there is no plaintext fallback. |
| App refuses to start because the configuration is newer | The configuration was written by a newer build. Use that build, or move the configuration file away to start fresh. The app never overwrites a newer configuration. |
| App starts with unexpected old state | Delete the app data directory (or the portable data next to the executable) to get a clean first start. |
| Headless UI tests fail to start | Check decision D6 in [backlog.md](backlog.md): compatibility of `Avalonia.Headless.XUnit` with the xunit.v3 version in use is still to be confirmed. |
