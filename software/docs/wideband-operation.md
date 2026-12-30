# Wideband node: operation

The wideband node (ADS127L11, FPGA, ProS3[D] gateway) sends its samples and detector reports over Wi-Fi. The C# service receives, checks and records them. The desktop app shows them in the tab **Wideband node**. The Pico nodes and their recordings are unchanged.

The service passed a first bench test with the real node. The desktop window has been tested with a simulated node only.

## Try it without hardware

Build in Release mode, then run in PowerShell 7 from the `software` folder:

```powershell
.\scripts\demo-wideband.ps1
```

The simulated node has a made-up signal with five lines. After 20 s its link stalls for 3 s, after 40 s it skips samples, and after 60 s it is away for 5 s.

## Connect a node

1. Press **Start local service** if the service is not running.
2. Open the tab **Wideband node** and press **Node…**. Enter a name, the address and the file with the access token of the node.
3. Choose the mode and press **Connect**. To change the mode later, choose another one and press **Apply**.

- The app copies the token into `%LOCALAPPDATA%\MultiNodeDAQ\tokens`. It never appears in the window, in messages or in recordings. The copy is not encrypted.
- A node accepts one client. While the app is connected, no other program can connect.
- The service can hold up to 8 nodes.

| Mode | What arrives |
| --- | --- |
| Detector and all samples (preset) | Every report with its lines, all samples |
| All samples | Samples only |
| Detector and bands | Every report, and the motor and speed-controller band |
| Bands | Both bands only |
| Detector, bands on alarm | Every report. The bands from an alarm until 3 s after it |
| Detector only, all reports | Reports with lines and noise floor |
| Detector only, short reports | One short report a second, and one at each change of the alarm |

- **Automatic rate:** the node changes to half the sample rate when its queue is a quarter full, and back later. Reports and bands keep their full rate.
- **Centre:** middle of the speed-controller band. 0 uses the setting of the node. The node rounds it to steps of 244 Hz (three axes) or 381 Hz (one axis). A new centre restarts the detector.

## What the tab shows

![Tab with a link line, samples of three axes, two spectra, detector score and queue](wideband-live.png)

*Simulated node with an alarm.*

- **Link line:** data rate, signal, queue on the node, delay and gaps. Green is good, amber means half rate or gaps so far, red means no connection.
- **Delay** is relative to the fastest block of the last five minutes, because the clocks of node and PC are not synchronised.
- **a) Samples:** lowest and highest value for each point. Each axis has its own strip, all with the same scale. Gaps are shaded.
- **b), c) Spectra:** Hann window over 0.26 s, so 3.8 Hz resolution at 250 kS/s. Each point is the highest level of its stretch. Triangles are the lines that the node reports, the dashed line is its noise floor. All levels are amplitudes at the ADC input. The band filter in the node halves the speed-controller band, and the display corrects this.
- **d) Score** of the detector. The node decides about the alarm.
- **e) Queue:** a long outage first fills this queue. Data is lost only when it is full.
- **Pause plots** stops the display only.
- **ALARM** always shows the live state of all connected nodes, also with paused plots and during a replay. The title of the tab shows it too when another tab is open.

## When the link fails

| Outage | What happens |
| --- | --- |
| Shorter than the queue lasts, about 2.7 s at 16 Mbit/s | Nothing is lost |
| More than 4 s without data | The service reconnects, every 0.5 s, and after a minute every 2 s |
| Back within 10 s | The stream goes on. What did not fit into the queue is a gap. The reports of the outage follow, if the firmware of the node keeps them. Otherwise they are lost and counted |
| Longer than 10 s | The node starts a new stream. The break is marked |

- **"The node refused":** wrong access token, or the FPGA is not running.
- **"Does not start the stream":** another client may be connected. A client that has gone silent makes room after 2.5 s.
- In the mode with bands on alarm, pauses between alarms are intended and do not count as gaps.

## Record and replay

**Start recording…** makes a new folder and records all connected nodes. Nodes that connect later are added. A change of mode does not end the recording.

| Data of three axes | GB per hour |
| --- | --- |
| 18.5 Mbit/s, unpacked | 8.3 |
| 16.3 Mbit/s, packed with a strong signal | 7.3 |
| 8.1 Mbit/s, packed and quiet | 3.6 |

- If the disk is too slow or full, the recording ends and is marked as failed. The reception goes on.
- After a crash everything up to the last second can be read.
- **Open recording…** checks the whole recording first and then shows it with the same plots. **Export shown samples…** writes the shown time as CSV, in whole blocks.

To check a recording without the app (exit code 0 means complete and undamaged):

```powershell
.\src\MultiNodeDAQ.Host\bin\Release\net10.0\MultiNodeDAQ.Host.exe --verify C:\data\Wideband-20270110-101500
```

## Without the desktop app

```powershell
.\src\MultiNodeDAQ.Host\bin\Release\net10.0\MultiNodeDAQ.Host.exe --wideband 192.168.1.50 --token-file C:\keys\node.txt --mode DetectorAndSamples --wideband-record C:\data\night1 --seconds 3600
```

Modes: `DetectorAndSamples`, `Samples`, `DetectorAndBands`, `Bands`, `DetectorBandsOnAlarm`, `DetectorLines`, `DetectorBrief`. Further options: `--rate Automatic|Full|Half`, `--plain`, `--centre 25000`, `--mains 60`. If Windows cannot find .NET, set `DOTNET_ROOT` to the folder `.tools\dotnet`.

## Spectral correlation

**Start Python for SCF…** starts the optional worker for the motor band. Choose **SCF of the motor band** to see the result.

- This changes the analysis settings of all workers to 31,250 S/s, so a worker for a Pico needs its settings again afterwards.
- With all samples, C# computes the motor band with its own filter, which is close to that of the node but not equal. This needs the full rate. During half rate there is no result.
- With one axis at 390,625 S/s the band has 32,552.08 S/s and the worker uses 32,552. The error is 2.6 ppm.
- The worker's picture is a reduced preview with 32 frequencies. A narrow line can fall between them.

## Examples

In a PowerShell window in the `software` folder, with the service running:

```powershell
$env:PYTHONPATH = "python"
$env:MULTINODEDAQ_IPC_TOKEN = (Get-Content "$env:LOCALAPPDATA\MultiNodeDAQ\connection.json" | ConvertFrom-Json).token
.\.venv\Scripts\python.exe examples\wideband\live_view.py 192.168.1.50 C:\keys\node.txt
.\.venv\Scripts\python.exe examples\wideband\record.py 192.168.1.50 C:\keys\node.txt C:\data\test1 --seconds 10
```

`scripts\test-wideband-examples.ps1` runs both against a simulated node.

To read a recording in your own program, use `WidebandArchive` in C# or the [format](wideband-stream.md#recording-wblog).

## Tests

`scripts\test.ps1` includes the wideband tests. The load test runs alone and needs about 8.5 GB of free disk space for an hour:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests/MultiNodeDAQ.Wideband.Tests -c Release --no-build -- load 60
```
