#Requires -Version 7.4
<#
.SYNOPSIS
  Decides what the release workflow does: version, prerelease, signing, publishing. Input comes only from environment
  variables, output goes to GITHUB_OUTPUT. Fails closed: a stable version cannot be released without code signing.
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

$settings = 'SIGNPATH_API_TOKEN', 'SIGNPATH_ORGANIZATION_ID', 'SIGNPATH_PROJECT_SLUG', 'SIGNPATH_SIGNING_POLICY_SLUG',
    'SIGNPATH_APP_ARTIFACT_CONFIGURATION_SLUG', 'SIGNPATH_INSTALLER_ARTIFACT_CONFIGURATION_SLUG'
$missing = @($settings | Where-Object { [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($_)) })
$configured = $missing.Count -eq 0
if (-not $configured -and $missing.Count -lt $settings.Count) {
    throw "Code signing is only partly configured. Missing: $($missing -join ', '). See docs/deployment/releasing.md."
}

# A dry run is signed only on request, because every signing request needs a manual approval.
$sign = $isTag ? $configured : ($env:INPUT_SIGN -ceq 'true')
if ($sign -and -not $configured) { throw 'Signing was requested, but code signing is not configured. See docs/deployment/releasing.md.' }
if ($isTag -and -not $prerelease -and -not $sign) {
    throw "Version $version is a stable release and must be signed, but code signing is not configured. Only prerelease versions such as $version-beta.1 may be published unsigned."
}
if (-not $isTag -and -not $prerelease -and -not $sign) {
    # Checked here because the release text of a stable version cannot be written without signing, long after the build.
    throw "An unsigned dry run needs a prerelease version such as 0.0.0-dryrun.1, not $version. Or tick the signing option."
}

$plan = [ordered]@{
    version    = $version
    prerelease = "$prerelease".ToLowerInvariant()
    sign       = "$sign".ToLowerInvariant()
    publish    = "$isTag".ToLowerInvariant()
}
$lines = $plan.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }
$lines | Write-Host
if ($env:GITHUB_OUTPUT) { $lines | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8NoBOM }
if ($isTag -and -not $sign) { Write-Host '::warning::This prerelease will be published UNSIGNED.' }
