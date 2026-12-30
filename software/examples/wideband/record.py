"""Record a wideband node for some seconds.

    python examples/wideband/record.py HOST TOKEN_FILE NEW_FOLDER [--seconds 10] [--mode DetectorAndSamples]
"""
import argparse
import os
import time
from pathlib import Path

from multinodedaq.client import Client

p = argparse.ArgumentParser()
p.add_argument("host")
p.add_argument("token_file")
p.add_argument("folder")
p.add_argument("--port", type=int, default=39062)
p.add_argument("--mode", default="DetectorAndSamples")
p.add_argument("--seconds", type=float, default=10)
a = p.parse_args()

with Client(os.environ["MULTINODEDAQ_IPC_TOKEN"], int(os.environ.get("MULTINODEDAQ_IPC_PORT", 45101)), timeout=30) as service:
    service.control("wideband_connect", name="example", host=a.host, port=a.port,
                    token_file=str(Path(a.token_file).resolve()), mode=a.mode)
    service.control("wideband_start_recording", directory=str(Path(a.folder).resolve()))
    end = time.monotonic()+a.seconds
    while time.monotonic() < end:
        time.sleep(1)                           # an idle connection to the service closes after 30 s
        status = service.control("wideband_status")
    node = status["nodes"][0]["node"]
    result = service.control("wideband_stop_recording")
    service.control("wideband_disconnect", name="example")
print(f"{result['state']}: {sum(n['bytes'] for n in result['nodes'])/1e6:.1f} MB in {result['directory']}")
print(f"gaps: {node['gaps']}, missing samples: {node['missing_samples']}")
