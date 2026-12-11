"""Compare value quantisation and spatial coarsening on verified Minsk counts."""

import argparse
import hashlib
import json
import shutil
import sqlite3
import zlib
from contextlib import closing
from pathlib import Path

import numpy as np
import shapely

from .country.blocks import N, encode


def run(measured, original, destination, report):
    metadata = json.loads((measured / "manifest.json").read_text())
    with closing(sqlite3.connect(measured / "geodata.sqlite")) as db:
        rows = np.array(
            db.execute("select x,y,crowns,valid from canopy_samples").fetchall()
        )
    x0, y0 = rows[:, :2].min(axis=0) // N * N
    x1, y1 = (rows[:, :2].max(axis=0) // N + 1) * N
    counts = np.zeros((y1 - y0, x1 - x0, 2), dtype=np.uint16)
    counts[rows[:, 1] - y0, rows[:, 0] - x0] = rows[:, 2:]
    crowns, valid = counts[:, :, 0], counts[:, :, 1]
    cover = np.divide(crowns, valid, out=np.zeros(crowns.shape), where=valid > 0)
    with closing(sqlite3.connect(original / "geodata.sqlite")) as db:
        forest = shapely.union_all(
            [
                shapely.from_wkb(wkb)
                for (wkb,) in db.execute("select wkb from features where kind='Forest'")
            ]
        )
    xs, ys = np.meshgrid(
        (np.arange(x0, x1) + 0.5) / 10000, (np.arange(y0, y1) + 0.5) / 20000
    )
    selected = (valid > 0) & shapely.contains_xy(forest, xs, ys)
    dense = cover >= 0.7

    def differences(values):
        delta = np.abs(values[selected] - cover[selected]) * 100
        classified = values >= 0.7
        return {
            "mean_error_percentage_points": float(delta.mean()),
            "max_error_percentage_points": float(delta.max()),
            "false_blocked_cells": int((selected & ~dense & classified).sum()),
            "false_open_cells": int((selected & dense & ~classified).sum()),
        }

    levels = np.array([0, 0.25, 0.75, 1])
    quantised = levels[np.abs(cover[:, :, None] - levels).argmin(axis=2)]
    results = {
        "source_database_sha256": metadata["database_sha256"],
        "source_tiles_sha256": metadata["sources"][-1]["tiles_sha256"],
        "measured_cells": len(rows),
        "measured_forest_cells": int(selected.sum()),
        "scope": "Minsk fixture, not a representative national or ground-truth sample",
        "four_representatives_0_25_75_100": differences(quantised),
        "integer_percent_floor": differences(np.floor(cover * 100) / 100),
        "spatial_coarsening": [],
    }
    for step in (2, 4):
        sums = (
            counts.astype(np.uint64)
            .reshape(counts.shape[0] // step, step, counts.shape[1] // step, step, 2)
            .sum(axis=(1, 3))
        )
        coarse = np.divide(
            sums[:, :, 0],
            sums[:, :, 1],
            out=np.zeros(sums.shape[:2]),
            where=sums[:, :, 1] > 0,
        )
        expanded = coarse.repeat(step, axis=0).repeat(step, axis=1)
        results["spatial_coarsening"].append(
            {"step_multiplier": step, **differences(expanded)}
        )

    shutil.copytree(original, destination)
    sizes = {
        "exact_counts_zlib": 0,
        "four_bands_plus_validity_zlib": 0,
        "integer_percent_zlib": 0,
    }
    with closing(sqlite3.connect(destination / "geodata.sqlite")) as db, db:
        db.execute(
            "create table canopy_blocks(x integer,y integer,payload blob not null,primary key(x,y)) without rowid"
        )
        for y in range(0, counts.shape[0], N):
            for x in range(0, counts.shape[1], N):
                block = counts[y : y + N, x : x + N]
                if not block[:, :, 1].any():
                    continue
                payload = encode(block)
                db.execute(
                    "insert into canopy_blocks values(?,?,?)",
                    (int((x0 + x) // N), int((y0 + y) // N), payload),
                )
                values = cover[y : y + N, x : x + N]
                known = block[:, :, 1] > 0
                bands = np.digitize(values, [0.25, 0.5, 0.7]).astype(np.uint8)
                packed = np.packbits(
                    np.stack((known, (bands & 1) != 0, (bands & 2) != 0))
                ).tobytes()
                sizes["exact_counts_zlib"] += len(payload)
                sizes["four_bands_plus_validity_zlib"] += len(zlib.compress(packed, 6))
                percent = np.where(known, np.floor(values * 100), 255).astype(np.uint8)
                sizes["integer_percent_zlib"] += len(
                    zlib.compress(percent.tobytes(), 6)
                )
    manifest = json.loads((destination / "manifest.json").read_text())
    manifest.update(canopy_grid_version=3, route_examples=metadata["route_examples"])
    manifest["database_sha256"] = hashlib.sha256(
        (destination / "geodata.sqlite").read_bytes()
    ).hexdigest()
    (destination / "manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n"
    )
    results["compressed_block_payload_bytes"] = sizes
    report.parent.mkdir(parents=True, exist_ok=True)
    report.write_text(json.dumps(results, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(results, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("measured", "original", "destination", "report"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    run(args.measured, args.original, args.destination, args.report)
