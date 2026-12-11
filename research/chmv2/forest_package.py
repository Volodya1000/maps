"""Prepare the small Minsk forest experiment from local CHMv2 COGs and the OSM fixture."""

import argparse
import hashlib
import json
import math
import shutil
import sqlite3
from contextlib import ExitStack, closing
from pathlib import Path
from tempfile import TemporaryDirectory

import numpy as np
import rasterio
from affine import Affine
from analysis import ATTRIBUTION, Config, classify
from forest_polygons import split_forests
from pyproj import Transformer
from rasterio.windows import Window

TILES = {
    "1203003110": "eb79eb85518f7b1d6c2e012d465dfba56954464b666c259be884dbe78f5ed9bf",
    "1203003112": "e8b2a3f5422499cf5508d4646c2b6478bacaafedf516b0958578f47898ac08b4",
}
X_PER_DEGREE, Y_PER_DEGREE = 10000, 20000
WINDOW_METRES = 20
CONFIG = Config()


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def row_counts(src, xs, y, side):
    """Exact counts for overlapping native-pixel windows, clipped to this tile."""
    centres = np.floor((xs - src.transform.c) / src.transform.a).astype(int)
    left = np.clip(centres - side // 2, 0, src.width)
    right = np.clip(centres - side // 2 + side, 0, src.width)
    top = math.floor((y - src.transform.f) / src.transform.e) - side // 2
    bottom = min(top + side, src.height)
    top = max(top, 0)
    start, stop = int(left.min()), int(right.max())
    if top >= bottom or start >= stop:
        return np.zeros((3, len(xs)), dtype=int)
    heights = src.read(
        1, window=Window(start, top, stop - start, bottom - top), masked=True
    )
    valid = ~np.ma.getmaskarray(heights)
    crowns = valid & (heights.data >= CONFIG.height_m)
    bands = [valid, crowns, np.where(crowns, heights.data, 0)]
    sums = np.array([band.sum(axis=0, dtype=np.int64).cumsum() for band in bands])
    sums = np.pad(sums, ((0, 0), (1, 0)))
    return sums[:, right - start] - sums[:, left - start]


def sample_grid(db, sources, bounds):
    west, south, east, north = bounds
    x0, x1 = math.floor(west * X_PER_DEGREE), math.ceil(east * X_PER_DEGREE)
    y0, y1 = math.floor(south * Y_PER_DEGREE), math.ceil(north * Y_PER_DEGREE)
    transform = Transformer.from_crs(4326, 3857, always_xy=True)
    xs, _ = transform.transform(
        (np.arange(x0, x1) + 0.5) / X_PER_DEGREE, np.zeros(x1 - x0)
    )
    classes = np.full((y1 - y0, x1 - x0), 3, dtype=np.uint8)
    db.execute("""CREATE TABLE canopy_samples(x INTEGER,y INTEGER,valid INTEGER NOT NULL CHECK(valid>0),
        crowns INTEGER NOT NULL CHECK(crowns BETWEEN 0 AND valid),height_sum INTEGER NOT NULL CHECK(height_sum>=0),
        PRIMARY KEY(x,y)) WITHOUT ROWID""")
    for row, iy in enumerate(reversed(range(y0, y1))):
        lat = (iy + 0.5) / Y_PER_DEGREE
        _, y = transform.transform(west, lat)
        ground_step = sources[0].transform.a * math.cos(math.radians(lat))
        side = round(WINDOW_METRES / ground_step)
        valid, crowns, heights = sum(row_counts(src, xs, y, side) for src in sources)
        cover = np.divide(crowns, valid, where=valid > 0, out=np.zeros(len(xs)))
        classes[row] = classify(cover, valid / side**2, CONFIG)
        db.executemany(
            "INSERT INTO canopy_samples VALUES(?,?,?,?,?)",
            (
                (x0 + int(i), iy, int(valid[i]), int(crowns[i]), int(heights[i]))
                for i in np.flatnonzero(classes[row] != 3)
            ),
        )
    affine = Affine(
        1 / X_PER_DEGREE, 0, x0 / X_PER_DEGREE, 0, -1 / Y_PER_DEGREE, y1 / Y_PER_DEGREE
    )
    return classes, affine


def prepare(base, sources, destination):
    manifest = json.loads((base / "manifest.json").read_text())
    if (
        manifest["region_id"] != "minsk-drozdy-novinki"
        or digest(base / "geodata.sqlite") != manifest["database_sha256"]
    ):
        raise ValueError("Expected verified Minsk test package")
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=destination.parent) as tmp, ExitStack() as stack:
        staged = Path(tmp) / "package"
        shutil.copytree(base, staged, ignore=shutil.ignore_patterns("source*"))
        rasters = []
        for tile, checksum in TILES.items():
            path = sources / f"{tile}.tif"
            if digest(path) != checksum:
                raise ValueError(f"CHMv2 SHA-256 differs: {path}")
            rasters.append(stack.enter_context(rasterio.open(path)))
        db_path = staged / "geodata.sqlite"
        with closing(sqlite3.connect(db_path)) as db, db:
            classes, affine = sample_grid(db, rasters, manifest["bounds"])
            split_forests(db, classes, affine)
            manifest["feature_counts"] = dict(
                db.execute("SELECT kind,count(*) FROM features GROUP BY kind")
            )
        manifest.update(
            canopy_grid_version=1,
            database_sha256=digest(db_path),
            attribution=manifest["attribution"] + " · Meta/WRI CHMv2 (CC BY 4.0)",
            status="Эксперимент CHMv2 · тёмно-зелёный лес обходится, светло-зелёный допускает проход.",
        )
        manifest["route_examples"] = [
            {
                "name": "Пример · Обход густого леса",
                "start": [27.4985777, 53.9434215],
                "end": [27.4966130, 53.9451822],
            },
            {
                "name": "Пример · Через негустой лес",
                "start": [27.5113293, 53.9557120],
                "end": [27.5098113, 53.9568374],
            },
        ]
        manifest["sources"].append(
            {
                "name": "Meta/WRI CHMv2",
                "license": "CC BY 4.0",
                "url": "https://registry.opendata.aws/dataforgood-fb-forestsv2/",
                "tiles_sha256": TILES,
            }
        )
        manifest["limitations"].append(
            "Сомкнутость крон CHMv2 не измеряет подлесок или проходимость на земле."
        )
        (staged / "manifest.json").write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2) + "\n"
        )
        (staged / "licenses/CHMv2.txt").write_text(
            ATTRIBUTION + "\n" + Path(__file__).with_name("ATTRIBUTION.md").read_text()
        )
        staged.rename(destination)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("base", "sources", "destination"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    prepare(args.base, args.sources, args.destination)
