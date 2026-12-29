"""AX01 one-axis ADC or AX3R replicated-X load test. See software/docs/AX01.md."""
import argparse
import binascii
import hashlib
import socket
import struct
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from pathlib import Path

HEADER = struct.Struct(">4sIII")
REQUEST = struct.Struct(">4sII32s")
STATS = struct.Struct(">4sIIIII")
RATE, SAMPLES = 390625, 2048
SIZE = SAMPLES * 3 + 8
MODES = {"sd": 1, "wifi": 2, "both": 3, "deferred": 4}


def exact(stream, n):
    data = stream.read(n)
    if len(data) != n:
        if (n == SIZE and len(data) == STATS.size + HEADER.size
                and data[:4] == b"A3ST" and data[STATS.size:STATS.size+4] == b"DONE"):
            _, error, sd, tcp = HEADER.unpack_from(data, STATS.size)
            _, accepted, prefix, sd_peak, net_peak, low = STATS.unpack_from(data)
            raise EOFError(f"AX3R stopped, error={error} SD={sd} TCP={tcp} "
                           f"accepted_at_stop={accepted} prefix={prefix} "
                           f"peaks={sd_peak}/{net_peak} min_internal={low}")
        raise EOFError(f"short recorder read ({len(data)}/{n})")
    return data


def check_header(raw, expected=b"AX01"):
    magic, rate, size, blocks = HEADER.unpack(raw)
    if expected not in (b"AX01", b"AX3R") or (magic, rate, size) != (expected, RATE, SAMPLES) or not 1 <= blocks <= 65535:
        raise ValueError("invalid AX01 header")
    return blocks


def frames(stream, count, replicate=False):
    for index in range(count * (3 if replicate else 1)):
        block = exact(stream, SIZE)
        if int.from_bytes(block[:4], "big") != index:
            raise ValueError(f"sequence gap at block {index}")
        if binascii.crc32(block[4:-4]) != int.from_bytes(block[-4:], "big"):
            raise ValueError(f"CRC failure at block {index}")
        if replicate:
            if index % 3 == 0:
                original = block[4:-4]
            elif block[4:-4] != original:
                raise ValueError(f"replica differs at frame {index}")
        yield block


def samples(path):
    """Yield signed ADC codes without loading the whole recording into RAM."""
    with Path(path).open("rb") as source:
        for block in frames(source, check_header(exact(source, 16))):
            for i in range(4, SIZE - 4, 3):
                yield int.from_bytes(block[i:i+3], "big", signed=True)
        if source.read(1):
            raise ValueError("trailing data")


def verify(path):
    with Path(path).open("rb") as source:
        header = exact(source, 16)
        count = check_header(header, header[:4])
        digest = hashlib.sha256(header)
        for block in frames(source, count, header[:4] == b"AX3R"):
            digest.update(block)
        if source.read(1):
            raise ValueError("trailing data")
        return count, digest.hexdigest()


def acquire(host, port, token, count, mode, destination, timeout=10, *, replicate=False, arrivals=None):
    if len(token) != 32 or not 1 <= count <= 65535 or mode not in MODES.values():
        raise ValueError("invalid token length, count or mode")
    partial = destination.with_suffix(".part")
    sinks = 3 if mode == 4 else mode
    magic = b"AX3R" if replicate else b"AX01"
    total = count * (3 if replicate else 1)
    diagnostics = ""
    if sinks & 2 and destination.exists():
        raise FileExistsError(destination)
    with ExitStack() as stack:
        sock = stack.enter_context(socket.create_connection((host, port), timeout))
        stream = stack.enter_context(sock.makefile("rb", buffering=131072))
        out = stack.enter_context(partial.open("xb")) if sinks & 2 else None
        sock.sendall(REQUEST.pack(magic, count, mode, token))
        sock.settimeout(max(timeout,60))
        header = exact(stream, 16)
        sock.settimeout(timeout + (count*SAMPLES/RATE if mode==4 else 0))
        if check_header(header, magic) != count:
            raise ValueError("wrong capture length")
        started = time.monotonic()
        if out:
            out.write(header)
            live = 0
            for index, block in enumerate(frames(stream, count, replicate)):
                arrival = time.monotonic()-started
                if arrivals is not None:
                    arrivals.append(arrival)
                if arrival <= count*SAMPLES/RATE:
                    live = index+1
                out.write(block)
                if mode==4 and index==0:
                    sock.settimeout(timeout)
        else:
            sock.settimeout(timeout + count * SAMPLES / RATE)
        if replicate:
            tag, accepted, prefix, sd_peak, net_peak, low = STATS.unpack(exact(stream, STATS.size))
            if tag != b"A3ST" or not 0 <= accepted <= prefix <= total:
                raise ValueError("bad AX3R counters")
            replay = total - prefix if sinks & 2 else 0
            diagnostics = (f" accepted_at_stop={accepted} sd_replay={replay}"
                           f" peak_sd={sd_peak} peak_tcp={net_peak} min_internal={low}")
        result = HEADER.unpack(exact(stream, 16))
        expected = (b"DONE", 0, total if sinks & 1 else 0, total if sinks & 2 else 0)
        if result != expected:
            raise ValueError(f"recorder failure {result}")
        elapsed = time.monotonic()-started
    if out:
        digest = verify(partial)[1]
        partial.rename(destination)
        return (f"{destination} SHA256={digest} "
                f"blocks_in_nominal_window={live}/{total} transfer_s={elapsed:.3f}{diagnostics}")
    return f"SD closed, {total} blocks{diagnostics}"


