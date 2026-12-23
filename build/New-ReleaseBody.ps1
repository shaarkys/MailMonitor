#Requires -Version 7.4
<#
.SYNOPSIS
  Prints the text of the GitHub release: signing status, download table and the changelog section of the version.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version, [switch]$Signed, [switch]$UnreleasedNotes)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-SemVer $Version
if (-not $Signed -and -not (Test-Prerelease $Version)) { throw "A stable version ($Version) cannot be described as unsigned." }
$identity = Get-ProductIdentity
$files = "$($identity.ProjectUrl)/releases/download/v$Version"
$source = "$($identity.ProjectUrl)/blob/v$Version"
$notes = & (Join-Path $PSScriptRoot 'Get-ReleaseNotes.ps1') -Version $Version -FallbackToUnreleased:$UnreleasedNotes -LinkBase $source
$setup = { param($rid) $name = Get-SetupName $identity $Version $rid; "[$name]($files/$name)" }
$portable = { param($rid) $name = Get-PortableName $identity $Version $rid; "[$name]($files/$name)" }

if (-not $Signed) {
@"
> [!WARNING]
> **UNSIGNED PREVIEW.** The files of this version have no code signature. Windows SmartScreen will warn about them. Install it only for testing, and compare the SHA-256 checksum first.

"@
}
@"
$($identity.ProductName) is a desktop mail monitor for Windows: it watches IMAP and POP3 mailboxes, announces new mail and lets you preview, filter and delete messages on the server. [What it can do, and what it cannot do yet]($source/README.md).

## Download

| Windows | Installer (per user, no administrator rights) | Portable ZIP |
| --- | --- | --- |
| x64 (most PCs) | $(& $setup 'win-x64') | $(& $portable 'win-x64') |
| ARM64 | $(& $setup 'win-arm64') | $(& $portable 'win-arm64') |

Checksums: ``$($identity.SafeName)-$Version-SHA256SUMS.txt``. The ``.nupkg`` and ``releases.*.json`` files are for a future updater; you do not need them.
Uninstall in Windows Settings > Apps. Your accounts and settings are kept.

## Code signing policy

"@
if ($Signed) { 'Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).' }
@"
Team roles, privacy and what is signed: [Code signing policy]($source/docs/code-signing-policy.md).

## Changes

$notes
"@
