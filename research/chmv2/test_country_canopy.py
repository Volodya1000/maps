import sqlite3
import struct
import subprocess
import tempfile
import unittest
from pathlib import Path

import numpy as np
from country.blocks import decode, encode, run
from country.grid import kernel


class NationalCanopyTests(unittest.TestCase):
    def test_native_pixel_windows_preserve_masks_height_threshold_and_source_edges(
        self,
    ):
        heights = np.array([[0, 1, 2, 5], [3, 0, 4, 0], [2, 3, 1, 2]], dtype="uint8")
        valid = np.array([[1, 1, 1, 1], [1, 0, 1, 1], [0, 1, 1, 1]], dtype="uint8")
        ys = np.array([-1, 0, 2, 3], dtype="int32")
        xs = np.array([-1, 0, 2, 4], dtype="int32")
        sides = np.array([3, 3, 4, 4], dtype="int32")
        output = np.empty((len(ys), len(xs), 2), dtype=np.uint16)
        with tempfile.TemporaryDirectory() as directory:
            lib = Path(directory) / "counts.so"
            subprocess.run(
                [
                    "c++",
                    "-std=c++17",
                    "-shared",
                    "-fPIC",
                    str(Path(__file__).with_name("country") / "counts.cpp"),
                    "-o",
                    str(lib),
                ],
                check=True,
            )
            reader = kernel(lib)
            for mask in [None, valid]:
                reader(
                    heights.ctypes.data,
                    None if mask is None else mask.ctypes.data,
                    *heights.shape,
                    ys.ctypes.data,
                    sides.ctypes.data,
                    len(ys),
                    xs.ctypes.data,
                    len(xs),
                    output.ctypes.data,
                )
                for row, (y, side) in enumerate(zip(ys, sides, strict=True)):
                    for col, x in enumerate(xs):
                        north = y - side // 2
                        west = x - side // 2
                        selected = np.s_[
                            max(0, north) : max(0, north + side),
                            max(0, west) : max(0, west + side),
                        ]
                        measured = (
                            np.ones(heights.shape, dtype=bool)
                            if mask is None
                            else mask != 0
                        )
                        self.assertEqual(
                            output[row, col].tolist(),
                            [
                                np.count_nonzero(((heights >= 2) & measured)[selected]),
                                np.count_nonzero(measured[selected]),
                            ],
                        )

    def test_sources_on_a_block_corner_sum_once_and_keep_north_south_orientation(self):
        source = np.array([[[5, 9], [0, 12]], [[15, 30], [30, 40]]], dtype="uint16")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            database = root / "grid.sqlite"
            paths = []
            for i in [1, 2]:
                path = root / f"{i}.bin"
                payload = encode(i * source)
                path.write_bytes(
                    struct.pack("<iiHHI", 127, 128, 2, 2, len(payload)) + payload
                )
                paths.append(path)
            run(paths, database)
            run(paths, database)
            with sqlite3.connect(database) as db:
                actual = {}
                for x, y, payload in db.execute(
                    "select x,y,payload from canopy_blocks"
                ):
                    values = decode(payload)
                    rows, cols = np.nonzero(values[:, :, 1])
                    actual.update(
                        {
                            (128 * x + c, 128 * y + r): values[r, c].tolist()
                            for r, c in zip(rows, cols, strict=True)
                        }
                    )
            self.assertEqual(
                actual,
                {
                    (127, 128): [15, 27],
                    (128, 128): [0, 36],
                    (127, 127): [45, 90],
                    (128, 127): [90, 120],
                },
            )
