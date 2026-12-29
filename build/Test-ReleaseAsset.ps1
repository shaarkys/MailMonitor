#Requires -Version 7.4
<#
.SYNOPSIS
  Checks that the asset folder holds exactly the expected files and that the installer, the package and the portable ZIP
  contain the application.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AssetDirectory,
    [Parameter(Mandatory)][string]$Version,
    [string[]]$Runtime = @('win-x64', 'win-arm64')
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-SemVer $Version
$identity = Get-ProductIdentity
$AssetDirectory = (Resolve-Path -LiteralPath $AssetDirectory).Path

$expected = foreach ($rid in $Runtime) { Get-AssetName $identity $Version $rid }
$difference = Compare-Object @($expected | Sort-Object) @((Get-ChildItem -LiteralPath $AssetDirectory -File).Name | Sort-Object)
if ($difference) { throw "Unexpected set of assets: $(($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join ', ')" }

$temporary = Join-Path ([IO.Path]::GetTempPath()) "release-check-$([guid]::NewGuid().ToString('N'))"
try {
    foreach ($rid in $Runtime) {
        $setup = Join-Path $AssetDirectory (Get-SetupName $identity $Version $rid)
        $info = (Get-Item -LiteralPath $setup).VersionInfo
        if ($info.ProductName -cne $identity.ProductName -or $info.ProductVersion -cne $Version) { throw "$(Split-Path -Leaf $setup) has the wrong product name or version." }

        $portable = Join-Path $temporary "$rid-portable"
        $package = Join-Path $temporary "$rid-package"
        [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $AssetDirectory (Get-PortableName $identity $Version $rid)), $portable)
        [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $AssetDirectory "$($identity.PackId)-$Version-$(Get-ChannelName $rid)-full.nupkg"), $package)
        $roots = (Join-Path $portable $identity.SafeName), (Join-Path $package 'lib/app')
        if (-not (Test-Path -LiteralPath (Join-Path $roots[0] 'portable.flag'))) { throw "The portable ZIP for $rid has no portable.flag." }

        foreach ($root in $roots) {
            foreach ($file in "$($identity.AssemblyName).exe", 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md') {
                if (-not (Test-Path -LiteralPath (Join-Path $root $file))) { throw "$file is missing in $(Split-Path -Leaf (Split-Path -Parent $root)) ($rid)." }
            }
            $program = (Get-Item -LiteralPath (Join-Path $root "$($identity.AssemblyName).exe")).VersionInfo
            if ($program.ProductName -cne $identity.ProductName -or $program.ProductVersion -cne $Version) { throw "The program for $rid has the wrong product name or version." }
            $notices = Get-Content -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Raw
            foreach ($part in 'rustls', 'Slint', 'WebView2', 'Fluent UI System Icons') {
                if (-not $notices.Contains($part)) { throw "THIRD-PARTY-NOTICES.md for $rid does not mention $part." }
            }
        }
        $sbom = Get-Content -LiteralPath (Join-Path $AssetDirectory (Get-SbomName $identity $Version $rid)) -Raw | ConvertFrom-Json -Depth 100
        if ($sbom.metadata.component.version -cne $Version -or @($sbom.components).Count -lt 50) { throw "The SBOM for $rid is incomplete." }
        Write-Host "Assets for $rid are complete."
    }
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Recurse -Force }
}
