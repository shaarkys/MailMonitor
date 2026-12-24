# Releasing

How a version gets from the source code to a signed download on GitHub. Decision: [ADR 0013](../adr/0013-packaging-and-updates.md).
What users get: [windows.md](windows.md). Workflows: [ci.yml](../../.github/workflows/ci.yml) (every push to `main` and every
pull request) and [release.yml](../../.github/workflows/release.yml).

> **State on 2026-12-24:** CI and a complete dry run of the release workflow, including the smoke test,
> passed on GitHub. Nothing has been signed yet, so the signing steps are untested.

## 1. Versions

| Tag | Result |
| --- | --- |
| `v1.2.3` | Stable release. **Must be signed**: the workflow stops when code signing is not configured or any signature is missing or invalid. |
| `v1.2.3-beta.1` (any version with a hyphen) | GitHub prerelease. Signed when code signing is configured, otherwise published as **UNSIGNED PREVIEW**. |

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

1. **Changelog.** Run `pwsh ./build/Prepare-Release.ps1 -Version 0.1.0-beta.1`. It moves the `[Unreleased]` entries of
   `CHANGELOG.md` into a dated section and changes nothing else. Read the section: it becomes the text of the release.
2. **Commit and push** to `main`:

   ```shell
   git status
   git add CHANGELOG.md
   git commit -m "Release 0.1.0-beta.1"
   git push
   ```

   `git status` must show only `CHANGELOG.md`; commit other work separately first. Then wait until the CI run on the
   repository's **Actions** tab is green.
3. **Tag and push the tag:**

   ```shell
   git tag v0.1.0-beta.1
   git push origin v0.1.0-beta.1
   ```

   This starts the *Release* workflow. Watch it on the **Actions** tab.

4. **Approve twice** in SignPath when signing is configured: first the application, then the setup programs. Each job waits
   5 hours and 30 minutes. If you miss it, use *Re-run failed jobs* in GitHub; this creates a new signing request.
5. **Check** the release page. To withdraw a version, delete the release, and publish a fix under a new version. Never reuse a tag.

### When a release run fails

Nothing is published unless every earlier job succeeded. Open the run on the **Actions** tab, click the red job and read the
last lines of the red step.

- **Temporary problem** (download, network, GitHub outage, missed approval): *Re-run jobs* > *Re-run failed jobs*, within 7
  days, while the files of the earlier jobs are kept. If the last job failed, first delete a leftover draft on the releases page.
- **Setting missing or wrong** (secret, variable): correct it, then *Re-run all jobs*.
- **Error in the code, scripts or changelog:** fix it, add an entry about the fix under `[Unreleased]` in `CHANGELOG.md`
  (`Prepare-Release.ps1` refuses an empty section), and release the **next** version number, for example `0.1.0-beta.2`, from
  step 1. Leave the failed tag alone; a tag without a release does no harm. A dry run (section 4) checks the fix first.

What the workflow does:

| Job | Steps |
| --- | --- |
| Check version and signing | Tag on `main`, SemVer, changelog section present, signing configured. Fails before anything is built. |
| Build and test | Restore, build, all tests, self-contained publish for x64 and ARM64. |
| Sign the application | Only our own `MailMonitor*` binaries go to SignPath. |
| Build installers | Checks every signature, then builds the setup programs, update packages and portable ZIPs from the signed files. |
| Sign the installers | The two setup programs. Velopack's own tool also signs the setup program as its last step, after the package was appended, so the order is the same. |
| Verify and smoke test | Checks the signatures in the setup programs, packages and ZIPs. Installs the final x64 setup silently on the runner, starts the application, uninstalls it silently and checks that user data is still there and the autostart entry is gone. Then checksums and the release text. |
| Create the release | The only job with write access. Checks the checksums and runs `gh release create`. |

The ARM64 setup is built and checked, but not installed: that needs a real ARM64 computer.

## 4. Dry run

GitHub > Actions > Release > *Run workflow*. It does the same work for the version you type (use one with a hyphen, such as
`0.0.1-dryrun.1`), takes the notes from `[Unreleased]` when needed, and stores the result as the workflow artifacts
`release-assets` and `release-body`. It can never publish. It is unsigned unless you tick the signing option, which needs the
two approvals. Without signing only a version with a hyphen is accepted.

