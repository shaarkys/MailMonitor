#Requires -Version 7.4
<#
.SYNOPSIS
  Builds the installer (Velopack), the update package, the portable ZIP and the SBOM for one Windows architecture.
.DESCRIPTION
  Steps, also usable one by one:
    Build    cargo build --release, licences, OAuth registration  -> <OutputDirectory>/publish/<Runtime>
    Pack     installer, package, portable ZIP and SBOM            -> <OutputDirectory>/assets
    All      both, then the checksums
  The setup program is never started and nothing is published or signed. The .NET SDK is needed only for the packaging tool
  (vpk). Needs cargo-about and cargo-cyclonedx on PATH.

  Toolchain 'msvc' is the one for releases. 'gnullvm' builds win-arm64 on a PC without the ARM64 tools of Visual Studio; it
  needs llvm-mingw on PATH.

  Optional environment variables with application-owned OAuth registrations: OAUTH_MICROSOFT_CLIENT_ID,
  OAUTH_GOOGLE_CLIENT_ID, OAUTH_GOOGLE_CLIENT_SECRET. They are written to oauth-providers.json next to the executable.
.EXAMPLE
  ./build/Build-Installer.ps1 -Version 0.2.0-local.1 -Runtime win-x64 -OutputDirectory ./artifacts/release -UnreleasedNotes
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string]$Runtime,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('All', 'Build', 'Pack')][string]$Step = 'All',
    [ValidateSet('msvc', 'gnullvm')][string]$Toolchain = 'msvc',
    [string]$TargetDirectory,
    [switch]$UnreleasedNotes
)

. (Join-Path $PSScriptRoot 'Common.ps1')
if (-not $IsWindows) { throw 'The Windows installer can only be built on Windows.' }
Assert-SemVer $Version

$identity = Get-ProductIdentity
$product = $identity.AssemblyName
$workspace = Join-Path $RepositoryRoot 'rust'
$resolve = { param($path) $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path) }
$OutputDirectory = & $resolve $OutputDirectory
$TargetDirectory = $TargetDirectory ? (& $resolve $TargetDirectory) : (Join-Path $workspace 'target')
$triple = "$($Runtime -eq 'win-x64' ? 'x86_64' : 'aarch64')-pc-windows-$Toolchain"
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

