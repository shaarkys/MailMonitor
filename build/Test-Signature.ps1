#Requires -Version 7.4
<#
.SYNOPSIS
  Fails unless every file has a valid, timestamped Authenticode signature of the expected publisher.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Path, [string]$Publisher = 'SignPath Foundation')

. (Join-Path $PSScriptRoot 'Common.ps1')
$failures = foreach ($file in $Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    $problem = if ($signature.Status -ne 'Valid') { "signature status is $($signature.Status)" }
    elseif ($signature.SignatureType -ne 'Authenticode') { "signature type is $($signature.SignatureType)" }
    elseif ($signature.SignerCertificate.GetNameInfo('SimpleName', $false) -cne $Publisher) { "signed by '$($signature.SignerCertificate.Subject)'" }
    elseif (-not $signature.TimeStamperCertificate) { 'no timestamp' }
    if ($problem) { "$(Split-Path -Leaf $file): $problem" }
}
if ($failures) { throw "Signature check failed:`n$($failures -join "`n")" }
Write-Host "$($Path.Count) files are signed by $Publisher."