Local build, without signing (Windows, PowerShell 7.4 or later):

```powershell
./build/Build-Installer.ps1 -Version 0.1.0-local.1 -Runtime win-x64 -OutputDirectory ./artifacts/release -UnreleasedNotes
```

The result is in `artifacts/release/assets`. Do not publish locally built files.

## 5. Get code signing (SignPath Foundation)

Signing is free for open-source projects. The certificate belongs to SignPath Foundation. Read the
[terms](https://signpath.org/terms) first; the foundation decides whether to accept a project, and asks for some
public reputation of a program that is distributed as an executable. A new project may be refused at first.

1. **Requirements.** Public repository, MIT licence, README that describes the functions, the *Code signing policy* section in
   the README and [../code-signing-policy.md](../code-signing-policy.md): all prepared. Turn on two-factor authentication for GitHub.
2. **Publish a first unsigned preview** (section 3 with `v0.1.0-beta.1`). SignPath requires a release in the form to be signed.
3. **Apply** at <https://signpath.org/apply>. Repository `https://github.com/shaarkys/MailMonitor`, download page
   `https://github.com/shaarkys/MailMonitor/releases`, licence MIT. Mention the doubtful components listed in the
   [policy](../code-signing-policy.md#third-party-components).
4. **After acceptance**, in SignPath (turn on multi-factor authentication there too):
   1. Add the predefined trusted build system **GitHub.com** to the organization and link it to the project
      ([guide](https://docs.signpath.io/trusted-build-systems/github)).
   2. Create two artifact configurations with the contents of [application.xml](../../build/signpath/application.xml) and
      [installer.xml](../../build/signpath/installer.xml). SignPath validates them against its schema when you save them;
      this has not been tried yet.
   3. Check that the release signing policy requires a manual approval and that you are an approver.
   4. Create an API token for a user who may only submit signing requests.
5. **In GitHub** > Settings > Secrets and variables > Actions:

   | Name | Kind | Content |
   | --- | --- | --- |
   | `SIGNPATH_API_TOKEN` | **secret** | The API token |
   | `SIGNPATH_ORGANIZATION_ID` | variable | Organization ID |
   | `SIGNPATH_PROJECT_SLUG` | variable | Project slug |
   | `SIGNPATH_SIGNING_POLICY_SLUG` | variable | Slug of the release signing policy |
   | `SIGNPATH_APP_ARTIFACT_CONFIGURATION_SLUG` | variable | Slug of the configuration from `application.xml` |
   | `SIGNPATH_INSTALLER_ARTIFACT_CONFIGURATION_SLUG` | variable | Slug of the configuration from `installer.xml` |

   Set all six. With only some of them every release fails, so that a typing error cannot lead to an unsigned release.
6. **Test** with a dry run and the signing option. The certificate must be the real one: SignPath's test certificate is not
   trusted by Windows, so the signature check would fail.
7. **Publish** the next version. Afterwards remove the "current status" note from the policy and the notes about
   signing from `README.md`.

How automatic is it? Building, submitting, checking and publishing are automatic. The approvals are not: SignPath Foundation
requires a person to approve every release.

## 6. Rules for changes

- **Package ID and data folder must differ.** Velopack installs into `%LocalAppData%\<package ID>` and deletes that folder when
  it uninstalls or replaces a version. The application keeps its data in `%LocalAppData%\<ProductName>`. The package ID is
  therefore `<ProductName>.App`; the build stops if the two are equal, and reads the ID back from the finished package.
- Never change the package ID or the channel names (`win-x64`, `win-arm64`) after the first release: installed copies could not be updated.
- The Velopack library (`Directory.Packages.props`) and the `vpk` tool (`.config/dotnet-tools.json`) must have the same version; the build checks it.
- Actions are pinned to full commit hashes. Look the hash of a new version up with
  `git ls-remote https://github.com/<owner>/<action> refs/tags/<version>` and update the comment as well.
- If `ProductName` changes, change the files in `build/signpath/` and in SignPath too.
