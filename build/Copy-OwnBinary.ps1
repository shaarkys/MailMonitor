#Requires -Version 7.4
<#
.SYNOPSIS
  Moves the binaries built from this repository to and from code signing.
    Collect  copies them from <PublishRoot>/<runtime> to <Directory>/<runtime>. Third-party files are never submitted.
    Apply    copies the signed files back after checking that the set is complete and every signature is valid.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Collect', 'Apply')][string]$Mode,
    [Parameter(Mandatory)][string]$PublishRoot,
    [Parameter(Mandatory)][string]$Directory,
    [string[]]$Runtime = @('win-x64', 'win-arm64')
)

. (Join-Path $PSScriptRoot 'Common.ps1')
$identity = Get-ProductIdentity

foreach ($rid in $Runtime) {
    $published = Join-Path $PublishRoot $rid
    $exchange = Join-Path $Directory $rid
    $names = Get-OwnBinary $published $identity.AssemblyName
    if ($Mode -eq 'Collect') {
        $source, $target = $published, $exchange
    }
    else {
        $source, $target = $exchange, $published
        $signed = Get-OwnBinary $exchange $identity.AssemblyName
        $difference = Compare-Object $names $signed
        if ($difference) { throw "The signed files for $rid do not match the submitted ones: $(($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join ', ')" }
        & (Join-Path $PSScriptRoot 'Test-Signature.ps1') -Path ($signed | ForEach-Object { Join-Path $exchange $_ })
    }
    foreach ($name in $names) {
        $file = Join-Path $target $name
        New-Item -ItemType Directory -Path (Split-Path -Parent $file) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $file -Force
    }
    Write-Host "$($Mode): $($names.Count) own binaries for $rid."
}
