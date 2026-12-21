"""Bake the two fallback scales once, without changing the measured grid."""

import io
import math

import numpy as np
from PIL import Image

from .blocks import N, decode

# The opaque, unantialiased Forest fill from GeodataPreparation/map_preview.py.
FOREST = (188, 214, 176)
PALETTE = np.array(
    [
        FOREST,
        (228, 241, 189),
        (208, 233, 165),
        (185, 223, 144),
        (160, 210, 127),
        (133, 197, 113),
        (104, 182, 103),
        (75, 165, 97),
        (49, 137, 90),
        (27, 107, 75),
        (11, 75, 57),
    ],
    dtype=np.uint8,
)
BAND_COUNT = len(PALETTE) - 1
NATIVE_RESOLUTION = 40075016.68557849 / (1024 * 32768)


def centres(start, stop, count):
    return start + (np.arange(count) + 0.5) * ((stop - start) / count)


def paint(db, bounds, png):
    """Point sample the same cell as the tile renderer at each Mercator pixel centre."""
    west, south, east, north = bounds
    with Image.open(io.BytesIO(png)) as source:
        rgb = np.array(source.convert("RGB"))
    forest = np.all(rgb == FOREST, axis=2)
    if not forest.any():
        return png

    def project(lat):
        return math.asinh(math.tan(math.radians(lat)))

    xs = np.floor(centres(west, east, rgb.shape[1]) * 10000).astype(int)
    merc = centres(project(north), project(south), rgb.shape[0])
    ys = np.floor(np.degrees(np.arctan(np.sinh(merc))) * 20000).astype(int)
    lat = np.radians((ys + 0.5) / 20000)
    sides = np.rint(20 / (NATIVE_RESOLUTION * np.cos(lat))).astype(int)
    required = (4 * sides**2 + 4) // 5

    # Seek a short y interval per x using the WITHOUT ROWID primary key.
    rows = {y: np.flatnonzero(ys // N == y) for y in np.unique(ys // N)}
    for x in np.unique(xs // N):
        cols = np.flatnonzero(xs // N == x)
        for y, payload in db.execute(
            "SELECT y,payload FROM canopy_blocks WHERE x=? AND y BETWEEN ? AND ?",
            (int(x), int(ys[-1] // N), int(ys[0] // N)),
        ):
            if y not in rows:
                continue
            iy, ix = np.nonzero(forest[np.ix_(rows[y], cols)])
            if not len(iy):
                continue
            i, j = rows[y][iy], cols[ix]
            crowns, valid = decode(payload)[ys[i] % N, xs[j] % N].astype(int).T
            # As in CanopyRasterizer, leave unsupported measurements in the OSM colour.
            measured = valid >= required[i]
            bands = 1 + crowns[measured] * BAND_COUNT // valid[measured]
            rgb[i[measured], j[measured]] = PALETTE[np.minimum(bands, BAND_COUNT)]

    output = io.BytesIO()
    Image.fromarray(rgb).save(output, format="PNG")
    return output.getvalue()


def prepare_previews(db, bounds):
    db.execute("ALTER TABLE map_overview ADD COLUMN canopy_png BLOB")
    db.execute("ALTER TABLE regional_previews ADD COLUMN canopy_png BLOB")
    (overview,) = db.execute("SELECT png FROM map_overview").fetchone()
    db.execute("UPDATE map_overview SET canopy_png=?", (paint(db, bounds, overview),))
    # Materialize only identifiers before updating the table being read.
    ids = db.execute("SELECT rowid FROM regional_previews").fetchall()
    for (key,) in ids:
        *area, png = db.execute(
            "SELECT west,south,east,north,png FROM regional_previews WHERE rowid=?",
            (key,),
        ).fetchone()
        db.execute(
            "UPDATE regional_previews SET canopy_png=? WHERE rowid=?",
            (paint(db, area, png), key),
        )
