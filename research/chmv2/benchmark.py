"""Read one local artifact in a fresh process; warm full scan, Linux RSS, no network."""

import json
import resource
import sys
import time

import numpy as np
from storage import read_any

start = time.perf_counter()
values = read_any(sys.argv[1])
first = time.perf_counter() - start
expected = int(values.sum(dtype=np.uint64))
times = []
for _ in range(7):
    start = time.perf_counter()
    values = read_any(sys.argv[1])
    times.append(time.perf_counter() - start)
    if int(values.sum(dtype=np.uint64)) != expected:
        raise ValueError("unstable read")
print(
    json.dumps(
        {
            "first_ms": first * 1000,
            "median_ms": float(np.median(times)) * 1000,
            "peak_rss_bytes": resource.getrusage(resource.RUSAGE_SELF).ru_maxrss * 1024,
            "checksum_sum": expected,
            "pixels": values.size,
        }
    )
)