def probe(host, port, key, blocks):
    if len(key) != 32 or not 0 <= blocks <= 1024:
        raise ValueError("expected 32-byte token and 0–1024 probe blocks")
    with socket.create_connection((host, port), 5) as sock, sock.makefile("rb") as f:
        sock.sendall(REQUEST.pack(b"AXTP",blocks,0,key))
        dbm,channel,heap,uptime = struct.unpack(">iIII",exact(f,16))
        print(f"{host} RSSI={dbm} dBm channel={channel} heap={heap} uptime_ms={uptime}",flush=True)
        start = time.monotonic()
        for _ in range(blocks):
            exact(f,SIZE)
        if blocks:
            print(f"{blocks*SIZE*8e-6/(time.monotonic()-start):.2f} Mbit/s")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    sub = p.add_subparsers(dest="action", required=True)
    v = sub.add_parser("verify")
    v.add_argument("files", nargs="+", type=Path)
    q = sub.add_parser("probe")
    q.add_argument("host")
    q.add_argument("token", type=Path)
    q.add_argument("--blocks", type=int, default=256)
    q.add_argument("--port", type=int, default=39062)
    a = sub.add_parser("record")
    a.add_argument("--node", action="append", required=True, nargs=2,
                   metavar=("HOST", "TOKEN_FILE"))
    a.add_argument("--port", type=int, default=39062)
    a.add_argument("--blocks", type=int, default=2048)
    a.add_argument("--mode", choices=MODES, default="both")
    a.add_argument("--replicate-x", action="store_true",
                   help="AX3R test: transfer each X page three times across SPI and enabled sinks")
    a.add_argument("--out", type=Path, default=Path.cwd())
    args = p.parse_args()
    if args.action == "probe":
        return probe(args.host,args.port,args.token.read_bytes().strip(),args.blocks)
    if args.action == "verify":
        results = [verify(f) for f in args.files]
        for f, (count, digest) in zip(args.files, results):
            with f.open("rb") as src:
                label = "samples per lane (X copied twice)" if src.read(4)==b"AX3R" else "samples"
            print(f, count*SAMPLES, label, digest)
        if len(set(results)) != 1:
            raise SystemExit("recordings differ")
        return
    if len(set(h.lower() for h, _ in args.node)) != len(args.node):
        p.error("duplicate host")
    args.out.mkdir(parents=True, exist_ok=True)
    stamp = time.strftime("%Y%m%d-%H%M%S")
    nodes = [(h, Path(k).read_bytes().strip()) for h,k in args.node]
    if any(len(key)!=32 for _,key in nodes):
        p.error("expected 32-byte node tokens")
    failed = False
    suffix = "a3r" if args.replicate_x else "ax1"
    with ThreadPoolExecutor(max_workers=len(nodes)) as pool:
        jobs = [(host, pool.submit(acquire, host, args.port, key, args.blocks,
                  MODES[args.mode], args.out / f"{stamp}-{i:02d}.{suffix}", replicate=args.replicate_x))
                for i,(host,key) in enumerate(nodes)]
        for host,job in jobs:
            try:
                print(host, job.result())
            except (OSError, EOFError, ValueError) as exc:
                print(host, "FAILED", exc)
                failed = True
    if failed:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
