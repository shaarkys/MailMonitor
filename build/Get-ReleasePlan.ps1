#Requires -Version 7.4
<#
.SYNOPSIS
  Decides what the release workflow does: version, prerelease, publishing. Input comes only from environment
  variables, output goes to GITHUB_OUTPUT. Fails closed: a stable version must be signed, and the
  project has no code signing yet, so only prereleases pass.
#>
[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'Common.ps1')

$isTag = $env:EVENT_NAME -ceq 'push' -and $env:REF_TYPE -ceq 'tag'
if ($isTag) {
    if ($env:REF_NAME -cnotmatch '\Av') { throw 'A release tag must start with "v".' }
    $version = $env:REF_NAME.Substring(1)
}
elseif ($env:EVENT_NAME -ceq 'workflow_dispatch') { $version = $env:INPUT_VERSION }
else { throw "Unexpected event '$($env:EVENT_NAME)'." }
Assert-SemVer $version
$prerelease = Test-Prerelease $version

if (-not $prerelease) {
    # A dry run is refused as well: the release text of a stable version cannot be written without signing.
    throw "Version $version is a stable version and must be signed, but the project has no code signing. Use a prerelease version such as $version-beta.1."
}

$plan = [ordered]@{
    version    = $version
    prerelease = "$prerelease".ToLowerInvariant()
    publish    = "$isTag".ToLowerInvariant()
}
$lines = $plan.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }
$lines | Write-Host
if ($env:GITHUB_OUTPUT) { $lines | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8NoBOM }
if ($isTag) { Write-Host '::warning::This prerelease will be published UNSIGNED.' }
