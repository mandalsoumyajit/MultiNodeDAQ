"""Show the link state, the detector and the strongest lines of a wideband node, once a second.

    python examples/wideband/live_view.py HOST TOKEN_FILE [--seconds 10]

The service must be running and MULTINODEDAQ_IPC_TOKEN must hold its token.
"""
import argparse
import os
import time
from pathlib import Path

from multinodedaq.client import Client

p = argparse.ArgumentParser()
p.add_argument("host")
p.add_argument("token_file")
p.add_argument("--port", type=int, default=39062)
p.add_argument("--mode", default="DetectorAndSamples")
p.add_argument("--seconds", type=float, default=10)
a = p.parse_args()

with Client(os.environ["MULTINODEDAQ_IPC_TOKEN"], int(os.environ.get("MULTINODEDAQ_IPC_PORT", 45101))) as service:
    # The service reads the token file itself. The token never goes through this program.
    service.control("wideband_connect", name="example", host=a.host, port=a.port,
                    token_file=str(Path(a.token_file).resolve()), mode=a.mode)
    end = time.monotonic()+a.seconds
    while time.monotonic() < end:
        time.sleep(1)
        reply = service.control("wideband_view", name="example", seconds=0.1, axis=0)
        node, view = reply["node"], reply["view"]
        if not node["connected"]:
            print(node["status"], node["problem"])
            continue
        report = view["report"]
        detector = f"score {report['score']:.0f}{' ALARM' if report['alarm'] else ''}" if report else "no report"
        lines = [f"{line['hz']:.0f} Hz {line['db']:.0f} dB" for panel in view["spectra"] for line in panel["lines"]]
        print(f"{node['mbit_per_second']:.1f} Mbit/s, gaps {node['gaps']}, {detector}, lines: {', '.join(lines) or 'none'}")
    service.control("wideband_disconnect", name="example")
