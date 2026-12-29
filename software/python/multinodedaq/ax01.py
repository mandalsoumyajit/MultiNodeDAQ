"""AX01 one-axis real ADC mode. See software/docs/AX01.md."""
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
RATE, SAMPLES = 390625, 2048
SIZE = SAMPLES * 3 + 8
MODES = {"sd": 1, "wifi": 2, "both": 3, "deferred": 4}


def exact(stream, n):
    data = stream.read(n)
    if len(data) != n:
        raise EOFError(f"short AX01 read ({len(data)}/{n})")
    return data


def check_header(raw):
    magic, rate, size, blocks = HEADER.unpack(raw)
    if (magic, rate, size) != (b"AX01", RATE, SAMPLES) or not 1 <= blocks <= 65535:
        raise ValueError("invalid AX01 header")
    return blocks


def frames(stream, count):
    for index in range(count):
        block = exact(stream, SIZE)
        if int.from_bytes(block[:4], "big") != index:
            raise ValueError(f"sequence gap at block {index}")
        if binascii.crc32(block[4:-4]) != int.from_bytes(block[-4:], "big"):
            raise ValueError(f"CRC failure at block {index}")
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
        count = check_header(header)
        digest = hashlib.sha256(header)
        for block in frames(source, count):
            digest.update(block)
        if source.read(1):
            raise ValueError("trailing data")
        return count, digest.hexdigest()


def acquire(host, port, token, count, mode, destination, timeout=10):
    if len(token) != 32 or not 1 <= count <= 65535 or mode not in MODES.values():
        raise ValueError("invalid token length, count or mode")
    partial = destination.with_suffix(".part")
    sinks = 3 if mode == 4 else mode
    if sinks & 2 and destination.exists():
        raise FileExistsError(destination)
    with ExitStack() as stack:
        sock = stack.enter_context(socket.create_connection((host, port), timeout))
        stream = stack.enter_context(sock.makefile("rb", buffering=131072))
        out = stack.enter_context(partial.open("xb")) if sinks & 2 else None
        sock.sendall(REQUEST.pack(b"AX01", count, mode, token))
        sock.settimeout(max(timeout,60))
        header = exact(stream, 16)
        sock.settimeout(timeout + (count*SAMPLES/RATE if mode==4 else 0))
        if check_header(header) != count:
            raise ValueError("wrong capture length")
        started = time.monotonic()
        if out:
            out.write(header)
            live = 0
            for index, block in enumerate(frames(stream, count)):
                if time.monotonic()-started <= count*SAMPLES/RATE:
                    live = index+1
                out.write(block)
                if mode==4 and index==0:
                    sock.settimeout(timeout)
        else:
            sock.settimeout(timeout + count * SAMPLES / RATE)
        result = HEADER.unpack(exact(stream, 16))
        expected = (b"DONE", 0, count if sinks & 1 else 0, count if sinks & 2 else 0)
        if result != expected:
            raise ValueError(f"recorder failure {result}")
        elapsed = time.monotonic()-started
    if out:
        digest = verify(partial)[1]
        partial.rename(destination)
        return (f"{destination} SHA256={digest} "
                f"blocks_in_nominal_window={live}/{count} transfer_s={elapsed:.3f}")
    return f"SD closed, {count} blocks"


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
    a.add_argument("--out", type=Path, default=Path.cwd())
    args = p.parse_args()
    if args.action == "probe":
        return probe(args.host,args.port,args.token.read_bytes().strip(),args.blocks)
    if args.action == "verify":
        results = [verify(f) for f in args.files]
        for f, (count, digest) in zip(args.files, results):
            print(f, count*SAMPLES, "samples", digest)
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
    with ThreadPoolExecutor(max_workers=len(nodes)) as pool:
        jobs = [(host, pool.submit(acquire, host, args.port, key, args.blocks,
                  MODES[args.mode], args.out / f"{stamp}-{i:02d}.ax1"))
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
