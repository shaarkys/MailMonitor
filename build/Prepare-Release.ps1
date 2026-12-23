#Requires -Version 7.4
<#
.SYNOPSIS
  Moves the [Unreleased] entries of CHANGELOG.md into a new dated version section. Changes only that file; no Git commands.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [ValidatePattern('^\d{4}-\d{2}-\d{2}$')][string]$Date = (Get-Date -Format 'yyyy-MM-dd'),
    [string]$ChangelogPath
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-SemVer $Version
if (-not $ChangelogPath) { $ChangelogPath = Join-Path $RepositoryRoot 'CHANGELOG.md' }
$ChangelogPath = (Resolve-Path -LiteralPath $ChangelogPath).Path

$original = [IO.File]::ReadAllText($ChangelogPath)
$newLine = $original.Contains("`r`n") ? "`r`n" : "`n"
$text = $original.ReplaceLineEndings("`n")
if ([regex]::IsMatch($text, "(?m)^## \[$([regex]::Escape($Version))\]")) { throw "CHANGELOG.md already has a section for $Version." }
$heading = [regex]::Matches($text, '(?m)^## \[Unreleased\][^\n]*$')
if ($heading.Count -ne 1) { throw 'CHANGELOG.md must have exactly one "## [Unreleased]" heading.' }

$position = $heading[0].Index + $heading[0].Length
$updated = $text.Insert($position, "`n`n## [$Version] - $Date")
[IO.File]::WriteAllText($ChangelogPath, $updated.ReplaceLineEndings($newLine), [Text.UTF8Encoding]::new($false))
try {
    & (Join-Path $PSScriptRoot 'Get-ReleaseNotes.ps1') -Version $Version -ChangelogPath $ChangelogPath | Out-Null
}
catch {
    [IO.File]::WriteAllText($ChangelogPath, $original, [Text.UTF8Encoding]::new($false))
    throw "There is nothing to release: $($_.Exception.Message) CHANGELOG.md was restored."
}
Write-Host "CHANGELOG.md: [Unreleased] is now [$Version] - $Date. Review it, then commit, push and tag v$Version (docs/deployment/releasing.md)."