function Invoke-Build {
    # The compilation takes long, so a missing tool must show before it.
    $tools = 'cargo', 'cargo-about', 'cargo-cyclonedx' + @(if ($Runtime -eq 'win-arm64' -and $Toolchain -eq 'msvc') { 'clang' })
    foreach ($tool in $tools) {
        if (-not (Get-Command $tool -CommandType Application -ErrorAction Ignore)) { throw "'$tool' was not found on PATH (docs/development.md)." }
    }
    New-EmptyDirectory $publishDirectory
    $saved = @{}
    # Paths in panic messages would contain the user name.
    $cargoHome = $env:CARGO_HOME ? $env:CARGO_HOME : (Join-Path $HOME '.cargo')
    # The generated window code lies in the target directory. The last matching prefix wins.
    $remap = "--remap-path-prefix=$cargoHome=cargo --remap-path-prefix=$workspace=. --remap-path-prefix=$TargetDirectory=target"
    $revision = (& git -C $RepositoryRoot rev-parse HEAD 2>$null)
    $settings = @{ MAILMONITOR_VERSION = $Version; MAILMONITOR_SOURCE_REVISION = $revision; RUSTFLAGS = $remap }
    # RUSTFLAGS replaces the flags of .cargo/config.toml, so the static runtime is repeated.
    if ($Toolchain -eq 'msvc') { $settings.RUSTFLAGS += ' -Ctarget-feature=+crt-static' }
    else {
        $settings.CC_aarch64_pc_windows_gnullvm = 'aarch64-w64-mingw32-clang'
        $settings.AR_aarch64_pc_windows_gnullvm = 'llvm-ar'
        $settings.CARGO_TARGET_AARCH64_PC_WINDOWS_GNULLVM_LINKER = 'aarch64-w64-mingw32-clang'
        $settings.WINDRES = 'aarch64-w64-mingw32-windres'
        $settings.RUSTFLAGS += ' -Ctarget-feature=+crt-static'
    }
    foreach ($name in $settings.Keys) { $saved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $settings[$name]) }
    Push-Location $workspace
    try {
        Invoke-Native cargo @('build', '--release', '--locked', '--package', 'mailmonitor-desktop', '--target', $triple, '--target-dir', $TargetDirectory)
        # Help > About shows this file. The icons come from the repository's own notices.
        $notices = Join-Path $publishDirectory 'THIRD-PARTY-NOTICES.md'
        Invoke-Native cargo @('about', 'generate', '--locked', '--fail', '--output-file', $notices, 'about.hbs')
        $icons = [regex]::Match((Get-Content -LiteralPath (Join-Path $RepositoryRoot 'THIRD-PARTY-NOTICES.md') -Raw), '(?s)## Fluent UI System Icons.*?(?=\n## )')
        if (-not $icons.Success) { throw 'THIRD-PARTY-NOTICES.md has no section about the icons.' }
        # Slint publishes its licence text only in its repository, not in the crates.
        $slint = Get-Content -LiteralPath (Join-Path $workspace 'licenses/LicenseRef-Slint-Royalty-free-2.0.md') -Raw
        # The WebView2 loader is part of the program (x64) or lies beside it (ARM64); its licence is only in the NuGet package.
        $webView = Get-Content -LiteralPath (Join-Path $workspace 'licenses/Microsoft.Web.WebView2.txt') -Raw
        $line = '-' * 78
        Add-Content -LiteralPath $notices -Encoding utf8NoBOM -Value (
            "`n$line`nSlint (slint and i-slint-* crates), https://slint.dev`n`n$slint`n$line`nMicrosoft Edge WebView2 loader, https://aka.ms/webview`n`n$webView`n$line`n$($icons.Value)")
    }
    finally {
        Pop-Location
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    }
    $binaries = Join-Path $TargetDirectory "$triple/release"
    Copy-Item -LiteralPath (Join-Path $binaries "$product.exe") -Destination $publishDirectory
    if ($Toolchain -eq 'gnullvm') {
        # The GNU toolchain cannot link the WebView2 loader statically; without the file the program does not start.
        $loader = Get-ChildItem -Path (Join-Path $binaries 'build') -Recurse -File -Filter 'WebView2Loader.dll' |
            Where-Object { $_.Directory.Name -eq 'arm64' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if (-not $loader) { throw 'WebView2Loader.dll for ARM64 was not found in the build folder.' }
        Copy-Item -LiteralPath $loader.FullName -Destination $publishDirectory
    }
    Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'LICENSE') -Destination (Join-Path $publishDirectory 'LICENSE.txt')
    Write-OAuthRegistration
    Assert-Program
}

function Assert-Program {
    $path = Join-Path $publishDirectory "$product.exe"
    $info = (Get-Item -LiteralPath $path).VersionInfo
    if ($info.ProductName -cne $identity.ProductName -or $info.ProductVersion -cne $Version) {
        throw "$product.exe has product '$($info.ProductName)' version '$($info.ProductVersion)', expected '$($identity.ProductName)' '$Version'."
    }
    # Machine field of the PE header.
    $bytes = [IO.File]::ReadAllBytes($path)
    $machine = [BitConverter]::ToUInt16($bytes, [BitConverter]::ToInt32($bytes, 0x3C) + 4)
    if ($machine -ne ($Runtime -eq 'win-x64' ? 0x8664 : 0xAA64)) { throw "$product.exe is built for another processor (0x$($machine.ToString('X4')))." }
    # The name appears in the import table only when the loader is not linked statically.
    $text = [Text.Encoding]::Latin1.GetString($bytes)
    if ($text.Contains('WebView2Loader.dll') -and -not (Test-Path -LiteralPath (Join-Path $publishDirectory 'WebView2Loader.dll'))) {
        throw 'The program needs WebView2Loader.dll, but the package does not contain it.'
    }
    if ($text.Contains($HOME, [StringComparison]::OrdinalIgnoreCase)) { throw "$product.exe contains the path of the user's profile." }
    foreach ($file in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md') {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory $file))) { throw "The published application has no '$file'." }
    }
}

