# Wideband stream and recording format

Reference for programmers. For use, see [operation](wideband-operation.md). All integers are big-endian, unlike in the [sensor protocol v1](protocol-v1.md).

## Live stream, format 2

The node defines this format. In short: TCP port 39062, one client, a request of 44 bytes with the access token, an answer of 16 bytes, then these records:

| Start | Record | Length |
| --- | --- | --- |
| `S2` | One channel of 2048 samples, or 512 band samples | 36 + payload (offset 8, 2 bytes) + 4 |
| `G2` | State of the node, four times a second | 46 |
| `D1` | Detector report | 40 + noise floor + lines + 4 |

Each record ends with a CRC-32 (that of zlib) of everything before it.

`src/MultiNodeDAQ.Protocol/Wideband.cs` and `WidebandCodec.cs` read it in C#. The node's own Python code and test files are the reference. They are not part of this repository. Who has them can add the comparison to the tests:

```powershell
.\scripts\test.ps1 -WidebandReference C:\path\to\the\folder
```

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

A folder with `manifest.json` and files `NODE-00000.wblog`, `NODE-00001.wblog`, … of about 256 MB for each node. A file is a plain sequence of records without further framing: `S2`, `G2` and `D1` **byte for byte as the node sent them** (without repeated reports), and notes of the PC:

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
| `settings` | New mode. Channels may change after it, so the search for gaps starts afresh |
| `time` | After each state record. The time of the PC, in `utc` and as `stopwatch_ns` |
| `gap` | `source`, `start`, `samples`, `cause` |
| `segment_end` | Last record of a complete file: number of `records` before it |

- `manifest.json` has `state` (`recording`, `complete`, `faulted`), `errors` and the SHA-256 of each finished file. It is written at the start and at the end.
- Without `segment_end`, the program was stopped. Everything up to the last complete record is valid. The files are flushed to disk every second.
- A reader has to accept unknown events.
- After an outage, reports can stand in the file before samples of an earlier time. The sample index gives the right order.
- The access token is not stored.

Reader: `WidebandArchive` in C#.

## Local interface

The [local interface](ipc-v1.md) has these further operations:

| Operation | Arguments |
| --- | --- |
| `wideband_connect` | `host`, `token_file` (path that the service can read). Optional: `name`, `port`, `mode`, `rate`, `packed`, `centre_hz` (0 for the setting of the node), `mains_hz`. The same name again changes the mode |
| `wideband_disconnect` | `name` |
| `wideband_status` | None. State of all nodes and of the recording |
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
