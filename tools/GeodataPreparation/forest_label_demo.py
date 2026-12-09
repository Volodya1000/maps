"""Create four invented forest squares for a small offline UI demonstration."""

import argparse
import hashlib
import json
import sqlite3
from contextlib import closing
from pathlib import Path

from shapely.geometry import box


def create_package(output: Path) -> None:
    output.mkdir(parents=True, exist_ok=True)
    database = output / "geodata.sqlite"
    if database.exists():
        raise FileExistsError(database)
    # North-west broadleaved, north-east needleleaved, south-west mixed;
    # the south-east square deliberately has no reported type.
    squares = (
        (0.0005, 0.004, 1),
        (0.004, 0.004, 2),
        (0.0005, 0.0005, 3),
        (0.004, 0.0005, None),
    )
    with closing(sqlite3.connect(database)) as connection:
        connection.executescript("""
            CREATE TABLE features(id INTEGER PRIMARY KEY,kind TEXT,wkb BLOB,name TEXT,approval_id TEXT,source_id TEXT);
            CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
            CREATE TABLE forest_attributes(feature_id INTEGER PRIMARY KEY REFERENCES features(id),leaf_type INTEGER NOT NULL);
            """)
        for ident, (west, south, leaf_type) in enumerate(squares, 1):
            polygon = box(west, south, west + 0.0025, south + 0.0025)
            connection.execute(
                "INSERT INTO features VALUES(?, 'Forest', ?, '', NULL, ?)",
                (ident, polygon.wkb, f"synthetic/forest/{ident}"),
            )
            connection.execute(
                "INSERT INTO feature_index VALUES(?,?,?,?,?)",
                (ident, west, west + 0.0025, south, south + 0.0025),
            )
            if leaf_type is not None:
                connection.execute(
                    "INSERT INTO forest_attributes VALUES(?,?)", (ident, leaf_type)
                )
        connection.commit()
        connection.execute("VACUUM")
    manifest = {
        "schema_version": 1,
        "forest_attributes_version": 1,
        "region_id": "synthetic-forest-label-demo",
        "coordinate_system": "EPSG:4326",
        "bounds": [0, 0, 0.007, 0.007],
        "database_sha256": hashlib.sha256(database.read_bytes()).hexdigest(),
        "attribution": "Synthetic test fixture",
        "status": "Invented demonstration only",
        "terrain": False,
        "sources": [],
        "feature_counts": {"Forest": 4},
    }
    (output / "manifest.json").write_text(
        json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    create_package(parser.parse_args().output)