function Write-Sbom([string]$Path) {
    # cargo-cyclonedx writes beside the manifest; the file is moved so that the source tree stays clean.
    $written = Join-Path $workspace "crates/desktop/$product-sbom-$Runtime.json"
    Push-Location $workspace
    try {
        Invoke-Native cargo @('cyclonedx', '--manifest-path', 'crates/desktop/Cargo.toml', '--format', 'json', '--spec-version', '1.5',
            '--target', ($triple -replace 'gnullvm', 'msvc'), '--no-build-deps', '--override-filename', "$product-sbom-$Runtime")
    }
    finally { Pop-Location }
    # The tool describes every workspace member; only the program is wanted.
    Get-ChildItem -Path (Join-Path $workspace "crates/*/$product-sbom-$Runtime.json") -File |
        Where-Object FullName -NE (Get-Item -LiteralPath $written).FullName | Remove-Item
    # Local paths (and with them the user name) do not belong into a published file.
    $text = [IO.File]::ReadAllText($written)
    Remove-Item -LiteralPath $written
    $uri = 'file:///' + $workspace.Replace('\', '/')
    $text = $text.Replace($uri, 'file:///rust', [StringComparison]::OrdinalIgnoreCase)
    if ($text.Contains($HOME.Replace('\', '/'), [StringComparison]::OrdinalIgnoreCase)) { throw 'The SBOM contains the path of the user profile.' }
    # The version of the package, not of the crate.
    $sbom = $text | ConvertFrom-Json -Depth 100 -DateKind String
    $sbom.metadata.component.name = $product
    $sbom.metadata.component.version = $Version
    [IO.File]::WriteAllText($Path, ($sbom | ConvertTo-Json -Depth 100))
}

function Clear-OtherVersion {
    # The checksum file lists everything in the asset folder, so assets of an earlier build of another version must go. Those
    # of the other architecture of this version stay. Files that these scripts did not create are never deleted.
    $current = @(foreach ($rid in 'win-x64', 'win-arm64') { Get-AssetName $identity $Version $rid }) + (Get-ChecksumName $identity $Version)
    $own = "\A(($([regex]::Escape($identity.SafeName))|$([regex]::Escape($identity.PackId)))-.+-(Setup\.exe|Portable\.zip|full\.nupkg|SBOM\.cdx\.json|SHA256SUMS\.txt)|releases\.win-(x64|arm64)\.json)\z"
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
    if (-not (Test-Path -LiteralPath $publishDirectory)) { throw "'$publishDirectory' does not exist. Run the Build step first." }
    Assert-Program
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
    $dotnet = Get-DotNet
    Push-Location $RepositoryRoot
    try {
        Invoke-Native $dotnet @('tool', 'restore')
        Invoke-Native $dotnet @(
            'vpk', '--yes', '--skip-updates', 'pack',
            '--packId', $identity.PackId, '--packVersion', $Version, '--packDir', $application, '--mainExe', "$($identity.AssemblyName).exe",
            '--packTitle', $identity.ProductName, '--packAuthors', $identity.Authors, '--runtime', $Runtime, '--channel', $channel,
            '--icon', (Join-Path $RepositoryRoot 'rust/crates/desktop/resources/MailMonitor.ico'),
            '--releaseNotes', $notes, '--shortcuts', 'StartMenuRoot', '--delta', 'None', '--noPortable',
            # The program answers the calls of the installer itself, without the Velopack library (ADR 0019).
            '--skipVeloAppCheck', '--outputDir', $releases)
    }
    finally { Pop-Location }

    # The package and the feed keep the names Velopack looks for; the feed holds the package's name, size and hashes.
    $package = "$($identity.PackId)-$Version-$channel-full.nupkg"
    Assert-Package (Join-Path $releases $package)
    Copy-Item -LiteralPath (Join-Path $releases "$($identity.PackId)-$channel-Setup.exe") -Destination $setup -Force
    Copy-Item -LiteralPath (Join-Path $releases $package), (Join-Path $releases "releases.$channel.json") -Destination $assetDirectory -Force

    New-Item -ItemType File -Path (Join-Path $application 'portable.flag') | Out-Null
    if (Test-Path -LiteralPath $portable) { Remove-Item -LiteralPath $portable }
    [IO.Compression.ZipFile]::CreateFromDirectory($application, $portable, [IO.Compression.CompressionLevel]::SmallestSize, $true)
    Write-Sbom (Join-Path $assetDirectory (Get-SbomName $identity $Version $Runtime))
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

if ($Step -in 'All', 'Build') { Invoke-Build }
if ($Step -in 'All', 'Pack') { Invoke-Pack }
if ($Step -eq 'All') { & (Join-Path $PSScriptRoot 'New-Checksums.ps1') -AssetDirectory $assetDirectory -Version $Version }
if ($Step -ne 'Build') {
    Get-ChildItem -LiteralPath $assetDirectory -File | Sort-Object Name | Format-Table Name, @{ n = 'MiB'; e = { '{0:N1}' -f ($_.Length / 1MB) } } | Out-Host
}
