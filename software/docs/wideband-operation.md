# Wideband node: operation

The wideband node (ADS127L11, FPGA, ProS3[D] gateway) sends its samples and detector reports over Wi-Fi. The C# service receives, checks and records them. The desktop app shows them in the tab **Wideband node**. The Pico nodes and their recordings are unchanged.

Service and desktop window passed bench tests with the real node, with the window operated by a script.

## Try it without hardware

Build in Release mode, then run in PowerShell 7 from the `software` folder:

```powershell
.\scripts\demo-wideband.ps1
```

`-Nodes 30` shows the list of all nodes with 30 simulated ones. With `-Nodes 9 -Flight 30` the nodes stand 30 m apart, and a simulated source flies past them.

The simulated node has a made-up signal with five lines. After 20 s its link stalls for 3 s, after 40 s it skips samples, and after 60 s it is away for 5 s.

## Connect a node

1. Press **Start local service** if the service is not running.
2. Open the tab **Wideband node**. Nodes on the network appear by themselves in a blue bar. Press **Add…**, choose the file with the access token, and press **Add 1 node**. This also connects the node.
   If the node does not appear, press **Node…** and enter a name, its address and the token file.
3. Press **Connect**. The node stays in **Standby**: it saves power, sends a status every 10 s, and **detects nothing**.
4. Choose the mode and press **Start**. To change the mode while it runs, choose another one and press **Apply**.
5. **Stop** returns the node to Standby. The connection stays, and a recording goes on without samples.

![Dialog with two new nodes, their names, identities, addresses and tokens](wideband-found.png)

