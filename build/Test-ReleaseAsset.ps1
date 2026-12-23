#Requires -Version 7.4
<#
.SYNOPSIS
  Checks that the asset folder holds exactly the expected files and that the installer, the package and the portable ZIP
  contain the application. With -RequireSigned every own binary in them, and each setup program, must be signed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AssetDirectory,
    [Parameter(Mandatory)][string]$Version,
    [string[]]$Runtime = @('win-x64', 'win-arm64'),
    [switch]$RequireSigned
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

        $signed = @($setup)
        foreach ($root in $roots) {
            foreach ($file in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.md', 'licenses/PACKAGES.txt') {
                if (-not (Test-Path -LiteralPath (Join-Path $root $file))) { throw "$file is missing in $(Split-Path -Leaf (Split-Path -Parent $root)) ($rid)." }
            }
            # vpk adds "<title>_ExecutionStub.exe", an unsigned upstream launcher that is not built from this repository.
            $signed += Get-OwnBinary $root $identity.AssemblyName | Where-Object { $_ -notlike '*_ExecutionStub.exe' } | ForEach-Object { Join-Path $root $_ }
        }
        if ($RequireSigned) { & (Join-Path $PSScriptRoot 'Test-Signature.ps1') -Path $signed }
        Write-Host "Assets for $rid are complete ($($signed.Count) own binaries$($RequireSigned ? ', all signed' : ''))."
    }
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Recurse -Force }
}
