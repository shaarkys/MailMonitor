#Requires -Version 7.4
<#
.SYNOPSIS
  Builds the Rust version of the application for one Windows architecture: installer (Velopack), portable ZIP, SBOM and
  third-party licences.
.DESCRIPTION
  Steps: Build -> <OutputDirectory>/publish/<Runtime>; Pack -> <OutputDirectory>/assets; All -> both, then the checksums.
  The setup program is never started. The packages are not signed. The .NET SDK is needed only for the packaging tool (vpk).
  Needs cargo-about and cargo-cyclonedx on PATH.

  The installer uses the package id of the .NET version: installing one replaces the other, and both use the same settings and
  database, so the user can go back by installing the .NET version again.

  Toolchain 'msvc' is the normal one. 'gnullvm' builds win-arm64 on a PC without the ARM64 tools of Visual Studio; it needs
  llvm-mingw on PATH.

  OAUTH_MICROSOFT_CLIENT_ID, OAUTH_GOOGLE_CLIENT_ID and OAUTH_GOOGLE_CLIENT_SECRET work as in build/Build-Installer.ps1.
.EXAMPLE
  ./rust/build/Build-RustPackages.ps1 -Version 0.1.0-rust.1 -Runtime win-x64 -OutputDirectory ./artifacts/rust
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string]$Runtime,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('All', 'Build', 'Pack')][string]$Step = 'All',
    [ValidateSet('msvc', 'gnullvm')][string]$Toolchain = 'msvc',
    [string]$TargetDirectory
)

. (Join-Path $PSScriptRoot '../../build/Common.ps1')
if (-not $IsWindows) { throw 'The Windows installer can only be built on Windows.' }
Assert-SemVer $Version

$workspace = Join-Path $RepositoryRoot 'rust'
$resolve = { param($path) $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path) }
$OutputDirectory = & $resolve $OutputDirectory
$TargetDirectory = $TargetDirectory ? (& $resolve $TargetDirectory) : (Join-Path $workspace 'target')
$product = 'MailMonitor'
$packId = "$product.App"
Assert-PackIdIsSafe -PackId $packId -ProductName $product
$triple = "$($Runtime -eq 'win-x64' ? 'x86_64' : 'aarch64')-pc-windows-$Toolchain"
$channel = "rust-$Runtime"
$publishDirectory = Join-Path $OutputDirectory "publish/$Runtime"
$workDirectory = Join-Path $OutputDirectory "work/$Runtime"
$assetDirectory = Join-Path $OutputDirectory 'assets'
$baseName = "$product-Rust-$Version-$Runtime"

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
    if (-not $providers) {
        Write-Host 'No application-owned OAuth registration: users need their own client ID for Microsoft and Google sign-in.'
        return
    }
    @{ providers = $providers } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $publishDirectory 'oauth-providers.json') -Encoding utf8NoBOM
    Write-Host "OAuth registrations included: $($providers.id -join ', ')."
}

function Invoke-Build {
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
        # Help > About shows this file. The icons are the only component shared with the .NET version.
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
    if ($info.ProductName -cne $product -or $info.ProductVersion -cne $Version) {
        throw "$product.exe has product '$($info.ProductName)' version '$($info.ProductVersion)', expected '$product' '$Version'."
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

function Invoke-Pack {
    if (-not (Test-Path -LiteralPath $publishDirectory)) { throw "'$publishDirectory' does not exist. Run the Build step first." }
    Assert-Program
    New-EmptyDirectory $workDirectory
    New-Item -ItemType Directory -Path $assetDirectory -Force | Out-Null

    $application = Join-Path $workDirectory $product
    New-Item -ItemType Directory -Path $application | Out-Null
    Get-ChildItem -LiteralPath $publishDirectory | Copy-Item -Destination $application -Recurse
    $releases = Join-Path $workDirectory 'velopack'
    $dotnet = Get-DotNet
    Push-Location $RepositoryRoot
    try {
        Invoke-Native $dotnet @('tool', 'restore')
        Invoke-Native $dotnet @(
            'vpk', '--yes', '--skip-updates', 'pack',
            '--packId', $packId, '--packVersion', $Version, '--packDir', $application, '--mainExe', "$product.exe",
            '--packTitle', $product, '--packAuthors', $product, '--runtime', $Runtime, '--channel', $channel,
            '--icon', (Join-Path $RepositoryRoot 'src/MailMonitor.Desktop/Assets/MailMonitor.ico'),
            '--shortcuts', 'StartMenuRoot', '--delta', 'None', '--noPortable', '--skipVeloAppCheck', '--outputDir', $releases)
    }
    finally { Pop-Location }
    Copy-Item -LiteralPath (Join-Path $releases "$packId-$channel-Setup.exe") -Destination (Join-Path $assetDirectory "$baseName-Setup.exe") -Force

    New-Item -ItemType File -Path (Join-Path $application 'portable.flag') | Out-Null
    $portable = Join-Path $assetDirectory "$baseName-Portable.zip"
    if (Test-Path -LiteralPath $portable) { Remove-Item -LiteralPath $portable }
    [IO.Compression.ZipFile]::CreateFromDirectory($application, $portable, [IO.Compression.CompressionLevel]::SmallestSize, $true)
    Write-Sbom (Join-Path $assetDirectory "$baseName-SBOM.cdx.json")
}

function Write-Checksum {
    $name = "$product-Rust-$Version-SHA256SUMS.txt"
    $files = Get-ChildItem -LiteralPath $assetDirectory -File -Filter "$product-Rust-$Version-*" | Where-Object Name -NE $name | Sort-Object Name
    $lines = $files | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)" }
    [IO.File]::WriteAllText((Join-Path $assetDirectory $name), ($lines -join "`n") + "`n")
    $files | ForEach-Object { '{0,10:N0} KB  {1}' -f ($_.Length / 1KB), $_.Name } | Out-Host
}

if ($Step -in 'All', 'Build') { Invoke-Build }
if ($Step -in 'All', 'Pack') { Invoke-Pack; Write-Checksum }
