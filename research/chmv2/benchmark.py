"""Read one local artifact in a fresh process; warm full scan, Linux RSS, no network."""

import argparse
import json
import time
from pathlib import Path

import numpy as np
from storage import read_any, read_tile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("path")
parser.add_argument("--tile", nargs=2, type=int, metavar=("Y", "X"))
args = parser.parse_args()


def read():
    return (
        read_tile(args.path, *args.tile)
        if args.tile is not None
        else read_any(args.path)
    )


def peak_rss_bytes():
    # ru_maxrss can retain the forking parent's high-water mark across exec.
    # Linux VmHWM measures the current executable's address space instead.
    status = Path("/proc/self/status").read_text()
    return (
        int(
            next(
                line for line in status.splitlines() if line.startswith("VmHWM:")
            ).split()[1]
        )
        * 1024
    )


start = time.perf_counter()
values = read()
first = time.perf_counter() - start
expected = int(values.sum(dtype=np.uint64))
times = []
for _ in range(7):
    start = time.perf_counter()
    values = read()
    times.append(time.perf_counter() - start)
    if int(values.sum(dtype=np.uint64)) != expected:
        raise ValueError("unstable read")
print(
    json.dumps(
        {
            "first_ms": first * 1000,
            "median_ms": float(np.median(times)) * 1000,
            "peak_rss_bytes": peak_rss_bytes(),
            "checksum_sum": expected,
            "pixels": values.size,
        }
    )
)
