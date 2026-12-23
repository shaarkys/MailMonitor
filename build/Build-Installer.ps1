#Requires -Version 7.4
<#
.SYNOPSIS
  Builds the per-user installer (Velopack), its update feed files and the portable ZIP for one Windows architecture.
.DESCRIPTION
  Works locally and in CI. The steps can run separately, so that the release workflow can sign files between them:
    Publish  dotnet publish (self-contained, untrimmed)      -> <OutputDirectory>/publish/<Runtime>
    Pack     installer, feed and portable ZIP from that folder -> <OutputDirectory>/assets
    All      both, then SHA-256 checksums of the assets
  The setup program is never started by this script. Local builds are not signed.

  Release builds may contain application-owned OAuth registrations (public identifiers). They come from the environment
  variables OAUTH_MICROSOFT_CLIENT_ID, OAUTH_GOOGLE_CLIENT_ID and OAUTH_GOOGLE_CLIENT_SECRET (all optional) and are written
  to oauth-providers.json next to the executable (docs/authentication/overview.md, section 4).
.EXAMPLE
  ./build/Build-Installer.ps1 -Version 0.1.0-local.1 -Runtime win-x64 -OutputDirectory ./artifacts/release -UnreleasedNotes
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string]$Runtime,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('All', 'Publish', 'Pack')][string]$Step = 'All',
    # Accept the [Unreleased] changelog section when the version has none (dry runs and local tests).
    [switch]$UnreleasedNotes
)

. (Join-Path $PSScriptRoot 'Common.ps1')
if (-not $IsWindows) { throw 'The Windows installer can only be built on Windows.' }
Assert-SemVer $Version

$dotnet = Get-DotNet
$identity = Get-ProductIdentity
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$publishDirectory = Join-Path $OutputDirectory "publish/$Runtime"
$workDirectory = Join-Path $OutputDirectory "work/$Runtime"
$assetDirectory = Join-Path $OutputDirectory 'assets'

function Write-OAuthRegistration {
    $providers = @()
    if ($env:OAUTH_MICROSOFT_CLIENT_ID) {
        if ($env:OAUTH_MICROSOFT_CLIENT_ID -notmatch '\A[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\z') { throw 'OAUTH_MICROSOFT_CLIENT_ID is not a client ID (GUID).' }
        $providers += [ordered]@{ id = 'microsoft'; clientId = $env:OAUTH_MICROSOFT_CLIENT_ID }
    }
    if ($env:OAUTH_GOOGLE_CLIENT_ID) {
        if ($env:OAUTH_GOOGLE_CLIENT_ID -notmatch '\A[0-9A-Za-z-]+\.apps\.googleusercontent\.com\z') { throw 'OAUTH_GOOGLE_CLIENT_ID is not a Google client ID.' }
        $google = [ordered]@{ id = 'google'; clientId = $env:OAUTH_GOOGLE_CLIENT_ID }
        if ($env:OAUTH_GOOGLE_CLIENT_SECRET) { $google.clientSecret = $env:OAUTH_GOOGLE_CLIENT_SECRET }
        $providers += $google
    }
    elseif ($env:OAUTH_GOOGLE_CLIENT_SECRET) { throw 'OAUTH_GOOGLE_CLIENT_SECRET is set without OAUTH_GOOGLE_CLIENT_ID.' }

    if (-not $providers) {
        Write-Host 'No application-owned OAuth registration: users need their own client ID for Microsoft and Google sign-in.'
        return
    }
    @{ providers = $providers } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $publishDirectory 'oauth-providers.json') -Encoding utf8NoBOM
    Write-Host "OAuth registrations included: $($providers.id -join ', ')."
}

