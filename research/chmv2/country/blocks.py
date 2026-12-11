"""Align source windows on one country grid, summing contributions at COG seams."""

import sqlite3
import struct
import zlib

import numpy as np

N = 128


def encode(a):
    d = np.moveaxis(a, 2, 0).copy()
    d[:, :, 1:] -= d[:, :, :-1]
    return zlib.compress(
        np.stack((d.astype(np.uint8), (d >> 8).astype(np.uint8))).tobytes(), 6
    )


def decode(p, height=N, width=N):
    a = np.frombuffer(zlib.decompress(p), dtype="uint8").reshape(2, 2, height, width)
    return np.moveaxis(
        (a[0].astype("uint16") | (a[1].astype("uint16") << 8)).cumsum(
            2, dtype="uint16"
        ),
        0,
        2,
    )


def blocks(path):
    with path.open("rb") as stream:
        while header := stream.read(16):
            x, y, width, height, length = struct.unpack("<iiHHI", header)
            yield x, y, decode(stream.read(length), height, width)


def merge(db, path):
    pieces = list(blocks(path))
    if not pieces:
        return
    x0 = min(x for x, _, _ in pieces) // N
    y0 = min(y - len(a) + 1 for _, y, a in pieces) // N
    x1 = (max(x + a.shape[1] - 1 for x, _, a in pieces) // N) + 1
    y1 = max(y for _, y, _ in pieces) // N + 1
    data = np.zeros(((y1 - y0) * N, (x1 - x0) * N, 2), dtype=np.uint16)
    for x, y, a in pieces:
        i = x - x0 * N
        j = y - len(a) + 1 - y0 * N
        data[j : j + len(a), i : i + a.shape[1]] = a[::-1]
    for y in range(y0, y1):
        for x in range(x0, x1):
            t = data[(y - y0) * N : (y - y0 + 1) * N, (x - x0) * N : (x - x0 + 1) * N]
            if not t[:, :, 1].any():
                continue
            previous = db.execute(
                "select payload from canopy_blocks where x=? and y=?", (x, y)
            ).fetchone()
            if previous:
                t += decode(previous[0])
            db.execute(
                "insert or replace into canopy_blocks values(?,?,?)", (x, y, encode(t))
            )


def run(paths, dest):
    db = sqlite3.connect(dest)
    db.execute("pragma journal_mode=truncate")
    db.execute(
        "create table if not exists canopy_blocks(x integer,y integer,payload blob not null, primary key(x,y)) without rowid"
    )
    db.execute(
        "create table if not exists canopy_sources(tile text primary key) without rowid"
    )
    for path in paths:
        if db.execute(
            "select 1 from canopy_sources where tile=?", (path.stem,)
        ).fetchone():
            continue
        with db:
            merge(db, path)
            db.execute("insert into canopy_sources values(?)", (path.stem,))
    db.close()
