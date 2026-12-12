"""Stream one georeferenced CHMv2 source into bounded, lossless forest blocks."""

import ctypes
import math
import sqlite3
import struct
from pathlib import Path

import numpy as np
import rasterio
import shapely
from affine import Affine
from pyproj import Transformer
from rasterio.enums import MaskFlags
from rasterio.features import rasterize
from rasterio.windows import Window
from scipy.ndimage import maximum_filter

from .blocks import encode


def kernel(library):
    native = ctypes.CDLL(str(library.resolve())).windows
    native.argtypes = [
        ctypes.c_void_p,
        ctypes.c_void_p,
        ctypes.c_int,
        ctypes.c_int,
        ctypes.c_void_p,
        ctypes.c_void_p,
        ctypes.c_int,
        ctypes.c_void_p,
        ctypes.c_int,
        ctypes.c_void_p,
    ]
    native.restype = None
    return native


def geometry_mask(osmdb, ix, iy):
    w, s = ix[0] / 10000, iy[-1] / 20000
    e, n = (ix[-1] + 1) / 10000, (iy[0] + 1) / 20000
    db = sqlite3.connect(f"file:{osmdb}?mode=ro", uri=True)
    try:
        rows = db.execute(
            "select f.wkb from feature_index i cross join features f on f.id=i.id where minx<=? and maxx>=? and miny<=? and maxy>=? and f.kind='Forest'",
            (e + 0.001, w - 0.001, n + 0.001, s - 0.001),
        )
        geoms = [shapely.from_wkb(wkb) for (wkb,) in rows]
    finally:
        db.close()
    if not geoms:
        return np.zeros((len(iy), len(ix)), dtype="uint8")
    mask = rasterize(
        geoms,
        out_shape=(len(iy), len(ix)),
        transform=Affine(1 / 10000, 0, w, 0, -1 / 20000, n),
        all_touched=True,
        dtype="uint8",
        default_value=1,
    )
    return maximum_filter(mask, size=5)


def process(fname, osmdb, out, library):
    native = kernel(library)
    dest = out / (Path(fname).stem + ".bin")
    if dest.exists():
        return dest.stat().st_size
    with rasterio.Env(GDAL_CACHEMAX=128 * 1024 * 1024), rasterio.open(fname) as src:
        if (
            src.crs.to_epsg() != 3857
            or src.width != 32768
            or src.height != 32768
            or src.dtypes[0] != "uint8"
            or src.transform.b != 0
            or src.transform.d != 0
            or not math.isclose(src.transform.a, 40075016.68557849 / (1024 * 32768))
            or not math.isclose(src.transform.a, -src.transform.e)
        ):
            raise ValueError(f"Unexpected native CHMv2 grid in {fname}")
        geo = Transformer.from_crs(3857, 4326, always_xy=True)
        merc = Transformer.from_crs(4326, 3857, always_xy=True)
        # Include centres just beyond a COG so the adjacent tile can contribute to the same 20 m window.
        w, s = geo.transform(src.bounds.left - 30, src.bounds.bottom - 30)
        e, n = geo.transform(src.bounds.right + 30, src.bounds.top + 30)
        ix = np.arange(math.floor(w * 10000), math.ceil(e * 10000))
        iy = np.arange(math.ceil(n * 20000) - 1, math.floor(s * 20000) - 1, -1)
        lat = (iy + 0.5) / 20000
        xx, _ = merc.transform((ix + 0.5) / 10000, np.zeros(ix.shape))
        _, yy = merc.transform(np.zeros(lat.shape), lat)
        px = np.floor((xx - src.transform.c) / src.transform.a).astype("int32")
        py = np.floor((yy - src.transform.f) / src.transform.e).astype("int32")
        sides = np.rint(20 / (src.transform.a * np.cos(np.deg2rad(lat)))).astype(
            "int32"
        )
        keep = geometry_mask(osmdb, ix, iy)
        data = np.zeros((len(iy), len(ix), 2), dtype="<u2")
        full = MaskFlags.all_valid in src.mask_flag_enums[0]
        for j in range(0, len(iy), 72):
            ns = sides[j : j + 72]
            cy = py[j : j + 72]
            if not keep[j : j + 72].any():
                continue
            y0 = max(0, int((cy - ns // 2).min()))
            y1 = min(src.height, int((cy - ns // 2 + ns).max()))
            if y1 <= y0:
                continue
            window = Window(0, y0, src.width, y1 - y0)
            image = src.read(1, window=window)
            valid = None if full else src.read_masks(1, window=window)
            rel = cy - y0
            native(
                image.ctypes.data,
                valid.ctypes.data if valid is not None else None,
                len(image),
                src.width,
                rel.ctypes.data,
                ns.ctypes.data,
                len(cy),
                px.ctypes.data,
                len(px),
                data[j:].ctypes.data,
            )
        data[keep == 0] = 0
        # Two planar delta streams eliminate redundant coordinates and repeated counts.
        # Each block is independently readable. Partial edge cells are merged by grid address.
        with dest.with_suffix(".tmp").open("wb") as f:
            for j in range(0, len(iy), 128):
                for i in range(0, len(ix), 128):
                    a = data[j : j + 128, i : i + 128]
                    if not a[:, :, 1].any():
                        continue
                    b = encode(a)
                    f.write(
                        struct.pack(
                            "<iiHHI", ix[i], iy[j], a.shape[1], a.shape[0], len(b)
                        )
                    )
                    f.write(b)
        dest.with_suffix(".tmp").replace(dest)
        print(dest.stem, int(keep.sum()), dest.stat().st_size, flush=True)
        return dest.stat().st_size
