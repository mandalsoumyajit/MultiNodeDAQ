# MultiNodeDAQ software: Stages 0–4 implemented; Stage 5 in progress

C#/.NET acquisition foundation with an independent Python interface. This directory contains **binary contracts, codecs, golden fixtures, a multi-unit TCP simulator and a working headless receiver and recorder**. Stage 2 adds recording, verification and range replay; its two-hour qualification passed with all 144 recording segments independently verified. Stage 3 adds live Python SCF analysis and HDF5 export; Stage 4 adds the WPF GUI; Stage 5 Pico counter firmware now runs on two boards, with hardware endurance qualification still unmet. See [current results and next steps](docs/implementation-status.md).

## Quick verification (Windows x64)

Install/pin .NET SDK 10.0.401 or run `scripts/bootstrap-dotnet.ps1` to obtain the official checksum-verified SDK under ignored `.tools/`. This does not replace the system SDK. Use Python 3.12 and `scripts/setup-stage3.ps1` for the pinned analysis suite. Stage 0 contract-only tests need no third-party Python dependencies.

From this directory:

```powershell
.\scripts\setup-stage3.ps1 -Python 'C:\path\to\python.exe'
.\scripts\test.ps1
```

The script uses `.tools/dotnet/dotnet.exe` if present, otherwise `dotnet` on PATH (or pass `-Dotnet`). It performs locked restore, Release build, independent C# fixture checks, real-socket Stage 1 integration tests, Stage 2 recording/recovery tests, and Python unittest discovery. All NuGet sources are disabled because Stage 0 requires no third-party packages; project lock files are included. WPF requires the Windows desktop targeting pack included in the Windows SDK distribution. The desktop project is a runnable WPF application. Packaging explicitly enables the official NuGet feed for the pinned self-contained Microsoft runtime packs; normal development restore uses the checked-in lock files.

Standalone Python check:

```powershell
python -m unittest discover -s python/tests -v
```

Standalone C# check after build:

```powershell
dotnet run --project tests/MultiNodeDAQ.Contracts.Tests -c Release --no-build -- fixtures
```

The C# test project is a dependency-free executable harness, not an xUnit/MSTest discovery project. Use the supplied commands rather than expecting `dotnet test` to discover it. Failures exit nonzero. No expected fixture is regenerated during tests.

## Wideband node

The service also receives the live stream of the wideband node, and the desktop app shows it in its own tab. See [operation and examples](docs/wideband-operation.md) and the [format](docs/wideband-stream.md). To try it without hardware, run `scripts/demo-wideband.ps1` after a Release build.

## Contracts and scope

- [Sensor protocol v1](docs/protocol-v1.md): exact framing, signed samples, identity/counters, JSON message grammar, commands and reconnect semantics.
- [Acquisition log v1](docs/elflog-v1.md): header/record envelopes, normalized int32 data, commit/close/recovery rules.
- [Local IPC v1](docs/ipc-v1.md): C#/Python control, binary blocks and result metadata.
- `src/MultiNodeDAQ.Protocol`: working C# wire/IPC codecs and bounded prefix validation.
- `src/MultiNodeDAQ.Recording`: working log header/record envelope codec; rotating writer, manifests, independent scanner and bounded range reader.
- `python/multinodedaq/contracts.py`: independent standard-library implementation of these same envelopes.
- `fixtures/manifest.json`: SHA-256 hashes, expected values and valid/invalid expectations.
- `src/MultiNodeDAQ.Core`: deterministic synthetic signals and the command state machine.
- `src/MultiNodeDAQ.Acquisition`: multiple TCP clients, bounded stream parsing, session state, continuity checks and command acknowledgments.
- `src/MultiNodeDAQ.Host` and `src/MultiNodeDAQ.Simulator`: runnable console applications.
- The WPF desktop is implemented (Stage 4); [Python live IPC and analysis](docs/stage3-operation.md) are available.

Encoders/decoders enforce binary layout, sample bounds and strict JSON syntax; Stage 1 handlers additionally enforce mandatory metadata schemas, state transitions and command acknowledgments. Cross-record commit semantics require the Stage 2 recorder. That separation is explicit: a syntactically valid object is not authorization to execute a command.

Fixtures include complete XYZ edge-value blocks in both encodings, nominal block size, JSON frames, log/IPC envelopes, malformed lengths, CRC corruption, invalid identity/encoding/range, UTF-8/JSON errors, and truncation. Both implementations re-encode valid fixtures byte-for-byte and check decoded values against the manifest. CRC also has the external standard `123456789` check vector.

