param(
    [ValidateSet('Baseline', 'Observers', 'ObserversSingleLoadout')][string]$Mode = 'Baseline',
    [string]$Client = 'D:\H1Z1_KotK_2017\H1Z1.exe',
    [string]$Server = ''
)
$ErrorActionPreference = 'Stop'
$swapRoot = Split-Path $PSScriptRoot -Parent
$swapExe = Join-Path $swapRoot 'bin\Release\net10.0\H1Z1.Server.exe'
if ($Server) { $swapExe = [System.IO.Path]::GetFullPath($Server) }
$inputExe = Join-Path $swapRoot 'tools\SwapInputTrace\bin\Release\net10.0\SwapInputTrace.exe'
if (Get-Process -Name 'H1Z1.Server' -ErrorAction SilentlyContinue) {
    throw 'A server is already running. Coordinate its shutdown before starting another test.'
}
foreach ($port in 20042, 60000) {
    if (Get-NetUDPEndpoint -LocalPort $port -ErrorAction SilentlyContinue) {
        throw "UDP $port is already bound; no process has been stopped."
    }
}
foreach ($path in $swapExe, $inputExe, $Client) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $path" }
}
$swapRun = Join-Path $swapRoot ('logs\swap-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + $Mode)
New-Item -ItemType Directory -Path $swapRun | Out-Null
$clientLogs = Join-Path (Split-Path $Client -Parent) 'Logs'
if (Test-Path -LiteralPath $clientLogs) {
    Copy-Item -LiteralPath $clientLogs -Destination (Join-Path $swapRun 'client-before') -Recurse
}
$env:H1Z1_MIN_PLAYERS = '1'
$env:H1Z1_LOGIN_PORT = '20042'
$env:H1Z1_ZONE_PORT = '60000'
$env:H1Z1_ZONE_ADDRESS = '127.0.0.1:60000'
$env:H1Z1_SWAP_TRACE = '1'
$env:H1Z1_SWAP_RESET_OBSERVERS_ONLY = if ($Mode -ne 'Baseline') { '1' } else { '0' }
$env:H1Z1_SWAP_DEDUP_LOADOUT = if ($Mode -eq 'ObserversSingleLoadout') { '1' } else { '0' }
$env:H1Z1_S2C_TRACE = '0'
$env:H1Z1_LOG_TIMESTAMPS = '1'
$serverLog = Join-Path $swapRun 'server.log'
$serverProcess = Start-Process -FilePath $swapExe -WorkingDirectory $swapRoot -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput $serverLog -RedirectStandardError (Join-Path $swapRun 'server-error.log')
$listenDeadline = (Get-Date).AddSeconds(40)
$ready = $false
do {
    Start-Sleep -Milliseconds 250
    $serverProcess.Refresh()
    if ($serverProcess.HasExited) { throw "Server exited. See $serverLog" }
    if (Test-Path -LiteralPath $serverLog) {
        $lines = Get-Content -LiteralPath $serverLog -Tail 200
        $ready = ($lines -match '\[login\] listening on UDP 20042').Count -gt 0 -and
            ($lines -match '\[zone\] listening on UDP 60000').Count -gt 0
    }
} until ($ready -or (Get-Date) -gt $listenDeadline)
if (-not $ready) { throw "Listening not confirmed. Server PID $($serverProcess.Id) left running; inspect $serverLog" }
$inputLog = Join-Path $swapRun 'input.log'
# Arguments are quoted as native arguments, not evaluated as shell code.
$inputArgs = '"' + $Client + '" "' + $inputLog + '" 900'
$inputTrace = Start-Process -FilePath $inputExe -ArgumentList $inputArgs -WorkingDirectory $swapRoot `
    -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $swapRun 'input-output.log') `
    -RedirectStandardError (Join-Path $swapRun 'input-error.log')
[pscustomobject]@{ Mode=$Mode; ServerPid=$serverProcess.Id; InputPid=$inputTrace.Id; Run=$swapRun; Client=$Client } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $swapRun 'run.json')
Get-Content -LiteralPath (Join-Path $swapRun 'run.json')
# A sandboxed process can see the game PID while having no access to its desktop.
# Do not declare input observation ready merely because the helper started.
Start-Sleep -Milliseconds 2500
$inputTrace.Refresh()
$inputHealth = Get-Content -LiteralPath $inputLog -ErrorAction SilentlyContinue
if ($inputTrace.HasExited -or -not ($inputHealth -match 'desktopVisible=True')) {
    throw "Input observation unavailable. Run the input helper on the interactive desktop. Server PID $($serverProcess.Id) remains running; see $inputLog"
}
