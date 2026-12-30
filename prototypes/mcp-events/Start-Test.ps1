#Requires -Version 7.4
<#
.SYNOPSIS
Starts the prototype for steps A1 and A2. Without parameters it checks the server on this computer; with a tunnel it connects ChatGPT.
.EXAMPLE
./Start-Test.ps1
.EXAMPLE
./Start-Test.ps1 -TunnelClient C:\Tools\tunnel-client\tunnel-client.exe -TunnelId tunnel_...
#>
param(
    [string]$TunnelClient,
    [string]$TunnelId,
    [ValidateRange(1024, 65535)][int]$Port = 8791
)
$ErrorActionPreference = 'Stop'

if ([bool]$TunnelClient -ne [bool]$TunnelId) { throw 'Give both -TunnelClient and -TunnelId, or neither.' }
if ($TunnelClient -and -not (Test-Path $TunnelClient -PathType Leaf)) { throw "Not found: $TunnelClient" }

$server = Join-Path $PSScriptRoot 'target/release/mcp-events-prototype.exe'
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction Ignore) {
    throw "Port $Port is in use. If an earlier test is still running, end it with Ctrl+C in its window first."
}
# Always, so that a changed server is not started in its old version. Without a change it takes a moment.
& {
    $cargo = (Get-Command cargo -ErrorAction Ignore)?.Source ?? "$env:USERPROFILE\.cargo\bin\cargo.exe"
    Push-Location $PSScriptRoot
    try { & $cargo build --release --locked } finally { Pop-Location }
    if ($LASTEXITCODE) { throw 'The build failed.' }
}

# A new secret for every start. It lives only in the environment of the two programs, never in a file or on a command line.
$token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$url = "http://127.0.0.1:$Port/mcp"
# The subscriptions, encrypted by Windows for the current user.
$state = Join-Path $PSScriptRoot 'state/subscriptions.bin'
$process = $null
try {
    $env:MAILMONITOR_PROTOTYPE_TOKEN = $token
    $process = Start-Process $server -ArgumentList $Port, "`"$state`"" -PassThru
    Remove-Item Env:MAILMONITOR_PROTOTYPE_TOKEN
    Start-Sleep -Seconds 1
    if ($process.HasExited) { throw "The server ended at once. If $state is damaged, delete it; ChatGPT then has to subscribe again." }
    Write-Host 'The server runs in its own window, which also shows the expected control code.'

    if ($TunnelClient) {
        $env:CONTROL_PLANE_API_KEY = Read-Host 'Runtime API key (Tunnels: Read + Use)' -MaskInput
        $env:PROTOTYPE_AUTHORIZATION = "Bearer $token"
        Write-Host 'Connecting the tunnel. Ctrl+C ends the test.'
        & $TunnelClient run --control-plane.tunnel-id $TunnelId --mcp.server-url $url `
            --mcp.extra-headers 'Authorization: env:PROTOTYPE_AUTHORIZATION' --mcp.oauth-discovery=disabled `
            --health.listen-addr 127.0.0.1:0
        if ($LASTEXITCODE) { Write-Warning "tunnel-client ended with exit code $LASTEXITCODE" }
        return
    }

    $headers = @{ Authorization = "Bearer $token"; Accept = 'application/json, text/event-stream' }
    function Send-Message([hashtable]$Message) {
        $answer = Invoke-WebRequest $url -Method Post -Headers $headers -ContentType 'application/json' -Body (
            @{ jsonrpc = '2.0' } + $Message | ConvertTo-Json -Depth 9 -Compress)
        if ($answer.Headers['Mcp-Session-Id']) { $headers['Mcp-Session-Id'] = "$($answer.Headers['Mcp-Session-Id'])" }
        $text = $answer.Content -is [byte[]] ? [Text.Encoding]::UTF8.GetString($answer.Content) : $answer.Content
        $data = $text -split "`n" | Where-Object { $_ -match '^data: *\{' } | Select-Object -Last 1
        if ($data) { ($data -replace '^data: *' | ConvertFrom-Json -Depth 20).result }
    }
    $hello = Send-Message @{ id = 1; method = 'initialize'; params = @{
            protocolVersion = '2025-03-26'; capabilities = @{}; clientInfo = @{ name = 'Start-Test'; version = '1' } } }
    Send-Message @{ method = 'notifications/initialized' }
    $events = Send-Message @{ id = 2; method = 'events/list' }
    $tools = Send-Message @{ id = 3; method = 'tools/list' }
    $case = Send-Message @{ id = 4; method = 'tools/call'; params = @{ name = 'get_case'; arguments = @{ case_id = 'demo-manual' } } }
    [pscustomobject]@{
        'Announces events' = $null -ne $hello.capabilities.events
        'Event'            = $events.events.name -join ', '
        'Tool'             = $tools.tools.name -join ', '
        'Control code'     = ($case.content[0].text | ConvertFrom-Json).control_code
    } | Format-List
    Write-Host 'Compare the control code with the one in the server window.'
    if ([Environment]::UserInteractive -and -not [Console]::IsInputRedirected) { [void](Read-Host 'Enter ends the server') }
}
finally {
    Remove-Item Env:MAILMONITOR_PROTOTYPE_TOKEN, Env:CONTROL_PLANE_API_KEY, Env:PROTOTYPE_AUTHORIZATION -ErrorAction Ignore
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id }
}
