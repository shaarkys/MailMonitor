# Shared helpers of the build scripts (dot-sourced). PowerShell 7. Nothing here writes to Git or to a remote service.

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false # exit codes are checked explicitly (Invoke-Native)

$script:RepositoryRoot = Split-Path -Parent $PSScriptRoot
$script:DesktopProject = Join-Path $RepositoryRoot 'src/MailMonitor.Desktop/MailMonitor.Desktop.csproj'
$script:DotNet = $null

function Invoke-Native {
    <# Runs a program, shows its output and fails on a non-zero exit code. #>
    param([Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string[]]$Arguments)

    & $Program @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "'$(Split-Path -Leaf $Program) $($Arguments[0])' failed with exit code $LASTEXITCODE."
    }
}

function Get-DotNet {
    <# The dotnet host that has the SDK selected by global.json: from PATH, otherwise the user-local installation. #>
    if ($script:DotNet) { return $script:DotNet }

    $candidates = @((Get-Command dotnet -CommandType Application -ErrorAction Ignore | Select-Object -First 1).Source)
    if ($env:LOCALAPPDATA) { $candidates += Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe' }
    Push-Location $RepositoryRoot
    try {
        foreach ($candidate in $candidates) {
            if (-not $candidate -or -not (Test-Path -LiteralPath $candidate)) { continue }
            & $candidate --version *> $null
            if ($LASTEXITCODE -eq 0) {
                $env:DOTNET_ROOT = Split-Path -Parent $candidate # used by tools such as vpk
                $env:DOTNET_NOLOGO = '1'
                $env:DOTNET_CLI_UI_LANGUAGE = 'en'
                return ($script:DotNet = $candidate)
            }
        }
    }
    finally { Pop-Location }
    throw 'No .NET SDK that satisfies global.json was found (see docs/development.md).'
}

function Assert-SemVer {
    <# Accepts MAJOR.MINOR.PATCH with an optional prerelease part. Build metadata (+...) is not allowed in a release version. #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Version)

    $identifier = '(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)'
    if ($Version -cnotmatch "\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(-$identifier(\.$identifier)*)?\z") {
        throw "'$Version' is not a valid release version. Expected for example 1.2.3 or 1.2.3-beta.1."
    }
    if ($Version -cmatch '\A0\.0\.0(-|\z)') { throw "'$Version' is too low: Velopack needs 0.0.1 or higher." }
}

function Test-Prerelease {
    param([Parameter(Mandatory)][string]$Version)
    return $Version.Contains('-')
}

function Get-ProductIdentity {
    <#
      Product name, assembly name and package identifiers from the MSBuild properties.
      Velopack installs into %LocalAppData%\<PackId> and deletes that folder on uninstall and upgrade; the application keeps
      its data in %LocalAppData%\<ProductName>. Equal names would destroy the user's data, so that is an error.
    #>
    $output = & (Get-DotNet) msbuild $DesktopProject -nologo -getProperty:ProductName -getProperty:Company -getProperty:AssemblyName -getProperty:ProjectUrl
    if ($LASTEXITCODE -ne 0) { throw "The product identity cannot be read from MSBuild (exit code $LASTEXITCODE)." }
    $properties = ($output -join "`n" | ConvertFrom-Json).Properties

    $safeName = $properties.ProductName -replace '[^A-Za-z0-9]', ''
    if (-not $safeName) { throw 'ProductName has no letter or digit that can be used in file names.' }
    $identity = [pscustomobject]@{
        ProductName  = $properties.ProductName
        SafeName     = $safeName
        PackId       = "$safeName.App"
        Authors      = $properties.Company
        AssemblyName = $properties.AssemblyName
        ProjectUrl   = $properties.ProjectUrl.TrimEnd('/')
    }
    Assert-PackIdIsSafe -PackId $identity.PackId -ProductName $identity.ProductName
    return $identity
}

function Assert-PackIdIsSafe {
    param([Parameter(Mandatory)][string]$PackId, [Parameter(Mandatory)][string]$ProductName)

    # Windows ignores case and trailing dots and spaces in folder names.
    if ($PackId.TrimEnd('.', ' ') -ieq $ProductName.TrimEnd('.', ' ')) {
        throw "The package id '$PackId' equals the data folder name '$ProductName'. Uninstalling would delete the user's data."
    }
}

function Get-ChannelName {
    <# One Velopack channel per architecture; it is part of the feed and package file names. #>
    param([Parameter(Mandatory)][string]$Runtime)
    return $Runtime
}

function Get-OwnBinary {
    <# Relative paths of the binaries built from this repository (the only ones we may sign), sorted. #>
    param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$AssemblyName)

    $root = (Resolve-Path -LiteralPath $Directory).Path
    $names = @(Get-ChildItem -LiteralPath $root -Recurse -File |
        Where-Object { $_.Name -like "$AssemblyName*" -and $_.Extension -in '.exe', '.dll' } |
        ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/') } |
        Sort-Object)
    foreach ($required in "$AssemblyName.exe", "$AssemblyName.dll", "cs/$AssemblyName.resources.dll") {
        if ($names -notcontains $required) { throw "The published application has no '$required'." }
    }
    return $names
}

function Get-SetupName {
    param([Parameter(Mandatory)]$Identity, [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Runtime)
    return "$($Identity.SafeName)-$Version-$Runtime-Setup.exe"
}

function Get-PortableName {
    param([Parameter(Mandatory)]$Identity, [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Runtime)
    return "$($Identity.SafeName)-$Version-$Runtime-Portable.zip"
}

function Get-AssetName {
    <# The files one architecture contributes to a release: setup program, portable ZIP, update package and feed. #>
    param([Parameter(Mandatory)]$Identity, [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Runtime)
    $channel = Get-ChannelName $Runtime
    return (Get-SetupName $Identity $Version $Runtime), (Get-PortableName $Identity $Version $Runtime),
        "$($Identity.PackId)-$Version-$channel-full.nupkg", "releases.$channel.json"
}

function Get-ChecksumName {
    param([Parameter(Mandatory)]$Identity, [Parameter(Mandatory)][string]$Version)
    return "$($Identity.SafeName)-$Version-SHA256SUMS.txt"
}

function New-EmptyDirectory {
    <# Creates the folder, or empties one that an earlier run of these scripts created (it carries a marker file). #>
    param([Parameter(Mandatory)][string]$Path)

    $marker = Join-Path $Path '.mailmonitor-build'
    if (Test-Path -LiteralPath $Path) {
        if ((Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) -and -not (Test-Path -LiteralPath $marker)) {
            throw "'$Path' is not empty and was not created by the build scripts. Choose another folder."
        }
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    New-Item -ItemType File -Path $marker -Force | Out-Null
    (Get-Item -LiteralPath $marker).Attributes = 'Hidden'
}
