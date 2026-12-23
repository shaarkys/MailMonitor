#Requires -Version 7.4
<#
.SYNOPSIS
  Writes <Name>-<Version>-SHA256SUMS.txt (sha256sum format) for every file in the asset folder. Run it after signing.
  The update feeds are checked as well: the package hash in each feed must match the package.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$AssetDirectory, [Parameter(Mandatory)][string]$Version)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-SemVer $Version
$AssetDirectory = (Resolve-Path -LiteralPath $AssetDirectory).Path

foreach ($feed in Get-ChildItem -LiteralPath $AssetDirectory -Filter 'releases.*.json') {
    foreach ($asset in (Get-Content -LiteralPath $feed.FullName -Raw | ConvertFrom-Json).Assets) {
        $package = Join-Path $AssetDirectory $asset.FileName
        if (-not (Test-Path -LiteralPath $package)) { throw "$($feed.Name) names '$($asset.FileName)', which is missing." }
        if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ine $asset.SHA256) { throw "$($feed.Name): the hash of '$($asset.FileName)' does not match." }
    }
}

$name = Get-ChecksumName (Get-ProductIdentity) $Version
$lines = Get-ChildItem -LiteralPath $AssetDirectory -File | Where-Object Name -NE $name | Sort-Object Name |
    ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)" }
if (-not $lines) { throw 'There are no assets.' }
[IO.File]::WriteAllText((Join-Path $AssetDirectory $name), ($lines -join "`n") + "`n")
Write-Host "Checksums of $(@($lines).Count) files written to $name."
