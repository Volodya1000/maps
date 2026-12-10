"""Experimental local formats, never imported by the application. CC BY attribution in headers."""

import gzip
import json
import sqlite3
import struct
import zlib
from pathlib import Path

import numpy as np
import rasterio
from affine import Affine
from analysis import ATTRIBUTION
from rasterio.features import rasterize, shapes

MAGIC = b"CHM2"


def pack(values, bits=2):
    values = np.asarray(values)
    if (
        bits not in (1, 2)
        or values.ndim != 2
        or not np.all(np.isfinite(values))
        or np.any(values != np.floor(values))
        or np.any(values < 0)
        or np.any(values >= (1 << bits))
    ):
        raise ValueError("unsigned 2D symbols within bit depth required")
    flat = values.astype(np.uint8).ravel()
    per_byte = 8 // bits
    padded = np.pad(flat, (0, (-flat.size) % per_byte))
    grouped = padded.reshape(-1, per_byte)
    return np.bitwise_or.reduce(
        grouped << (np.arange(per_byte, dtype=np.uint8) * bits), axis=1
    ).tobytes()


def unpack(payload, shape, bits=2):
    if bits not in (1, 2) or len(shape) != 2 or min(shape) <= 0:
        raise ValueError("invalid shape/bit depth")
    count = int(np.prod(shape))
    if len(payload) != (count * bits + 7) // 8:
        raise ValueError("payload length")
    data = np.frombuffer(payload, dtype=np.uint8)
    values = (data[:, None] >> (np.arange(8 // bits, dtype=np.uint8) * bits)) & (
        (1 << bits) - 1
    )
    return values.ravel()[:count].reshape(shape)


def write_packed(path, values, compress=False, bits=2):
    header = json.dumps(
        {
            "version": 1,
            "shape": values.shape,
            "bits": bits,
            "zlib": compress,
            "attribution": ATTRIBUTION,
        }
    ).encode()
    payload = pack(values, bits)
    if compress:
        payload = zlib.compress(payload, 9)
    Path(path).write_bytes(MAGIC + struct.pack("<I", len(header)) + header + payload)


def read_packed(path):
    data = Path(path).read_bytes()
    if data[:4] != MAGIC or len(data) < 8:
        raise ValueError("invalid magic")
    length = struct.unpack("<I", data[4:8])[0]
    header = json.loads(data[8 : 8 + length])
    if header["version"] != 1:
        raise ValueError("unsupported version")
    payload = data[8 + length :]
    if header["zlib"]:
        payload = zlib.decompress(payload)
    return unpack(payload, header["shape"], header["bits"])


def write_tiles(path, values, sparse=False, tile_size=256):
    with sqlite3.connect(path) as db:
        db.executescript(
            "CREATE TABLE metadata(value TEXT); CREATE TABLE tiles(y INTEGER,x INTEGER,h INTEGER,w INTEGER,data BLOB,PRIMARY KEY(y,x));"
        )
        db.execute(
            "INSERT INTO metadata VALUES (?)",
            (
                json.dumps(
                    {
                        "version": 1,
                        "shape": values.shape,
                        "tile_size": tile_size,
                        "default": 0,
                        "sparse": sparse,
                        "attribution": ATTRIBUTION,
                    }
                ),
            ),
        )
        for y in range(0, values.shape[0], tile_size):
            for x in range(0, values.shape[1], tile_size):
                tile = values[y : y + tile_size, x : x + tile_size]
                if sparse and not np.any(tile):
                    continue
                db.execute(
                    "INSERT INTO tiles VALUES (?,?,?,?,?)",
                    (y, x, *tile.shape, zlib.compress(pack(tile), 9)),
                )


def read_tiles(path):
    with sqlite3.connect(f"{Path(path).resolve().as_uri()}?mode=ro", uri=True) as db:
        meta = json.loads(db.execute("SELECT value FROM metadata").fetchone()[0])
        if meta["version"] != 1:
            raise ValueError("unsupported version")
        result = np.full(meta["shape"], meta["default"], dtype=np.uint8)
        seen = 0
        for y, x, h, w, data in db.execute("SELECT y,x,h,w,data FROM tiles"):
            result[y : y + h, x : x + w] = unpack(zlib.decompress(data), (h, w))
            seen += 1
        expected = np.prod(
            [(s + meta["tile_size"] - 1) // meta["tile_size"] for s in meta["shape"]]
        )
        if not meta["sparse"] and seen != expected:
            raise ValueError("missing tiles")
    return result


def read_tile(path, y, x):
    """Bounded local read: one aligned tile, including partial edge tiles."""
    with sqlite3.connect(f"{Path(path).resolve().as_uri()}?mode=ro", uri=True) as db:
        meta = json.loads(db.execute("SELECT value FROM metadata").fetchone()[0])
        size = meta["tile_size"]
        if meta["version"] != 1 or y < 0 or x < 0 or y % size or x % size:
            raise ValueError("invalid tile origin or version")
        if y >= meta["shape"][0] or x >= meta["shape"][1]:
            raise ValueError("tile outside raster")
        h, w = min(size, meta["shape"][0] - y), min(size, meta["shape"][1] - x)
        row = db.execute(
            "SELECT h,w,data FROM tiles WHERE y=? AND x=?", (y, x)
        ).fetchone()
        if row is None:
            if not meta["sparse"]:
                raise ValueError("missing tile")
            return np.full((h, w), meta["default"], dtype=np.uint8)
        if row[0:2] != (h, w):
            raise ValueError("tile shape")
        return unpack(zlib.decompress(row[2]), (h, w))


def write_vector(path, values):
    # Integer pixel coordinates, deliberately no geographic coordinates.
    features = [
        {"type": "Feature", "geometry": geometry, "properties": {"c": int(value)}}
        for geometry, value in shapes(values, transform=Affine.identity())
    ]
    document = {
        "type": "FeatureCollection",
        "features": features,
        "shape": values.shape,
        "coordinate_system": "local pixel grid",
        "attribution": ATTRIBUTION,
    }
    with gzip.open(path, "wt", encoding="utf-8") as stream:
        json.dump(document, stream, separators=(",", ":"))


def read_vector(path):
    with gzip.open(path, "rt", encoding="utf-8") as stream:
        document = json.load(stream)
    return rasterize(
        ((f["geometry"], f["properties"]["c"]) for f in document["features"]),
        out_shape=tuple(document["shape"]),
        dtype="uint8",
        transform=Affine.identity(),
    )


def read_any(path):
    path = Path(path)
    if path.suffix == ".tif":
        with rasterio.open(path) as src:
            return src.read(1)
    if path.suffix == ".sqlite":
        return read_tiles(path)
    if path.suffix == ".gz":
        return read_vector(path)
    return read_packed(path)
