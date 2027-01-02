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

The last byte of the answer has two flags. Bit 0: the node has the spectra for its detector. Bit 1: the highest code of its ADCs means 4.096 V at the input instead of 2.5 V.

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

### Deep sleep

The order has the format of the other requests: `AXSL`, time in s (10 to 86,400), 0, token. The node answers with 16 bytes and closes the connection: `AXSA`, result (1 byte: 0 sleeps now, 1 wrong time, 2 new firmware on trial), 0, number of check-ins since the last order (2 bytes), the time, and its time since the start in ms. Older firmware closes the connection without an answer.

After the ordered time the node starts again and can be reached for 20 s. Its answer to a [search](#finding-nodes) then has bit 3 set. Any request with the right token keeps it awake.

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
| `recording_started` | `request`, `hello` (`rate`, `axes`, `full_scale_volts`, …), `connected`, `session` |
| `connected`, `disconnected` | The connection. `disconnected` has a `reason` |
| `settings` | New mode. Channels may change after it, so the search for gaps starts afresh. If the mode is `Standby`, the next samples count from 0 and follow those before it |
| `time` | After each state record. The steady clock of the PC at its arrival, `stopwatch_ns`, and `clock` for the [common time](#common-time) |
| `gap` | `source`, `start`, `samples`, `cause` |
| `asleep`, `check_in`, `awake` | [Deep sleep](#deep-sleep). `asleep` has its `seconds`, `check_in` its `number` and the time of the `next`. `awake` means that something else than the service has woken the node |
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
| `wideband_connect` | `host`, `token_file` (path that the service can read). Optional: `name`, `port`, `mode`, `rate`, `packed`, `centre_hz` (0 for the setting of the node), `mains_hz`. The same name again changes the mode, and then `token_file` is not needed if the address or the `id` is the same. `id` is the MAC address of the node, which lets the service find it at another address. Without it the service learns it from the first connection. Mode `Standby` stops, any other mode starts. `sleep_seconds` (10 to 86,400, only with `Standby`) sends the node into [deep sleep](#deep-sleep). A later call without it wakes the node at its next check-in. Position for the sources: `x_m`, `y_m`, `correction_db`. Left out, they stay as they are. Null takes them away |
| `wideband_connect_many` | `nodes`, a list with the arguments of `wideband_connect` for each. Returns `requested` and `problems` (`index`, `name`, `error`). A node with a problem does not stop the others |
| `wideband_disconnect` | `name` |
| `wideband_disconnect_many` | `names`. Unknown names are ignored |
| `wideband_overview` | None. A few values for each node, and the recording. Made for many nodes and frequent calls, about 0.4 kB for each node. `report_time` is the middle of the last report and `alarm_began` that of the first report of the last alarm, both in UTC by the [common time](#common-time). `sleep` is null, or for deep sleep: `asleep` (confirmed by the node), `wanted` (false while the service waits to wake it), `seconds`, `check_ins`, `last_check_in`, `next_check_in` (estimated), `overdue` |
| `wideband_find` | Optional: `token_files`. Keeps searching for 15 s, so call it repeatedly. Returns `count` and `found`, one entry for each node that has answered in the last 16 s: `id`, `host`, `port`, `name` if the service holds this node, `has_client`, `board`, `detector`, `axes`, `rate`, `version`, `age_seconds`, and `token_file`, the one of the given files that belongs to this node |
| `wideband_budget` | `automatic` (true or false). Optional: `mbit_per_second` for each Wi-Fi channel (20), `most` nodes of a channel with bands at the same time (2). See [operation](wideband-operation.md#bands-of-the-strongest-nodes-in-an-alarm). `wideband_overview` returns it as `budget`, with the use of each channel. Channel 0 holds nodes that have not told theirs yet. `bands_by_service` marks a node whose bands the service has added |
| `wideband_sources` | None. `current` and `ended` (the last 20), each with `source` as in the note `source`, `seconds`, `all_nodes` and `path` (time, x, y, radius) |
| `wideband_status` | Optional: `name`. Full state of this node or of all, up to 400, and of the recording. `wideband_connect` and `wideband_disconnect` return it for their node. `power` holds the last `N1` and its age, or null. `delay_ms` is the delay of the last record above the usual one, `drift_ppm` by how much the clock of the PC runs faster than that of the node |
| `wideband_view` | `name`, `seconds` (0.002 to 2), `axis` (0 to 3), `spectrum` (`bands` or `full`). Data for the plots |
| `wideband_start_recording` | `directory`, which must not exist |
| `wideband_stop_recording` | None |

**Motor band for analysis:** a client can `subscribe` to the `unit` that `wideband_status` gives for a node. It gets the motor band as ordinary blocks of three axes. Missing axes are zero. The first sample is the index of the ADC divided by 8, or by 12 at 390,625 S/s. The exact rate is in the metadata as `exact_sample_rate_hz`.

## Finding nodes

A PC asks by UDP on port 39062, and every node answers to the port that asked. Nodes never send this by themselves. Numbers are big-endian.

| Question, 24 bytes | Size | Field |
| ---: | ---: | --- |
| 0 | 4 | `AXQ1` |
| 4 | 1 | Bit 0: to one address only, answer at once. Otherwise each node waits up to 0.2 s |
| 5 | 3 | 0 |
| 8 | 16 | Random number, new for each round |

| Answer, 80 bytes | Size | Field |
| ---: | ---: | --- |
| 0 | 4 | `AXI1` |
| 4 | 1 | Board: 4 or 5 for W0.4-R4 or R5, 0 simulated |
| 5 | 1 | Bit 0 has a client, bit 1 FPGA runs, bit 2 detector available, bit 3 awake only for a moment between two deep sleeps |
| 6 | 2 | Axes, 0 |
| 8 | 6 | Identity: MAC address of the radio |
| 14 | 2 | TCP port of the stream |
| 16 | 4 | ADC rate |
| 20 | 4 | Time since the start, ms |
| 24 | 8 | Version of the firmware |
| 32 | 16 | Random number of the question |
| 48 | 32 | HMAC-SHA256 of bytes 0 to 47 with the access token as key |

- **For a node in deep sleep** the service asks every 5 s around the expected check-in only.
- **The service asks** every 5 s while a program calls `wideband_find` or after a connection was made or lost, and every 30 s for a node that has been away for more than a minute. Each round has two questions, because Wi-Fi does not repeat a lost broadcast.
- **The signature** shows that the answer comes from a node with this token. Only then does the service follow a node to a new address, so nobody gets the token by pretending to be the node. It does not protect against somebody who can read the traffic, because each connection sends the token unencrypted.
- **Not secret:** anyone on the network can ask, and learns what the table shows.

## Limits inside the service

| Queue | Size | When full |
| --- | --- | --- |
| Recording, all nodes together | 64 MB, about 27 s at 18.5 Mbit/s | The recording ends as `faulted` |
| Display and analysis, for each node | 1024 records | The oldest are skipped and counted (`display_skipped`) |

The reading task only checks, counts and queues. It never waits for disk or display.
