#Requires -Version 7.4
<#
.SYNOPSIS
  Prints the CHANGELOG.md section of a version (without its heading). Fails when the section is missing or empty.
.PARAMETER Version
  The version as written in the heading, for example 1.2.3 for "## [1.2.3] - 2026-01-31".
.PARAMETER FallbackToUnreleased
  Use the [Unreleased] section when the version has none. For dry runs and local test builds only.
.PARAMETER LinkBase
  Rewrites relative Markdown links to this base URL, for example https://github.com/owner/repo/blob/v1.2.3.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$ChangelogPath,
    [switch]$FallbackToUnreleased,
    [string]$LinkBase
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-SemVer $Version
if (-not $ChangelogPath) { $ChangelogPath = Join-Path $RepositoryRoot 'CHANGELOG.md' }
$text = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $ChangelogPath).Path).ReplaceLineEndings("`n")

function Get-Section([string]$Name) {
    $match = [regex]::Match($text, "(?ms)^## \[$([regex]::Escape($Name))\][^\n]*\n(?<body>.*?)(?=^## |^\[[^\]]+\]: |\z)")
    if (-not $match.Success) { return $null }
    # A section of headings without any entry counts as empty.
    $hasContent = $match.Groups['body'].Value -split "`n" | Where-Object { $_.Trim() -and $_ -notmatch '^#' }
    return $hasContent ? $match.Groups['body'].Value.Trim() : ''
}

$notes = Get-Section $Version
if ($null -eq $notes -and $FallbackToUnreleased) {
    $notes = Get-Section 'Unreleased'
    # Right after a release that section is empty; a dry run must still work then.
    if ($notes -ceq '') { $notes = '_No unreleased changes._' }
}
if ($null -eq $notes) { throw "CHANGELOG.md has no section for version $Version. Run build/Prepare-Release.ps1 first." }
if (-not $notes) { throw "The CHANGELOG.md section for version $Version is empty." }
if ($LinkBase) {
    $notes = [regex]::Replace($notes, '\]\((?![a-zA-Z][a-zA-Z0-9+.-]*:|#|/)(?<path>[^)\s]+)\)', "](" + $LinkBase.TrimEnd('/').Replace('$', '$$') + '/${path})')
}
$notes
