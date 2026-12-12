"""Build/read a local research catalog. Geographic output stays in ignored work/."""

import argparse
import json
import sqlite3
from pathlib import Path

import rasterio
from analysis import ATTRIBUTION
from rasterio.warp import transform_bounds


def build(prepared, results):
    provenance = json.loads((prepared / "provenance.json").read_text())
    target = results / "catalog.sqlite"
    target.unlink(missing_ok=True)
    with sqlite3.connect(target) as db:
        db.executescript("""
            CREATE TABLE metadata(attribution TEXT);
            CREATE TABLE grids(id INTEGER PRIMARY KEY, directory TEXT UNIQUE,
                step_m INTEGER, crs TEXT, affine_json TEXT, height INTEGER, width INTEGER);
            CREATE VIRTUAL TABLE footprints USING rtree(id,min_lon,max_lon,min_lat,max_lat);
        """)
        db.execute("INSERT INTO metadata VALUES (?)", (ATTRIBUTION,))
        for sample in provenance["samples"]:
            for step in (1, 2, 5, 10, 20):
                directory = f"{sample['name']}_{step}m"
                with rasterio.open(results / directory / "height_raw.tif") as src:
                    left, bottom, right, top = transform_bounds(
                        src.crs, 4326, *src.bounds
                    )
                    row = db.execute(
                        "INSERT INTO grids(directory,step_m,crs,affine_json,height,width) VALUES (?,?,?,?,?,?)",
                        (
                            directory,
                            step,
                            str(src.crs),
                            json.dumps(list(src.transform)),
                            src.height,
                            src.width,
                        ),
                    )
                    db.execute(
                        "INSERT INTO footprints VALUES (?,?,?,?,?)",
                        (row.lastrowid, left, right, bottom, top),
                    )
    return target


def lookup(path, lon, lat, step):
    """Candidates by output rectangle; inspect validity mask before using a cell."""
    with sqlite3.connect(f"{Path(path).resolve().as_uri()}?mode=ro", uri=True) as db:
        return db.execute(
            """SELECT directory,crs,affine_json,height,width FROM grids
            JOIN footprints USING(id) WHERE min_lon<=? AND max_lon>=?
            AND min_lat<=? AND max_lat>=? AND step_m=? ORDER BY directory""",
            (lon, lon, lat, lat, step),
        ).fetchall()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    b = sub.add_parser("build")
    b.add_argument("prepared", type=Path)
    b.add_argument("results", type=Path)
    q = sub.add_parser("query")
    q.add_argument("catalog", type=Path)
    q.add_argument("lon", type=float)
    q.add_argument("lat", type=float)
    q.add_argument("step", type=int, choices=(1, 2, 5, 10, 20))
    args = parser.parse_args()
    if args.command == "build":
        path = build(args.prepared, args.results)
        print(json.dumps({"bytes": path.stat().st_size, "catalog": str(path)}))
    else:
        print(json.dumps(lookup(args.catalog, args.lon, args.lat, args.step)))


if __name__ == "__main__":
    main()
