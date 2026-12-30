# Runs the examples of docs/wideband-operation.md against a simulated node. Needs a Release build and the Python environment.
param([string]$Python = "")
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
if (-not $Python) { $Python = Join-Path $taskRoot '.venv/Scripts/python.exe' }
$env:DOTNET_ROOT = Join-Path $taskRoot '.tools/dotnet'
$env:PYTHONPATH = Join-Path $taskRoot 'python'
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:MULTINODEDAQ_IPC_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$taskPorts = foreach ($i in 1..2) { $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); $l.LocalEndpoint.Port; $l.Stop() }
$env:MULTINODEDAQ_IPC_PORT = "$($taskPorts[0])"
$taskData = Join-Path $taskRoot ('.artifacts/wideband/examples-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $taskData -Force | Out-Null
$taskToken = Join-Path $taskData 'token.txt'
$taskSimulator = Start-Process (Join-Path $taskRoot 'src/MultiNodeDAQ.Simulator/bin/Release/net10.0/MultiNodeDAQ.Simulator.exe') -ArgumentList @('--wideband', '--token-file', "`"$taskToken`"", '--port', $taskPorts[1], '--faults', '6:skip', '--seconds', 60) -WorkingDirectory $taskData -WindowStyle Hidden -PassThru
$taskHost = Start-Process (Join-Path $taskRoot 'src/MultiNodeDAQ.Host/bin/Release/net10.0/MultiNodeDAQ.Host.exe') -ArgumentList @('--port', 0, '--ipc-port', $taskPorts[0], '--seconds', 60) -WorkingDirectory $taskData -WindowStyle Hidden -PassThru
Push-Location $taskRoot
try {
    Start-Sleep -Seconds 2
    $taskNode = @('127.0.0.1', $taskToken)
    & $Python examples/wideband/live_view.py @taskNode --port $taskPorts[1] --seconds 2; if ($LASTEXITCODE) { throw 'live_view.py failed' }
    foreach ($taskMode in 'DetectorAndSamples', 'DetectorAndBands') {
        $taskFolder = Join-Path $taskData $taskMode
        & $Python examples/wideband/record.py @taskNode $taskFolder --port $taskPorts[1] --seconds 4 --mode $taskMode; if ($LASTEXITCODE) { throw 'record.py failed' }
        & (Join-Path $taskRoot 'src/MultiNodeDAQ.Host/bin/Release/net10.0/MultiNodeDAQ.Host.exe') --verify $taskFolder 2>$null | Select-String -Raw '"status"'; if ($LASTEXITCODE) { throw 'Check of the recording failed' }
    }
} finally {
    Pop-Location
    foreach ($p in $taskHost, $taskSimulator) { if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit() } }
}
Remove-Item -Recurse -Force $taskData
Write-Output 'PASS: all wideband examples'