To intentionally revise fixtures, run `python scripts/generate_fixtures.py`, review changed bytes/hashes/expectations, then run tests in both languages. The generator is Python; the C# implementation uses an independent CRC/serialization implementation. Golden byte changes are protocol changes requiring review, not automatic fixes for failed tests.

## Run two simulated units

Open two PowerShell terminals in this directory after building. In the first:

```powershell
.\.tools\dotnet\dotnet.exe run --project src/MultiNodeDAQ.Host -c Release --no-build -- --seconds 40 --summary host-summary.json
```

In the second, promptly:

```powershell
.\.tools\dotnet\dotnet.exe run --project src/MultiNodeDAQ.Simulator -c Release --no-build -- --nodes 2 --seconds 30 --summary sim-summary.json
```

The receiver automatically acknowledges HELLO, arms each unit and starts it. It prints a JSON health snapshot every second. `host-summary.json` contains diagnostics, **not recorded sample data**. The simulator summary reports generated, sent and discarded rows and buffer peaks. Both applications stop on Ctrl+C. Default binding is loopback; for another computer, explicitly bind the host to its LAN address and pass that address with simulator `--host`. No firewall changes are made automatically.

For an integrated one-command demonstration:

```powershell
.\scripts\demo.ps1
```

Use a scenario file for all settings, for example `--scenario scenarios/faults.json`. The baseline files specify two or sixteen units for 1,800 seconds. Stable simulator unit IDs derive from node index; independent fleets using the same indices intentionally conflict. Each invocation/reboot creates fresh acquisition-session IDs.

Add host `--interactive` for `status UNIT`, `stop UNIT`, `arm UNIT [CONFIG RATE ENCODING]`, `start UNIT`, and `quit`. UNIT is the 32-digit hex identifier in health output. Automatic mode starts a unit after a successful arm; use `--no-auto-start` for explicit arm/start. Reusing a config ID requires identical settings.

## Qualification

```powershell
.\scripts\benchmark-stage1.ps1 -Python 'C:\path\to\python.exe'
```

This runs two nodes for 30 minutes, then sixteen for 30 minutes, using actual loopback TCP sockets. Exact counter values and row counts are checked; one-second memory/queue telemetry and JSON summaries are saved under `.artifacts/stage1/`. The Python script checks bounded queues and compares memory medians after warm-up. `-Seconds 60` is a smoke run and does not satisfy the full-duration gate.

See [Stage 1 design and operation](docs/stage1-operation.md), [Stage 1 test report](docs/stage1-test-report.md), [Stage 0 report](docs/stage0-test-report.md), and [staged plan](../Software_Implementation_Plan.md). See [Stage 2 recording and replay](docs/stage2-operation.md). These loopback tests do not qualify Wi-Fi range, real Pico timing or GPS-denied synchronization.

## Deployment and releases

See [deployment and version control](../Deployment_and_Version_Control.md) for the proposed self-contained Windows package, Git/release workflow, optional Python bundle, recording provenance and upgrade/rollback policy. Self-contained Stage 4 packaging and a development-machine install/launch check passed; clean-machine offline qualification remains Stage 6.

## Stage 2 recording

The canonical repository is `C:\dev\MultiNodeDAQ`, outside OneDrive. Use host `--record NEW_DIRECTORY` to record, `--verify FILE_OR_DIRECTORY` to inspect, and `--replay DIRECTORY` to export a sample range. `--version` identifies the compiled Git revision. See [operation and commands](docs/stage2-operation.md) and [test status](docs/stage2-test-report.md).

## Stage 3 analysis

See the [operation guide](docs/stage3-operation.md), [paper-based FAM method](docs/spectral-method.md), [offline notebook](python/notebooks/offline_scf.ipynb), and [qualification report](docs/stage3-test-report.md).

## Stage 4 operator application

See [operation](docs/stage4-operation.md), [plotting decision](docs/stage4-plotting.md), and [test report](docs/stage4-test-report.md). Build the full solution and run scripts/demo-stage4.ps1 for two synthetic units. scripts/package-stage4.ps1 creates the self-contained Windows x64 package; install-stage4.ps1 installs an immutable per-user version with rollback by selecting a previous release.

The normal test script now includes the WPF/desktop tests. scripts/test-stage4-live.py additionally exercises actual GUI restart, Python staleness and sixteen-unit recording continuity.

## Bench instrumentation and ADC bring-up

See the [ADS127L11 firmware test strategy](docs/adc-firmware-test-plan.md), [EVM GUI startup investigation](docs/evm-gui-startup-debug.md), and [Analog Discovery 3 bench control guide](docs/ad3-bench-control.md) (`python/multinodedaq/ad3.py` and `scripts/ad3-control.py`).

