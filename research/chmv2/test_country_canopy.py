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

    def test_both_previews_preserve_osm_and_sample_across_block_edges(self):
        import io

        from country.previews import prepare_previews
        from PIL import Image

        forest = (188, 214, 176)
        lake = (151, 196, 218)
        # (Crown count, valid count, expected RGB) for each source column.
        samples = [
            (0, 800, (228, 241, 189)),
            (80, 800, (208, 233, 165)),
            (160, 800, (185, 223, 144)),
            (240, 800, (160, 210, 127)),
            (320, 800, (133, 197, 113)),
            (400, 800, (104, 182, 103)),
            (479, 800, (104, 182, 103)),
            (480, 800, (75, 165, 97)),
            (559, 800, (75, 165, 97)),
            (560, 800, (49, 137, 90)),
            (639, 800, (49, 137, 90)),
            (640, 800, (27, 107, 75)),
            (719, 800, (27, 107, 75)),
            (720, 800, (11, 75, 57)),
            (800, 800, (11, 75, 57)),
            (500, 500, forest),  # insufficient support even with 100% cover
            (0, 0, forest),
            (800, 800, lake),
        ]
        width = len(samples)
        original = Image.new("RGB", (width, 2), forest)
        original.putpixel((width - 1, 0), lake)
        buffer = io.BytesIO()
        original.save(buffer, format="PNG")
        png = buffer.getvalue()
        # Both the east/west and the north/south neighbours have separate payloads.
        x, y = 2110 * 128, 8438 * 128
        bounds = (
            (x - 2) / 10000,
            (y - 1) / 20000,
            (x + width - 2) / 10000,
            (y + 1) / 20000,
        )
        with sqlite3.connect(":memory:") as db:
            db.executescript("""
                CREATE TABLE canopy_blocks(x INTEGER,y INTEGER,payload BLOB,PRIMARY KEY(x,y));
                CREATE TABLE map_overview(png BLOB);
                CREATE TABLE regional_previews(west REAL,south REAL,east REAL,north REAL,png BLOB);
                """)
            db.execute("INSERT INTO map_overview VALUES(?)", (png,))
            db.execute(
                "INSERT INTO regional_previews VALUES(?,?,?,?,?)", (*bounds, png)
            )
            counts = [(crowns, valid) for crowns, valid, _ in samples]
            for col, values in [(-1, counts[:2]), (0, counts[2:])]:
                data = np.zeros((128, 128, 2), dtype=np.uint16)
                cells = data[0, -2:] if col < 0 else data[0, : len(values)]
                cells[:] = values
                db.execute(
                    "INSERT INTO canopy_blocks VALUES(?,?,?)",
                    (x // 128 + col, y // 128, encode(data)),
                )
            prepare_previews(db, bounds)
            for table in ("map_overview", "regional_previews"):
                base, measured = db.execute(
                    f"SELECT png,canopy_png FROM {table}"
                ).fetchone()
                self.assertEqual(base, png)
                with Image.open(io.BytesIO(measured)) as result:
                    self.assertEqual(
                        [result.getpixel((i, 0)) for i in range(width)],
                        [rgb for _, _, rgb in samples],
                    )
                    self.assertEqual(
                        [result.getpixel((i, 1)) for i in range(width)],
                        [forest] * width,
                    )