function Invoke-Publish {
    New-EmptyDirectory $publishDirectory
    # ContinuousIntegrationBuild maps local source paths (and with them the user name) to neutral ones.
    Invoke-Native $dotnet @(
        'publish', $DesktopProject, '--configuration', 'Release', '--runtime', $Runtime, '--self-contained', 'true',
        '--output', $publishDirectory, '--artifacts-path', (Join-Path $OutputDirectory 'obj'),
        "-p:Version=$Version", '-p:PublishTrimmed=false', '-p:PublishSingleFile=false', '-p:ContinuousIntegrationBuild=true',
        # No symbols are shipped; without them the binaries do not contain the path of the build folder either.
        '-p:DebugType=none', '-p:DebugSymbols=false')
    Get-ChildItem -LiteralPath $publishDirectory -Recurse -File -Filter '*.pdb' | Remove-Item -Force
    foreach ($file in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md') {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory $file))) { throw "The published application has no '$file'." }
    }
    & (Join-Path $PSScriptRoot 'New-LicenseBundle.ps1') -PublishDirectory $publishDirectory
    Write-OAuthRegistration
    Assert-Metadata
}

function Assert-Metadata {
    # SignPath enforces the same product name and version in every file we sign.
    foreach ($name in Get-OwnBinary $publishDirectory $identity.AssemblyName) {
        $info = (Get-Item -LiteralPath (Join-Path $publishDirectory $name)).VersionInfo
        if ($info.ProductName -cne $identity.ProductName -or $info.ProductVersion -cne $Version) {
            throw "$name has product '$($info.ProductName)' version '$($info.ProductVersion)', expected '$($identity.ProductName)' '$Version'."
        }
    }
}

function Assert-ToolVersion {
    [xml]$packages = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'Directory.Packages.props') -Raw
    $library = $packages.SelectSingleNode("//PackageVersion[@Include='Velopack']").Version
    $tool = (Get-Content -LiteralPath (Join-Path $RepositoryRoot '.config/dotnet-tools.json') -Raw | ConvertFrom-Json).tools.vpk.version
    if ($library -cne $tool) { throw "The Velopack library ($library) and the vpk tool ($tool) must have the same version." }
}

function Clear-OtherVersion {
    # The checksum file lists everything in the asset folder, so assets of an earlier build of another version must go. Those
    # of the other architecture of this version stay. Files that these scripts did not create are never deleted.
    $current = @(foreach ($rid in 'win-x64', 'win-arm64') { Get-AssetName $identity $Version $rid }) + (Get-ChecksumName $identity $Version)
    $own = "\A(($([regex]::Escape($identity.SafeName))|$([regex]::Escape($identity.PackId)))-.+-(Setup\.exe|Portable\.zip|full\.nupkg|SHA256SUMS\.txt)|releases\.win-(x64|arm64)\.json)\z"
    foreach ($file in Get-ChildItem -LiteralPath $assetDirectory -Force) {
        $keep = $current -ccontains $file.Name
        if ($keep -and $file.Name -like 'releases.*.json') {
            # The feed has the same name in every version.
            $keep = -not @((Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json).Assets.FileName | Where-Object { $current -cnotcontains $_ })
        }
        if ($keep) { continue }
        if ($file.PSIsContainer -or $file.Name -notmatch $own) { throw "'$($file.FullName)' was not created by the build scripts. Remove it or choose another output folder." }
        Write-Host "Removing '$($file.Name)' of another version."
        Remove-Item -LiteralPath $file.FullName
    }
}

