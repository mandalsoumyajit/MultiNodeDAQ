# Wideband stream and recording format

Reference for programmers. For use, see [operation](wideband-operation.md). All integers are big-endian, unlike in the [sensor protocol v1](protocol-v1.md).

## Live stream, format 2

The node defines this format. In short: TCP port 39062, one client, a request of 44 bytes with the access token, an answer of 16 bytes, then these records:

| Start | Record | Length |
| --- | --- | --- |
| `S2` | One channel of 2048 samples, or 512 band samples | 36 + payload (offset 8, 2 bytes) + 4 |
| `G2` | State of the node, four times a second | 46 |
| `D1` | Detector report | 40 + noise floor + lines + 4 |
| `N1` | Status of the whole node, every 10 s. The only record in standby | 32 |

Each record ends with a CRC-32 (that of zlib) of everything before it.

`src/MultiNodeDAQ.Protocol/Wideband.cs` and `WidebandCodec.cs` read it in C#. The node's own Python code and test files are the reference. They are not part of this repository. Who has them can add the comparison to the tests:

```powershell
.\scripts\test.ps1 -WidebandReference C:\path\to\the\folder
```

### Standby and status

The word at offset 4 of the request holds the queue limit in its lower 16 bits and two wishes above it:

| Bit | Wish |
| ---: | --- |
| 16 | Standby: no stream, the node saves power. The answer then has 0 as its queue limit. Older firmware ignores the wish, gives another limit and starts a stream |
| 17 | `N1` records also beside a stream. The service sets this only after the node has confirmed standby once |

To start, stop or change the mode, the client connects again with another request. After standby the node counts samples, blocks and reports from 0 again.

| Offset | Size | Field of `N1` |
| ---: | ---: | --- |
| 0 | 2 | `N1` |
| 2 | 1 | Version, 1 |
| 3 | 1 | 0 standby, 1 stream, 2 detector only |
| 4 | 4 | Time since power-up in ms |
| 8 | 1 | Seconds between two records |
| 9 | 1 | Bit 0: the FPGA sleeps. Bit 1: supply valid. Bit 2: climate valid |
| 10 | 2 | Signal and transmit power in dBm (1 byte each, signed) |
| 12 | 12 | Voltage in mV and current in mA (2 bytes each, signed) of the input, the FPGA board and the gateway |
| 24 | 4 | Temperature in 0.01 °C (signed) and humidity in 0.01 % (2 bytes each) |
| 28 | 4 | CRC-32 |

### Reports after a return

The noise floor has one value for every 64 of 8192 bins. The first block starts at 0 Hz in the motor band, and at bin 2880 in the speed-controller band, whose centre is bin 4096.

A client that returns within 10 s gets the reports of the outage, up to 128 of them (16 s). A few that it already has can come again. The service leaves these out, counts them as `repeated_reports`, and does not record them.

### Gaps

A gap is found from the sample index of a channel. Its cause follows from counters in the blocks:

| Cause | Meaning |
| --- | --- |
| `gateway` | The queue on the node was full and blocks were dropped |
| `fpga` | The FPGA skipped samples |
| `adc` | The ADC was restarted |
| `restart` | The stream was started again, with the length of the break known |
| `reload` | The node was restarted. The length is unknown |
| `not sent` | Pause between alarms, no loss. Only from the live service, which compares the node's own count of dropped blocks |
| `unexplained`, `backwards` | Contradicts the rules above. It is marked, and the stream goes on |

Causes can be combined with `+`.

## Recording, `.wblog`

A folder with `manifest.json` and files `NODE-00000.wblog`, `NODE-00001.wblog`, … of about 256 MB for each node. A file is a plain sequence of records without further framing: `S2`, `G2`, `D1` and `N1` **byte for byte as the node sent them** (without repeated reports), and notes of the PC:

| Offset | Size | Field of a note |
| ---: | ---: | --- |
| 0 | 2 | `H1` |
| 2 | 1 | Version, 1 |
| 3 | 1 | 0 |
| 4 | 4 | Length *n* of the JSON, up to 1 MiB |
| 8 | *n* | JSON object with `event`, `utc` and `details` |
| 8 + *n* | 4 | CRC-32 of all bytes before it |