- **Several new nodes:** choose all token files at once. The program finds out which one belongs to which node.
- **Identity:** a node is recognized by the MAC address of its radio. It keeps its name, position and settings when the router gives it another address. In the tests the service found it again after 3 to 5 s.
- **Not found?** Some networks do not pass on questions to all devices, for example guest networks, and a node in another network is not asked at all. Firmware without this function does not answer either. Then the address must be entered, and everything else works as usual.
- The app copies the token into `%LOCALAPPDATA%\MultiNodeDAQ\tokens`. It never appears in the window, in messages or in recordings. The copy is not encrypted.
- A node accepts one client. While the app is connected, no other program can connect.
- The number of nodes has no fixed limit, but all nodes of a Wi-Fi channel share its data rate. See [several nodes](#several-nodes).
- If the app closes or the connection is lost, the node returns to Standby by itself after some time.
- A node with older firmware has no Standby. The link line says so after **Connect**, and **Start** works as usual.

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

## Deep sleep

For long waits, **Sleep…** switches off everything in the node except a timer, also its Wi-Fi. Choose how often it checks in: every minute, 5 or 15 minutes, hour or 6 hours. The node must have firmware with deep sleep. The window is tested with simulated nodes, the service also with a real node without an FPGA. The data stream after waking is not tested with a real node yet.

![Link line of a sleeping node with the time of its next check-in](wideband-sleep.png)

*Simulated node, with an interval of 10 s for the test.*

- **Nobody can wake the node from outside.** At each check-in it joins the Wi-Fi and can be reached for 20 s. If nobody wants anything, it sleeps again.
- **Start and Wake wait for the next check-in.** The link line says when this is. **Wake** returns the node to Standby. **Sleep…** with the same interval takes a waiting Start back.
- **The app does not wake it by accident:** it only listens for the check-ins. Saving a new position does not wake it either.
- **A sleeping node is not lost.** It is shown in grey. Only if it is late by more than 10 minutes, or by its interval if that is shorter, plus 90 s, the link line turns red. Without an access point it tries again after its interval, but after 10 minutes at the latest.
- **A reset or a new battery** ends the sleep. The app notices this at the next answer of the node and keeps it in Standby.
- **After a restart of the service** nothing is known about the sleep. **Connect** then waits for the node and wakes it at its check-in. To let it sleep on, leave it disconnected.

## Several nodes

**All nodes** shows a list instead of the plots. With more than one saved node the tab starts with it.

![List of 41 nodes: one with an alarm that sends its bands, one without a connection, one with a weak signal](wideband-overview.png)

*Simulated nodes.*

- **Order:** nodes with an alarm, also until 10 s after it, then nodes without a connection, then the rest by name.
- **Connect, Start, Stop, Sleep, Wake, Disconnect** apply to all nodes, or to the selected ones. The buttons say which. **Stop** leaves sleeping nodes alone, **Start** wakes them at their check-in. A node with a problem does not hold up the others.
- **Start** uses the mode next to it, for each of these nodes. The preset is **Detector only, all reports**. The text beside the buttons estimates the data rate and warns if it is too much for one Wi-Fi channel.
- **In an alarm, add the bands of the strongest nodes** (off at first): see [below](#bands-of-the-strongest-nodes-in-an-alarm).
- **Double-click** or Enter opens the plots of a node. **One node** does the same for the last one.
- **Time of an alarm:** when it began, by the clock of this PC. The [clocks of the nodes are compared](wideband-stream.md#common-time) all the time, so the times of different nodes agree to about 10 ms. A report covers 0.26 s, so the order of two alarms is certain only if they are further apart than that.
- **Weak** marks a signal with less than 15 dB margin for the data of the mode: below -62 dBm for all samples, -73 dBm for bands, -76 dBm for reports. It is the access point as heard by the node.
- **Alarm field:** green only if every node in the list detects. Otherwise it says how many do.
- **Remove from the list…** appears for selected nodes without a connection. It also deletes the app's copy of their access tokens.

| Mode | Nodes on one Wi-Fi channel, calculated |
| --- | --- |
| All samples | 1, at most 2 |
| Bands | 4 to 6 |
| Detector only, all reports | 40 to 90 |
| Detector only, short reports | About 200 |

Tested with 300 simulated nodes on one computer, all with reports and recording: nothing lost, half a processor core for the service.

### Bands of the strongest nodes in an alarm

Nodes near each other usually have an alarm at the same time. If all of them sent their bands, five would fill a Wi-Fi channel. With this setting only the best ones do:

1. All nodes run in the mode **Detector only, all reports**. Nodes in other modes are left as they are.
2. When an alarm lasts, the service adds the bands of the two nodes of each Wi-Fi channel whose lines are strongest. Lasting means at least 6 of the last 8 reports, about one second. Single alarms at the limit of the detector do not count.
3. If another node becomes more than 3 dB stronger, it takes over, but not within the first 3 s.
4. The bands end 5 s after the last lasting alarm.

- **Limit for each Wi-Fi channel:** the service adds bands only as long as the usual data rate of all nodes of the channel stays within it. The preset is 20 Mbit/s. A node needs about 6 Mbit/s for its bands.
- **What you start yourself is not refused,** because a node in standby does not tell its channel. It counts first, and the service adds only what is left. The line turns orange if the channel is above its limit.
- **Detector and reports go on** during these changes. No report is lost.
- **Weak nodes** (below -73 dBm) get the bands only if no other node can send them.
- The strengths are compared as the nodes measure them. Nodes with different coils or gains need the same scale for a fair choice.
- The service does this by itself, also with the window closed. For `MultiNodeDAQ.Host` alone: `--mode DetectorLines --budget 20`.

### Sources and their position

If neighbouring nodes hear the same source, the list shows it once, with a number, the nodes that hear it and, if possible, its place.

![Nine nodes, four of them with an alarm from one source, and a map with its way](wideband-sources.png)

*Simulated nodes and source.*

- **Modes:** all that send every report with its lines. Short reports have none, so these nodes take no part.
- **Positions of the nodes** are optional. Enter x and y in metres under **Node…**, in any common system. Two nodes with a position bring up the map. Without positions you still see which nodes hear the same source.
- **Correction in dB:** for a node with less sensitive coils. The position compares levels, so nodes with different coils need it.
- **Same source** means: the lines of two nodes lie at the same frequencies at the same time, all with the same level ratio. The motor frequency alone is not enough, because two nodes may follow different motors of one machine.
- **A number stays** until 5 s after the last alarm. Beside another source, a new one may need 1.5 to 3 s to appear, until it is clear that it is not the rest of the old one.
- **The position is rough.** It comes from the levels, which fall as 1/r³ near a source. The circle holds about two thirds of the true positions. In simulation with nodes 30 m apart the error was 3 m for a source 8 to 15 m above them and 5 m at 20 to 30 m (median). The height is not determined.
- **"equal, far away?"** means at least four nodes hear it equally strongly. This is typical of a distant source such as a machine or a radio transmitter.
- **Limits:** two equal machines at the same speed count as one if the same nodes hear both. Nodes more than 150 m apart are never put together. A source that no single node reports as an alarm is not found.
- Recordings hold the sources as notes, once a second.

## What the tab shows

![Tab with a link line, samples of three axes, two spectra, detector score and queue](wideband-live.png)

*Simulated node with an alarm.*

- **Standby:** the grey field shows that nothing is detected. The link line shows the signal, whether FPGA and ADC are asleep, and the age of the last status. Boards with sensors add voltages, currents, temperature and humidity in the line below, in every mode.
- **Link line:** data rate, signal, queue on the node, delay and gaps. Green is good, amber means half rate or gaps so far, red means no connection.
- **Delay** is the time of the last record on its way, above that of the fastest ones.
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
| More than 4 s without data, in Standby 25 s | The service reconnects, every 0.5 s, and after a minute every 2 s |
| Back within 10 s | The stream goes on. What did not fit into the queue is a gap. The reports of the outage follow, if the firmware of the node keeps them. Otherwise they are lost and counted |
| Longer than 10 s | The node starts a new stream. The break is marked |

- **"Another node has the address":** the router has given the address of this node to another one. The service does not use it and goes on as soon as the right node answers somewhere.
- **"The node refused":** wrong access token, or the FPGA is not running.
- **"Does not start the stream":** another client may be connected. A client that has gone silent makes room after 2.5 s.
- In the mode with bands on alarm, pauses between alarms are intended and do not count as gaps.

## Record and replay

**Start recording…** makes a new folder and records all connected nodes. Nodes that connect later are added. A change of mode or a stop does not end the recording. Time in Standby is left out of the replay.

| Data of three axes | GB per hour |
| --- | --- |
| 18.5 Mbit/s, unpacked | 8.3 |
| 16.3 Mbit/s, packed with a strong signal | 7.3 |
| 8.1 Mbit/s, packed and quiet | 3.6 |

- If the disk is too slow or full, the recording ends and is marked as failed. The reception goes on.
- After a crash everything up to the last second can be read.
- **Open recording…** checks the whole recording first and then shows it with the same plots. The time beside the slider is that of the PC during the recording. **Choosing another node keeps this moment.**
- **Export shown samples…** writes the shown time as CSV, in whole blocks.

To check a recording without the app (exit code 0 means complete and undamaged):

```powershell
.\src\MultiNodeDAQ.Host\bin\Release\net10.0\MultiNodeDAQ.Host.exe --verify C:\data\Wideband-20270110-101500
```

## Without the desktop app

```powershell
.\src\MultiNodeDAQ.Host\bin\Release\net10.0\MultiNodeDAQ.Host.exe --wideband 192.168.1.50 --token-file C:\keys\node.txt --mode DetectorAndSamples --wideband-record C:\data\night1 --seconds 3600
```

This starts the node at once. Modes: `DetectorAndSamples`, `Samples`, `DetectorAndBands`, `Bands`, `DetectorBandsOnAlarm`, `DetectorLines`, `DetectorBrief`, `Standby`. Further options: `--rate Automatic|Full|Half`, `--plain`, `--centre 25000`, `--mains 60`. Several nodes: `--wideband 192.168.1.50@0/0,192.168.1.51@30/0`, here with their positions x/y in m. If Windows cannot find .NET, set `DOTNET_ROOT` to the folder `.tools\dotnet`.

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

`scripts\test.ps1` includes the wideband tests. The part `many 300 10` runs 300 simulated nodes for 10 s. The load test runs alone and needs about 8.5 GB of free disk space for an hour:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests/MultiNodeDAQ.Wideband.Tests -c Release --no-build -- load 60
```