function Invoke-Pack {
    if (-not (Test-Path -LiteralPath $publishDirectory)) { throw "'$publishDirectory' does not exist. Run the Publish step first." }
    Assert-ToolVersion
    Assert-Metadata
    if (Test-Path -LiteralPath (Join-Path $publishDirectory 'portable.flag')) { throw 'portable.flag must not be in the installed application.' }

    New-EmptyDirectory $workDirectory
    New-Item -ItemType Directory -Path $assetDirectory -Force | Out-Null
    Clear-OtherVersion
    $setup = Join-Path $assetDirectory (Get-SetupName $identity $Version $Runtime)
    $portable = Join-Path $assetDirectory (Get-PortableName $identity $Version $Runtime)

    $notes = Join-Path $workDirectory 'release-notes.md'
    & (Join-Path $PSScriptRoot 'Get-ReleaseNotes.ps1') -Version $Version -FallbackToUnreleased:$UnreleasedNotes -LinkBase "$($identity.ProjectUrl)/blob/v$Version" |
        Set-Content -LiteralPath $notes -Encoding utf8NoBOM

    # The application without the marker file of New-EmptyDirectory.
    $application = Join-Path $workDirectory $identity.SafeName
    New-Item -ItemType Directory -Path $application | Out-Null
    Get-ChildItem -LiteralPath $publishDirectory | Copy-Item -Destination $application -Recurse

    $channel = Get-ChannelName $Runtime
    $releases = Join-Path $workDirectory 'velopack'
    Push-Location $RepositoryRoot
    try {
        Invoke-Native $dotnet @('tool', 'restore')
        Invoke-Native $dotnet @(
            'vpk', '--yes', '--skip-updates', 'pack',
            '--packId', $identity.PackId, '--packVersion', $Version, '--packDir', $application, '--mainExe', "$($identity.AssemblyName).exe",
            '--packTitle', $identity.ProductName, '--packAuthors', $identity.Authors, '--runtime', $Runtime, '--channel', $channel,
            '--icon', (Join-Path $RepositoryRoot 'src/MailMonitor.Desktop/Assets/MailMonitor.ico'),
            '--releaseNotes', $notes, '--shortcuts', 'StartMenuRoot', '--delta', 'None', '--noPortable', '--outputDir', $releases)
    }
    finally { Pop-Location }

    # The package and the feed keep the names Velopack looks for; the feed holds the package's name, size and hashes.
    $package = "$($identity.PackId)-$Version-$channel-full.nupkg"
    Assert-Package (Join-Path $releases $package)
    Copy-Item -LiteralPath (Join-Path $releases "$($identity.PackId)-$channel-Setup.exe") -Destination $setup -Force
    Copy-Item -LiteralPath (Join-Path $releases $package), (Join-Path $releases "releases.$channel.json") -Destination $assetDirectory -Force

    New-Item -ItemType File -Path (Join-Path $application 'portable.flag') | Out-Null
    if (Test-Path -LiteralPath $portable) { Remove-Item -LiteralPath $portable }
    [IO.Compression.ZipFile]::CreateFromDirectory($application, $portable, [IO.Compression.CompressionLevel]::Optimal, $true)
}

function Assert-Package([string]$Path) {
    # Read the identity back from the package itself: this is the folder name the uninstaller deletes.
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = @($archive.Entries | Where-Object { $_.FullName -notmatch '/' -and $_.Name -like '*.nuspec' })
        if ($entry.Count -ne 1) { throw 'The package has no single manifest.' }
        $reader = [IO.StreamReader]::new($entry[0].Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $names = $archive.Entries.FullName
    }
    finally { $archive.Dispose() }
    if ($manifest.package.metadata.id -cne $identity.PackId) { throw "The package has the id '$($manifest.package.metadata.id)'." }
    Assert-PackIdIsSafe -PackId $manifest.package.metadata.id -ProductName $identity.ProductName
    if ($names -match '(^|/)portable\.flag$') { throw 'The installer package contains portable.flag.' }
}

if ($Step -in 'All', 'Publish') { Invoke-Publish }
if ($Step -in 'All', 'Pack') { Invoke-Pack }
if ($Step -eq 'All') { & (Join-Path $PSScriptRoot 'New-Checksums.ps1') -AssetDirectory $assetDirectory -Version $Version }
if ($Step -ne 'Publish') {
    Get-ChildItem -LiteralPath $assetDirectory -File | Sort-Object Name | Format-Table Name, @{ n = 'MiB'; e = { '{0:N1}' -f ($_.Length / 1MB) } } | Out-Host
}
