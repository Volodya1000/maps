"""Exercise the real application planner and check it against independent cell counts."""

import argparse
import functools
import json
import math
import sqlite3
import subprocess
import zlib
from pathlib import Path

SIDE = 128
CELLS = SIDE * SIDE


def verify(package, output):
    examples = json.loads(Path(__file__).with_name("examples.json").read_text())
    output.mkdir(parents=True, exist_ok=True)
    with sqlite3.connect(f"file:{package / 'geodata.sqlite'}?mode=ro", uri=True) as db:

        @functools.lru_cache(maxsize=16)
        def block(x, y):
            row = db.execute(
                "select payload from canopy_blocks where x=? and y=?", (x, y)
            ).fetchone()
            if row is None:
                raise ValueError(f"No measurement at test location in block {x},{y}")
            return zlib.decompress(row[0])

        def dense(lon, lat):
            x, y = math.floor(lon * 10000), math.floor(lat * 20000)
            data = block(x // SIDE, y // SIDE)
            start = (y % SIDE) * SIDE
            end = start + x % SIDE + 1
            values = []
            for plane in (0, CELLS):
                low = sum(data[plane + start : plane + end])
                high = sum(data[2 * CELLS + plane + start : 2 * CELLS + plane + end])
                values.append((low + (high << 8)) % 65536)
            crowns, valid = values
            if not valid or crowns > valid:
                raise ValueError("Test path left the measured forest")
            return 10 * crowns >= 7 * valid

        def crosses(points):
            for (x, y), (u, v) in zip(points, points[1:], strict=False):
                steps = 1 + math.ceil(8 * max(abs(u - x) * 10000, abs(v - y) * 20000))
                if any(
                    dense(x + (u - x) * i / steps, y + (v - y) * i / steps)
                    for i in range(steps + 1)
                ):
                    return True
            return False

        for i, example in enumerate(examples):
            points = [example["start"], example["end"]]
            if crosses(points) != example["detour"]:
                raise ValueError(f"Unexpected canopy on straight line: {example}")
            route = output / f"route-{i + 1}.geojson"
            subprocess.run(
                [
                    "dotnet",
                    "tools/CableRoutePlanner.Verify/bin/Release/net8.0/CableRoutePlanner.Verify.dll",
                    str(package),
                    str(route),
                    *[f"{lat},{lon}" for lon, lat in points],
                ],
                check=True,
            )
            selected = json.loads(route.read_text())["features"][0]
            path = selected["geometry"]["coordinates"]
            if crosses(path) or (len(path) > 2) != example["detour"]:
                raise ValueError(f"Wrong path through forest: {example}")
            print(
                example["name"],
                "vertices",
                len(path),
                "length",
                selected["properties"]["metrics"]["LengthMetres"],
                flush=True,
            )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--output", type=Path, default=Path("artifacts/forest-routes"))
    args = parser.parse_args()
    verify(args.package, args.output)
