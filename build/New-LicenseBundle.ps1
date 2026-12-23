#Requires -Version 7.4
<#
.SYNOPSIS
  Writes the licence texts and notices of every NuGet package and runtime pack in a published application into
  <PublishDirectory>/licenses. The list comes from the application's .deps.json, the texts from the restored packages.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PublishDirectory)

. (Join-Path $PSScriptRoot 'Common.ps1')
$PublishDirectory = (Resolve-Path -LiteralPath $PublishDirectory).Path
$packagesLine = & (Get-DotNet) nuget locals global-packages --list
if ($LASTEXITCODE -ne 0) { throw 'The NuGet package folder cannot be determined.' }
$packages = ($packagesLine -join '') -replace '^.*?global-packages:\s*', ''

$depsFile = @(Get-ChildItem -LiteralPath $PublishDirectory -Filter '*.deps.json')
if ($depsFile.Count -ne 1) { throw 'Expected exactly one .deps.json in the published application.' }
$libraries = (Get-Content -LiteralPath $depsFile[0].FullName -Raw | ConvertFrom-Json -AsHashtable).libraries

$target = Join-Path $PublishDirectory 'licenses'
New-Item -ItemType Directory -Path $target -Force | Out-Null
$index = [Collections.Generic.List[string]]::new()
$index.Add("Packages in this build, from $($depsFile[0].Name). Licence files that a package contains are in the folder of that package.")
$index.Add('THIRD-PARTY-NOTICES.md next to the application has the full texts of the standard licences.')
$index.Add('')

foreach ($key in ($libraries.Keys | Sort-Object)) {
    if ($libraries[$key].type -notin 'package', 'runtimepack') { continue }
    $id, $version = ($key -replace '^runtimepack\.', '') -split '/', 2
    $folder = Join-Path $packages $id.ToLowerInvariant() $version.ToLowerInvariant()
    $nuspec = Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' -ErrorAction Ignore | Select-Object -First 1
    if (-not $nuspec) { throw "The restored package $id $version was not found; its licence is unknown." }

    $metadata = ([xml](Get-Content -LiteralPath $nuspec.FullName -Raw)).package.metadata
    $value = { param($name) $node = $metadata.SelectSingleNode("*[local-name()='$name']"); $node ? $node.InnerText.Trim() : '' }
    $license = & $value 'license'
    if (-not $license) { $license = & $value 'licenseUrl' }
    if (-not $license) { throw "Package $id $version declares no licence." }
    $index.Add("$id $version")
    $index.Add("  Licence: $license")
    foreach ($field in 'copyright', 'authors', 'projectUrl') {
        $text = (& $value $field) -replace '\s+', ' '
        if ($text) { $index.Add("  $($field): $text") }
    }

    $files = @(Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.Name -match '(?i)^(licen[sc]e|notice|third-?party-?notices|copying)' })
    if ($files) {
        $packageTarget = Join-Path $target $id
        New-Item -ItemType Directory -Path $packageTarget -Force | Out-Null
        # Some packages mark their files read-only; copy the content only.
        foreach ($file in $files) { [IO.File]::WriteAllBytes((Join-Path $packageTarget $file.Name), [IO.File]::ReadAllBytes($file.FullName)) }
        $index.Add("  Files: $(($files.Name | ForEach-Object { "$id/$_" }) -join ', ')")
    }
    $index.Add('')
}
[IO.File]::WriteAllLines((Join-Path $target 'PACKAGES.txt'), $index)
Write-Host "Licences of $(($index | Where-Object { $_ -like '  Licence:*' }).Count) packages written."
