#Requires -Version 7.4
<#
.SYNOPSIS
  Compares start time, memory and idle processor time of program folders (the .NET and the Rust version) with demo accounts.
.DESCRIPTION
  Every program runs from a copy with portable.flag in its own folder below -WorkDirectory, so the user's data is never opened.
  The programs take turns in every round. Do not use the computer meanwhile. No other copy of the program may run.
.EXAMPLE
  ./rust/bench/Measure-App.ps1 -Programs @{ Net = 'C:\t\net'; Rust = 'C:\t\rust' } -WorkDirectory C:\t\measure
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][hashtable]$Programs,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [int]$Rounds = 5,
    [int]$SettleSeconds = 30,
    [int]$IdleSeconds = 30
)
$ErrorActionPreference = 'Stop'
if (Get-Process MailMonitor -ErrorAction Ignore) { throw 'Close MailMonitor first.' }
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Native {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string t);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    public static IntPtr Window(int id, string title) {
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, null, title)) != IntPtr.Zero) {
            GetWindowThreadProcessId(h, out uint p);
            if (p == id && IsWindowVisible(h)) return h;
        }
        return IntPtr.Zero;
    }
    public static void Close(IntPtr h) { PostMessage(h, 0x0112, new IntPtr(0xF060), IntPtr.Zero); }
}
'@

function Get-Sample($Process) {
    $Process.Refresh()
    @{ Private = $Process.PrivateMemorySize64 / 1MB; WorkingSet = $Process.WorkingSet64 / 1MB; Cpu = $Process.TotalProcessorTime.TotalMilliseconds }
}
# Context switches of every thread: how often the program woke up.
function Get-Switch($Process) {
    $counts = @{}
    Get-CimInstance Win32_PerfRawData_PerfProc_Thread -Filter "IDProcess=$($Process.Id)" |
        ForEach-Object { $counts["$($_.IDThread)"] = [long]$_.ContextSwitchesPersec }
    $counts
}

$folders = @{}
foreach ($name in $Programs.Keys) {
    $folders[$name] = Join-Path $WorkDirectory $name
    if (Test-Path $folders[$name]) { throw "'$($folders[$name])' exists already." }
    Copy-Item -LiteralPath $Programs[$name] -Destination $folders[$name] -Recurse
    New-Item -ItemType File -Path (Join-Path $folders[$name] 'portable.flag') -Force | Out-Null
}

# Round 0 creates the demo data and does not count.
$results = foreach ($round in 0..$Rounds) {
    foreach ($name in ($Programs.Keys | Sort-Object)) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process (Join-Path $folders[$name] 'MailMonitor.exe') -ArgumentList '--demo' -PassThru
        try {
            while (($window = [Native]::Window($process.Id, 'MailMonitor')) -eq 0) {
                if ($process.HasExited -or $watch.ElapsedMilliseconds -gt 30000) { throw "$name shows no window." }
                Start-Sleep -Milliseconds 5
            }
            $start = $watch.ElapsedMilliseconds
            Start-Sleep -Seconds ($round ? $SettleSeconds : 8)
            if (-not $round) { continue }
            $open = Get-Sample $process
            [Native]::Close($window)
            Start-Sleep -Seconds $SettleSeconds
            if ([Native]::Window($process.Id, 'MailMonitor') -ne 0) { throw "$name did not close to the tray." }
            # The demo mailbox gets a message about 20 seconds after the start; the idle time begins after that.
            $before = Get-Switch $process
            $tray = Get-Sample $process
            $watch.Restart()
            Start-Sleep -Seconds $IdleSeconds
            $idle = Get-Sample $process
            $after = Get-Switch $process
            $seconds = $watch.Elapsed.TotalSeconds
            # A thread that ended meanwhile is left out; its few last switches are unknown.
            $switches = ($after.Keys | ForEach-Object { $after[$_] - [long]$before[$_] } | Measure-Object -Sum).Sum
            [pscustomobject]@{
                Name = $name; StartMs = $start; OpenPrivateMB = $open.Private; OpenWorkingSetMB = $open.WorkingSet
                TrayPrivateMB = $idle.Private; TrayWorkingSetMB = $idle.WorkingSet
                IdleCpuMsPerMinute = ($idle.Cpu - $tray.Cpu) * 60 / $IdleSeconds
                WakeupsPerSecond = $switches / $seconds
            }
        }
        finally { if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() } }
    }
}
$results | Group-Object Name | ForEach-Object {
    $group = $_.Group
    $row = [ordered]@{ Name = $_.Name; Rounds = $group.Count }
    foreach ($field in $group[0].PSObject.Properties.Name -ne 'Name') {
        $values = @($group.$field | Sort-Object)
        $row[$field] = [math]::Round($values[[math]::Floor($values.Count / 2)], 1)
    }
    [pscustomobject]$row
}
