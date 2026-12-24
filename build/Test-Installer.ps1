#Requires -Version 7.4
<#
.SYNOPSIS
  Smoke test of the setup program: silent installation, start, silent uninstallation, user data still there.
.DESCRIPTION
  This INSTALLS and STARTS the application for the current user and changes the user's autostart entry. It is meant for the
  disposable GitHub runner and refuses to run elsewhere, or when the application or its data already exist.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SetupPath, [Parameter(Mandatory)][string]$Version, [switch]$RequireSigned)

. (Join-Path $PSScriptRoot 'Common.ps1')
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') { throw 'The smoke test runs only on a GitHub-hosted runner.' }
Assert-SemVer $Version
$identity = Get-ProductIdentity
$SetupPath = (Resolve-Path -LiteralPath $SetupPath).Path

$root = Join-Path $env:LOCALAPPDATA $identity.PackId
$data = Join-Path $env:LOCALAPPDATA "$($identity.ProductName)/Data"
$config = Join-Path $env:APPDATA $identity.ProductName
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($identity.PackId)"
$executable = Join-Path $root "current\$($identity.AssemblyName).exe"
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$($identity.ProductName).lnk"
$log = Join-Path $env:RUNNER_TEMP 'setup.log'

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "Smoke test failed: $Message" }
    Write-Host "ok: $Message"
}

function Invoke-AndWait([string]$File, [string[]]$Arguments) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru
    $null = $process.Handle # keeps the exit code available
    if (-not $process.WaitForExit(300000)) { $process.Kill($true); throw "Smoke test failed: $(Split-Path -Leaf $File) did not finish within 5 minutes." }
    return $process.ExitCode
}

function Wait-Until([scriptblock]$Condition, [int]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $Condition)) {
        if ($watch.Elapsed.TotalSeconds -gt $Seconds) { return $false }
        Start-Sleep -Milliseconds 500
    }
    return $true
}

foreach ($path in $root, (Split-Path -Parent $data), $config) {
    if (Test-Path -LiteralPath $path) { throw "'$path' already exists. The smoke test needs a clean machine." }
}

try {
    Assert-True ((Invoke-AndWait $SetupPath @('--silent', '--log', "`"$log`"")) -eq 0) 'the setup program succeeds silently'
    Assert-True (Test-Path -LiteralPath $executable) 'the application is installed'
    Assert-True ((Get-Item -LiteralPath $executable).VersionInfo.ProductVersion -ceq $Version) "the installed version is $Version"
    Assert-True (Test-Path -LiteralPath $shortcut) 'the Start menu shortcut exists'
    Assert-True (Test-Path -LiteralPath $uninstallKey) 'the application is listed in the installed apps'
    if ($RequireSigned) { & (Join-Path $PSScriptRoot 'Test-Signature.ps1') -Path $SetupPath, $executable, ([IO.Path]::ChangeExtension($executable, '.dll')) }

    # The application must at least start. It stays open, so that the uninstaller also has to close it.
    $application = Start-Process -FilePath $executable -ArgumentList '--minimized' -PassThru
    $null = $application.Handle
    $exited = $application.WaitForExit(20000)
    Assert-True (-not $exited) "the application is running after 20 seconds$($exited ? " (exit code $($application.ExitCode))" : '')"
    Assert-True (Test-Path -LiteralPath $data) 'the application keeps its data outside the installation folder'

    $dataFile = Join-Path $data 'smoke-test.txt'
    $configFile = Join-Path $config 'smoke-test.txt'
    Set-Content -LiteralPath $dataFile, $configFile -Value 'must survive the uninstallation'
    if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey | Out-Null } # a fresh user account has no Run key
    Set-ItemProperty -LiteralPath $runKey -Name $identity.ProductName -Value "`"$executable`" --minimized"

    # The command Windows runs from Settings > Apps, in its quiet form.
    $command = (Get-ItemProperty -LiteralPath $uninstallKey).QuietUninstallString
    Assert-True ($command -match '^"(?<file>[^"]+)"\s+(?<arguments>.+)$') 'a quiet uninstall command is registered'
    $file, $arguments = $Matches.file, $Matches.arguments
    Assert-True ((Invoke-AndWait $file $arguments) -eq 0) 'the uninstallation succeeds silently'
    Assert-True (Wait-Until { -not (Test-Path -LiteralPath $executable) } 60) 'the application is removed'
    Assert-True (-not (Test-Path -LiteralPath $shortcut)) 'the Start menu shortcut is removed'
    Assert-True (-not (Test-Path -LiteralPath $uninstallKey)) 'the entry in the installed apps is removed'
    Assert-True ($null -eq (Get-Item -LiteralPath $runKey).GetValue($identity.ProductName)) 'the autostart entry is removed'
    Assert-True ((Test-Path -LiteralPath $dataFile) -and (Test-Path -LiteralPath $configFile)) 'user data and settings survive the uninstallation'
}
catch {
    if (Test-Path -LiteralPath $log) { Write-Host '--- setup log'; Get-Content -LiteralPath $log -Tail 80 | Write-Host }
    throw
}