| Event | When, and main details |
| --- | --- |
| `segment` | First record of each file: `format`, `version`, `recording`, `node`, `segment` (from 0), `software`, `context` (last known settings and answer of the node) |
| `recording_started` | `request`, `hello` (`rate`, `axes`, …), `connected`, `session` |
| `connected`, `disconnected` | The connection. `disconnected` has a `reason` |
| `settings` | New mode. Channels may change after it, so the search for gaps starts afresh. If the mode is `Standby`, the next samples count from 0 and follow those before it |
| `time` | After each state record. The steady clock of the PC at its arrival, `stopwatch_ns`, and `clock` for the [common time](#common-time) |
| `gap` | `source`, `start`, `samples`, `cause` |
| `old_blocks_left_out` | The bands or samples were added to the reports. The node first sent `blocks` that its FPGA had kept from long before, and the service did not record them |
| `source` | Once a second while nodes hear a [source](wideband-operation.md#sources-and-their-position), and when it ends (`ended`). Stands in the recording of the node that hears it best. `id`, `began` and `time` (UTC), `motor_hz`, `x_m`, `y_m`, `radius_m` (null without a position), `evenly_strong`, `nodes` (`name`, `level_db` against the strongest, `alarm`) |
| `segment_end` | Last record of a complete file: number of `records` before it |

- `manifest.json` has `state` (`recording`, `complete`, `faulted`), `errors` and the SHA-256 of each finished file. It is written at the start and at the end.
- Without `segment_end`, the program was stopped. Everything up to the last complete record is valid. The files are flushed to disk every second.
- A reader has to accept unknown events.
- After an outage, reports can stand in the file before samples of an earlier time. The sample index gives the right order.
- The access token is not stored.

Reader: `WidebandArchive` in C#.

## Common time

Each block and report holds the FPGA clock at its first sample, in steps of 1/48 µs. This clock runs freely and **starts at 0 with every start of the node**. To compare nodes, the service and the readers turn it into the time of the PC:

1. Take the end of the data of each record (FPGA clock plus length) and its arrival at the PC.
2. Subtract the usual delay of the fastest records: 4 ms for blocks, 93 ms plus its computing time for a report. These are measured values of the real node at 250 kS/s. Beside a steady stream of blocks, reports are left out because they take longer there.
3. The differences PC minus node vary with the link, but only upwards. So the clock is the **highest straight line below them**, over five minutes. Its slope is the drift of the two oscillators, at most 150 ppm. In the first minute it is taken as 0.

`clock` in the note `time` has the fastest record since the note before, or is null without one:

| Field | Meaning |
| --- | --- |
| `node` | End of its data by the FPGA clock, in s |
| `pc` | Steady clock of the PC at this moment, in s, by step 2 |
| `utc` | The same moment in UTC, by the clock of Windows |

- **A new run** begins after standby, and when the FPGA clock of a channel goes back. Every run has its own line.
- **Accuracy:** about 10 ms. In the first two seconds of a run, as good as the delay of its first records.
- **UTC** is as good as the clock of the PC. Between nodes at the same PC this does not matter.
- Recordings from before 2027 have no `clock`.

In C#, `WidebandTime` does this for the live stream and for `WidebandArchive` (`At`, `TimeOfReport`).

## Local interface

The [local interface](ipc-v1.md) has these further operations:

| Operation | Arguments |
| --- | --- |
| `wideband_connect` | `host`, `token_file` (path that the service can read). Optional: `name`, `port`, `mode`, `rate`, `packed`, `centre_hz` (0 for the setting of the node), `mains_hz`. The same name again changes the mode, and then `token_file` is not needed if the address is the same. Mode `Standby` stops, any other mode starts. Position for the sources: `x_m`, `y_m`, `correction_db`. Left out, they stay as they are. Null takes them away |
| `wideband_connect_many` | `nodes`, a list with the arguments of `wideband_connect` for each. Returns `requested` and `problems` (`index`, `name`, `error`). A node with a problem does not stop the others |
| `wideband_disconnect` | `name` |
| `wideband_disconnect_many` | `names`. Unknown names are ignored |
| `wideband_overview` | None. A few values for each node, and the recording. Made for many nodes and frequent calls, about 0.4 kB for each node. `report_time` is the middle of the last report and `alarm_began` that of the first report of the last alarm, both in UTC by the [common time](#common-time) |
| `wideband_budget` | `automatic` (true or false). Optional: `mbit_per_second` for each Wi-Fi channel (20), `most` nodes of a channel with bands at the same time (2). See [operation](wideband-operation.md#bands-of-the-strongest-nodes-in-an-alarm). `wideband_overview` returns it as `budget`, with the use of each channel. Channel 0 holds nodes that have not told theirs yet. `bands_by_service` marks a node whose bands the service has added |
| `wideband_sources` | None. `current` and `ended` (the last 20), each with `source` as in the note `source`, `seconds`, `all_nodes` and `path` (time, x, y, radius) |
| `wideband_status` | Optional: `name`. Full state of this node or of all, up to 400, and of the recording. `wideband_connect` and `wideband_disconnect` return it for their node. `power` holds the last `N1` and its age, or null. `delay_ms` is the delay of the last record above the usual one, `drift_ppm` by how much the clock of the PC runs faster than that of the node |
| `wideband_view` | `name`, `seconds` (0.002 to 2), `axis` (0 to 3), `spectrum` (`bands` or `full`). Data for the plots |
| `wideband_start_recording` | `directory`, which must not exist |
| `wideband_stop_recording` | None |

**Motor band for analysis:** a client can `subscribe` to the `unit` that `wideband_status` gives for a node. It gets the motor band as ordinary blocks of three axes. Missing axes are zero. The first sample is the index of the ADC divided by 8, or by 12 at 390,625 S/s. The exact rate is in the metadata as `exact_sample_rate_hz`.

## Limits inside the service

| Queue | Size | When full |
| --- | --- | --- |
| Recording, all nodes together | 64 MB, about 27 s at 18.5 Mbit/s | The recording ends as `faulted` |
| Display and analysis, for each node | 1024 records | The oldest are skipped and counted (`display_skipped`) |

The reading task only checks, counts and queues. It never waits for disk or display.
