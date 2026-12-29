# Releasing

How a version gets from the source code to a download on GitHub. Decision: [ADR 0013](../adr/0013-packaging-and-updates.md).
What users get: [windows.md](windows.md). Workflows: [ci.yml](../../.github/workflows/ci.yml) (every push to `main` and every
pull request) and [release.yml](../../.github/workflows/release.yml).

> **No code signing (2026-12-24):** SignPath Foundation declined the project, and no other way has been chosen. Only unsigned
> prereleases can be published.

## 1. Versions

| Tag | Result |
| --- | --- |
| `v1.2.3` | Stable release. **Refused**: it must be signed, and the project has no code signing yet. |
| `v1.2.3-beta.1` (any version with a hyphen) | GitHub prerelease, published as **UNSIGNED PREVIEW**. |

The version comes from the tag. Tags must be on `main` and follow [Semantic Versioning](https://semver.org/) (no `+build` part).

## 2. Set up the GitHub repository once

You need Git and PowerShell 7.4 or later (`winget install Git.Git Microsoft.PowerShell`, then open a new terminal and check
`pwsh --version`). Run all commands in the repository folder.

**Keep your e-mail address private.** Every commit contains the author's address, and a public repository shows it to everybody.
On GitHub: your picture > Settings > Emails, turn on **Keep my email addresses private** and **Block command line pushes that
expose my email**. The page shows your `…@users.noreply.github.com` address. On every computer and in every new clone, use it:

```shell
git config user.name shaarkys
git config user.email "<your address>@users.noreply.github.com"
git log --all --format="%ae %ce" | sort -Unique
```

The last command (PowerShell) lists the addresses in all commits. Only `noreply` addresses may appear before you push.

1. Create the public repository `shaarkys/MailMonitor` at <https://github.com/new>. Leave it empty: no README, licence or
   `.gitignore`, because the project has them. Then push (Git opens the browser for the GitHub sign-in the first time):

   ```shell
   git remote add origin https://github.com/shaarkys/MailMonitor.git
   git push -u origin main
   ```
2. Settings > Security (Advanced Security): enable **Private vulnerability reporting**. [SECURITY.md](../../SECURITY.md) sends reporters there.
3. Settings > Actions > General > Workflow permissions: **Read repository contents**. The job that publishes asks for more itself.
4. Recommended: a ruleset for `main` (no force push, no deletion) and one for tags `v*` (no update, no deletion).
5. Optional, for Microsoft and Google sign-in without a client ID of the user's own: Settings > Secrets and variables > Actions.
   Register the applications first ([../authentication/overview.md](../authentication/overview.md)).

   | Name | Kind | Content |
   | --- | --- | --- |
   | `OAUTH_MICROSOFT_CLIENT_ID` | variable | Client ID of the project's Entra registration |
   | `OAUTH_GOOGLE_CLIENT_ID` | variable | Client ID of the project's Google Desktop client |
   | `OAUTH_GOOGLE_CLIENT_SECRET` | secret | Google's Desktop-client "secret". It ends up in every download and protects nothing; it is kept as a secret only so that it is not in the logs. |

   The build writes them to `oauth-providers.json` next to the executable. Without them that file is not created.

## 3. Publish a version

1. **Changelog.** Run `pwsh ./build/Prepare-Release.ps1 -Version 0.2.0-beta.1`. It moves the `[Unreleased]` entries of
   `CHANGELOG.md` into a dated section and changes nothing else. Read the section: it becomes the text of the release.
2. **Commit and push** to `main`:

   ```shell
   git status
   git add CHANGELOG.md
   git commit -m "Release 0.2.0-beta.1"
   git push
   ```

   `git status` must show only `CHANGELOG.md`; commit other work separately first. Then wait until the CI run on the
   repository's **Actions** tab is green.
3. **Tag and push the tag:**

   ```shell
   git tag v0.2.0-beta.1
   git push origin v0.2.0-beta.1
   ```

   This starts the *Release* workflow. Watch it on the **Actions** tab.

4. **Check** the release page. To withdraw a version, delete the release, and publish a fix under a new version. Never reuse a tag.

### When a release run fails

Nothing is published unless every earlier job succeeded. Open the run on the **Actions** tab, click the red job and read the
last lines of the red step.

- **Temporary problem** (download, network, GitHub outage): *Re-run jobs* > *Re-run failed jobs*, within 7
  days, while the files of the earlier jobs are kept. If the last job failed, first delete a leftover draft on the releases page.
- **Setting missing or wrong** (secret, variable): correct it, then *Re-run all jobs*.
- **Error in the code, scripts or changelog:** fix it, add an entry about the fix under `[Unreleased]` in `CHANGELOG.md`
  (`Prepare-Release.ps1` refuses an empty section), and release the **next** version number, for example `0.2.0-beta.2`, from
  step 1. Leave the failed tag alone; a tag without a release does no harm. A dry run (section 4) checks the fix first.

What the workflow does:

| Job | Steps |
| --- | --- |
| Check the version | Tag on `main`, SemVer, prerelease, changelog section present. Fails before anything is built. |
| Lint and test | `cargo clippy` and all tests. |
| Build installer and portable ZIP | For x64 and ARM64: release build, setup program, update package, portable ZIP, SBOM. |
| Install, start and uninstall | On a clean Windows machine for x64 and one for ARM64: installs the final setup silently, starts the application, uninstalls it silently and checks that user data is still there and the autostart entry is gone. |
| Check the files | Contents of the setup programs, packages and ZIPs. Then checksums and the release text. |
| Create the release | The only job with write access. Checks the checksums and runs `gh release create`. |

## 4. Dry run

GitHub > Actions > Release > *Run workflow*. It does the same work for the version you type (use one with a hyphen, such as
`0.0.1-dryrun.1`), takes the notes from `[Unreleased]` when needed, and stores the result as the workflow artifacts
`release-assets` and `release-body`. It can never publish.

Local build ([requirements](../development.md#packages)):

```powershell
./build/Build-Installer.ps1 -Version 0.2.0-local.1 -Runtime win-x64 -OutputDirectory ./artifacts/release -UnreleasedNotes
```

The result is in `artifacts/release/assets`. Do not publish locally built files.

## 5. If code signing becomes possible

The files must be signed in two rounds, the application before packing and the setup programs after it, and every signature
checked before publishing. The Git history before 0.1.0-beta.3 contains such a workflow for SignPath (it was never run). A stable
version may be allowed in `build/Get-ReleasePlan.ps1` only together with these checks.

## 6. Rules for changes

- **Package ID and data folder must differ.** Velopack installs into `%LocalAppData%\<package ID>` and deletes that folder when
  it uninstalls or replaces a version. The application keeps its data in `%LocalAppData%\<ProductName>`. The package ID is
  therefore `<ProductName>.App`; the build stops if the two are equal, and reads the ID back from the finished package.
- Never change the package ID or the channel names (`win-x64`, `win-arm64`) after the first release: installed copies could not be updated.
- The program answers the calls of the Velopack installer itself (`rust/crates/platform/src/installer.rs`). When `vpk` (`.config/dotnet-tools.json`) is updated, the installation test of a dry run has to pass.
- Actions are pinned to full commit hashes. Look the hash of a new version up with
  `git ls-remote https://github.com/<owner>/<action> refs/tags/<version>` and update the comment as well.
