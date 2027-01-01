# Opens the desktop app with one or more simulated wideband nodes. No hardware needed. Needs a Release build.
param([int]$Seconds = 600, [ValidateRange(1, 400)][int]$Nodes = 1, [ValidateSet('quiet', 'tones', 'loud')][string]$Signal = 'tones', [string]$Faults = '20:stall:3,40:skip,60:vanish:5', [ValidateRange(0, 1000)][int]$Flight = 0)
$ErrorActionPreference = 'Stop'
# -Nodes 9 -Flight 30: nodes 30 m apart, and a simulated source flies past them
$taskRoot = Split-Path $PSScriptRoot -Parent
$env:DOTNET_ROOT = Join-Path $taskRoot '.tools/dotnet'
$taskData = Join-Path $env:LOCALAPPDATA ('MultiNodeDAQ/demos/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskData -Force | Out-Null
$taskToken = Join-Path $taskData 'simulated-token.txt'
$env:MULTINODEDAQ_IPC_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:MULTINODEDAQ_IPC_PORT = '45101'
$taskNode = Start-Process (Join-Path $taskRoot 'src/MultiNodeDAQ.Simulator/bin/Release/net10.0/MultiNodeDAQ.Simulator.exe') -ArgumentList @('--wideband', '--token-file', "`"$taskToken`"", '--signal', $Signal, '--faults', $Faults, '--seconds', $Seconds, '--nodes', $Nodes, '--flight', $Flight) -WorkingDirectory $taskData -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 2
if ($taskNode.HasExited) { throw 'The simulated node could not start. Is port 39062 in use?' }
$taskHosts = (0..($Nodes - 1) | ForEach-Object { "127.0.0.1:$(39062 + $_)" }) -join ','
if ($Nodes -eq 1) { $taskHosts = '127.0.0.1' }
if ($Flight -gt 0) {
    $taskSide = [math]::Ceiling([math]::Sqrt($Nodes)); $taskMiddle = ($taskSide - 1) / 2
    $taskHosts = (0..($Nodes - 1) | ForEach-Object { [string]::Format([cultureinfo]::InvariantCulture, '127.0.0.1:{0}@{1}/{2}', 39062 + $_, ($_ % $taskSide - $taskMiddle) * $Flight, ([math]::Floor($_ / $taskSide) - $taskMiddle) * $Flight) }) -join ','
}
$taskMode = if ($Nodes -eq 1) { 'DetectorAndSamples' } else { 'DetectorLines' } # many nodes send only reports
$taskService = Start-Process (Join-Path $taskRoot 'src/MultiNodeDAQ.Host/bin/Release/net10.0/MultiNodeDAQ.Host.exe') -ArgumentList @('--ipc-port', 45101, '--seconds', $Seconds, '--mode', $taskMode, '--wideband', $taskHosts, '--token-file', "`"$taskToken`"") -WorkingDirectory $taskData -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 1
if ($taskService.HasExited) { $taskNode.Kill(); throw 'The service could not start. Is port 45100 or 45101 in use?' }
Start-Process (Join-Path $taskRoot 'src/MultiNodeDAQ.Desktop/bin/Release/net10.0-windows/MultiNodeDAQ.Desktop.exe') -WorkingDirectory $taskData | Out-Null
Write-Output "Open the tab `"Wideband node`". Node and service end after $Seconds s. Token file for `"Node…`": $taskToken"
