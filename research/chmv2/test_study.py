"""Synthetic edge contracts only; experiments must use real CHMv2. No downloads."""

import json
import socket
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

import numpy as np
import rasterio
from affine import Affine
from analysis import Config, analyze, classify, gaps, load_local, local_metrics
from forest_polygons import split_forests
from shapely import from_wkb, union_all
from shapely.geometry import Polygon, box
from storage import (
    pack,
    read_any,
    read_packed,
    read_tile,
    unpack,
    write_packed,
    write_tiles,
    write_vector,
)


class StudyTests(unittest.TestCase):
    def test_map_softens_shared_steps_and_preserves_osm_shore_and_hole(self):
        forest = Polygon(
            [(0, 0), (8, 0), (8, 7), (2, 8), (0, 7)], [box(1, 4, 2, 5).exterior.coords]
        )
        grid = np.tri(8, dtype=np.uint8) * 2
        with closing(sqlite3.connect(":memory:")) as db:
            db.executescript("""
                CREATE TABLE features(id INTEGER PRIMARY KEY,kind,wkb,name,approval_id,source_id);
                CREATE TABLE forest_attributes(feature_id,leaf_type);
                CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
            """)
            db.execute(
                "INSERT INTO features VALUES(1,'Forest',?,'',NULL,'osm')", (forest.wkb,)
            )
            split_forests(db, grid, Affine.identity())
            base, outline = db.execute(
                "SELECT wkb,outline_wkb FROM forest_display WHERE kind='Forest'"
            ).fetchone()
            raw = union_all(
                [
                    from_wkb(r[0])
                    for r in db.execute(
                        "SELECT wkb FROM features WHERE kind='DenseForest'"
                    )
                ]
            )
            display = from_wkb(
                db.execute(
                    "SELECT wkb FROM forest_display WHERE kind='DenseForest'"
                ).fetchone()[0]
            )
        self.assertTrue(from_wkb(base).equals(forest))
        self.assertTrue(from_wkb(outline).equals(forest.boundary))
        self.assertTrue(forest.covers(display))
        cells = union_all(
            [box(x, y, x + 1, y + 1) for y, x in zip(*np.nonzero(grid), strict=True)]
        )
        self.assertTrue(raw.equals(forest.intersection(cells)))
        self.assertFalse(display.equals(raw))
        self.assertLess(display.length, raw.length)

    def test_thresholds_and_unknown_are_distinct(self):
        actual = classify(
            np.array([[0, 0.299, 0.3, 0.699, 0.7, 1, np.nan]]),
            np.ones((1, 7)),
            Config(),
        )
        np.testing.assert_array_equal(actual, [[0, 0, 1, 1, 2, 2, 3]])
        self.assertEqual(
            int(classify(np.array([[0.9]]), np.array([[0.79]]), Config())[0, 0]), 3
        )

    def test_config_rejects_inconsistent_or_nonfinite_parameters(self):
        for kwargs in (
            {"height_m": 0},
            {"height_m": float("nan")},
            {"medium_fraction": 0.8},
            {"minimum_valid": 0},
        ):
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                Config(**kwargs)

    def test_valid_zero_is_open_missing_is_unknown(self):
        height = np.zeros((100, 100), dtype=np.float32)
        valid = np.ones(height.shape, dtype=bool)
        valid[:50] = False
        f, _, _, c, _ = local_metrics(height, valid, (1, 1), 5, Config())
        self.assertEqual(c[10, 10], 3)
        self.assertEqual(c[70, 70], 0)
        self.assertEqual(f[70, 70], 0)
        valid[70, 70] = False
        _, _, _, center_missing, _ = local_metrics(height, valid, (1, 1), 5, Config())
        self.assertEqual(center_missing[70, 70], 3)
        valid[70, 70] = True
        result = analyze(height, valid, (1, 1), Config())
        self.assertEqual(result["valid_zero_fraction"], 1)
        self.assertEqual(result["valid_fraction"], 0.5)

    def test_twenty_meter_window_keeps_native_grid(self):
        height = np.full((100, 100), 10, dtype=np.float32)
        valid = np.ones_like(height, dtype=bool)
        _, _, _, c, size = local_metrics(height, valid, (0.5, 0.5), 20, Config())
        self.assertEqual(size, (40, 40))
        self.assertEqual(c.shape, height.shape)
        self.assertEqual(c[50, 50], 2)

    def test_enclosed_gap_and_censored_exterior(self):
        height = np.full((30, 30), 10, dtype=np.float32)
        height[10:14, 10:14] = 0
        height[:2] = 0
        r = gaps(height, np.ones_like(height, dtype=bool), (1, 1), Config())
        self.assertEqual(r["enclosed_components"], 1)
        self.assertEqual(r["censored_components"], 1)
        self.assertEqual(r["area_m2"]["mean"], 16)

    def test_all_missing_has_no_fabricated_statistics(self):
        r = analyze(
            np.zeros((10, 10)), np.zeros((10, 10), dtype=bool), (1, 1), Config()
        )
        self.assertIsNone(r["height_m"]["mean"])
        self.assertIsNone(r["valid_zero_fraction"])
        self.assertEqual(r["windows"]["20"]["class_fractions"], [0, 0, 0, 1])

    def test_bitpacking_non_multiple_byte_and_every_symbol(self):
        values = (np.arange(35).reshape(5, 7) % 4).astype(np.uint8)
        self.assertEqual(len(pack(values)), 9)
        np.testing.assert_array_equal(unpack(pack(values), values.shape), values)
        with self.assertRaises(ValueError):
            unpack(b"", values.shape)
        with self.assertRaises(ValueError):
            pack(np.array([[4]], dtype=np.uint8))
        for value in (0.5, float("nan"), float("inf")):
            with self.subTest(value=value), self.assertRaises(ValueError):
                pack(np.array([[value]]))
        binary = values % 2
        np.testing.assert_array_equal(unpack(pack(binary, 1), binary.shape, 1), binary)

    def test_all_local_formats_roundtrip_with_network_disabled(self):
        values = np.zeros((280, 270), dtype=np.uint8)
        values[260:, 257:] = np.arange(13) % 4
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_packed(root / "raw.bin", values)
            write_packed(root / "z.bin", values, True)
            write_tiles(root / "tiles.sqlite", values)
            write_tiles(root / "sparse.sqlite", values, sparse=True)
            write_vector(root / "vector.gz", values)
            with patch.object(
                socket, "socket", side_effect=AssertionError("network disabled")
            ):
                for path in root.iterdir():
                    with self.subTest(path=path.name):
                        np.testing.assert_array_equal(read_any(path), values)
            (root / "bad.bin").write_bytes(b"bad")
            with self.assertRaises(ValueError):
                read_packed(root / "bad.bin")

    def test_resampled_height_preserves_nodata_instead_of_fabricating_zero(self):
        from experiment import project_grid

        profile = {
            "height": 3,
            "width": 3,
            "crs": "EPSG:32635",
            "transform": Affine(1, 0, 500000, 0, -1, 5900000),
        }
        height = np.array([[0, 2, 10], [0, 255, 10], [3, 5, 7]], dtype=np.uint8)
        np.testing.assert_array_equal(
            project_grid(height, profile, profile, nodata=255), height
        )

    def test_storage_fidelity_detects_lost_small_crown_and_boundary(self):
        from experiment import fidelity

        native = np.zeros((30, 30), dtype=bool)
        native[10:13, 10:13] = True
        valid = np.ones_like(native)
        exact = fidelity(native, native.copy(), valid, (1, 1))
        self.assertEqual(exact["canopy_iou"], 1)
        self.assertEqual(exact["edge_f1_native_pixel_tolerance"], 1)
        lost = fidelity(native, np.zeros_like(native), valid, (1, 1))
        self.assertEqual(lost["canopy_iou"], 0)
        self.assertEqual(lost["edge_f1_native_pixel_tolerance"], 0)
        self.assertEqual(lost["small_component_any_pixel_recall"], 0)

    def test_bounded_offline_tile_read_preserves_unknown_and_sparse_default(self):
        values = np.zeros((280, 270), dtype=np.uint8)
        values[256:, 256:] = 3
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "sparse.sqlite"
            write_tiles(path, values, sparse=True)
            with patch.object(
                socket, "socket", side_effect=AssertionError("network disabled")
            ):
                np.testing.assert_array_equal(
                    read_tile(path, 256, 256), values[256:, 256:]
                )
                np.testing.assert_array_equal(read_tile(path, 0, 0), values[:256, :256])
            with self.assertRaises(ValueError):
                read_tile(path, 1, 0)
            with self.assertRaises(ValueError):
                read_tile(path, 512, 0)

    def test_missing_dense_tile_is_rejected_sparse_unknown_is_preserved(self):
        import sqlite3

        values = np.full((300, 300), 3, dtype=np.uint8)
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "tiles.sqlite"
            write_tiles(path, values)
            with sqlite3.connect(path) as db:
                db.execute("DELETE FROM tiles WHERE y=256 AND x=256")
            with self.assertRaises(ValueError):
                read_any(path)
            sparse = Path(tmp) / "sparse.sqlite"
            write_tiles(sparse, values, sparse=True)
            np.testing.assert_array_equal(read_any(sparse), values)

    def test_cli_on_local_tiff_and_source_mask(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            path = root / "input.tif"
            h = np.zeros((80, 80), dtype=np.uint8)
            h[:10] = 255
            h[30:50, 30:50] = 12
            with rasterio.open(
                path,
                "w",
                driver="GTiff",
                width=80,
                height=80,
                count=1,
                dtype="uint8",
                crs="EPSG:32635",
                transform=Affine(1, 0, 500000, 0, -1, 5900000),
                nodata=255,
            ) as dst:
                dst.write(h, 1)
            _, valid, _, spacing, _ = load_local(path)
            self.assertEqual(valid.sum(), 5600)
            self.assertAlmostEqual(spacing[0], 1, places=2)
            subprocess.run(
                [
                    sys.executable,
                    str(Path(__file__).with_name("analysis.py")),
                    str(path),
                    str(root / "stats.json"),
                ],
                check=True,
            )
            result = json.loads((root / "stats.json").read_text())
            self.assertEqual(result["pixels"], 6400)
            self.assertEqual(result["height_m"]["n"], 5600)
            self.assertIn("CC BY 4.0", result["attribution"])
            with self.assertRaises(FileNotFoundError):
                load_local("https://example.invalid/data.tif")

    def test_acquisition_union_does_not_double_count_or_invent_missing_dates(self):
        from inspect_sources import acquisition_summary
        from shapely.geometry import box, mapping

        def feature(bounds, value):
            return {
                "geometry": mapping(box(*bounds)),
                "properties": {"acq_date": value},
            }

        features = [
            feature((0, 0, 5, 10), "2016-09-10"),
            feature((0, 0, 5, 10), "2019-09-26"),
            feature((5, 0, 10, 10), "20190926"),
        ]
        result = acquisition_summary(features, box(0, 0, 10, 10), lambda x, y: (x, y))
        self.assertEqual(result["dated_area_fraction"], 0.5)
        self.assertEqual(result["undated_area_fraction"], 0.5)
        self.assertEqual(result["dates"], ["2016-09-10", "2019-09-26"])
        self.assertEqual(result["unknown_date_intersections"], 1)

    def test_local_catalog_finds_only_matching_grid_and_preserves_georeference(self):
        from catalog import build, lookup
        from pyproj import Transformer

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            prepared, results = root / "prepared", root / "results"
            prepared.mkdir()
            results.mkdir()
            (prepared / "provenance.json").write_text(
                json.dumps({"samples": [{"name": "fixture"}]})
            )
            for step in (1, 2, 5, 10, 20):
                directory = results / f"fixture_{step}m"
                directory.mkdir()
                with rasterio.open(
                    directory / "height_raw.tif",
                    "w",
                    driver="GTiff",
                    count=1,
                    width=10,
                    height=10,
                    dtype="uint8",
                    crs="EPSG:32635",
                    transform=Affine(step, 0, 500000, 0, -step, 5900000),
                ) as dst:
                    dst.write(np.zeros((10, 10), dtype=np.uint8), 1)
            path = build(prepared, results)
            lon, lat = Transformer.from_crs(32635, 4326, always_xy=True).transform(
                500005, 5899995
            )
            with patch.object(
                socket, "socket", side_effect=AssertionError("network disabled")
            ):
                found = lookup(path, lon, lat, 5)
                self.assertEqual(len(found), 1)
                self.assertEqual(found[0][0], "fixture_5m")
                self.assertEqual(found[0][1], "EPSG:32635")
                self.assertEqual(json.loads(found[0][2])[0], 5)
                self.assertEqual(lookup(path, 0, 0, 5), [])

    @unittest.skipUnless(Path("/proc/self/status").is_file(), "Linux RSS contract")
    def test_benchmark_rss_excludes_parent_memory_high_water_mark(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "small.bin"
            write_packed(path, np.zeros((10, 10), dtype=np.uint8))
            script = """
import subprocess, sys
reservation = bytearray(256 * 2**20)
print(subprocess.check_output([sys.executable, sys.argv[1], sys.argv[2]], text=True))
"""
            result = subprocess.check_output(
                [
                    sys.executable,
                    "-c",
                    script,
                    str(Path(__file__).with_name("benchmark.py")),
                    str(path),
                ],
                text=True,
            )
            measured = json.loads(result)
            self.assertEqual(measured["pixels"], 100)
            self.assertLess(measured["peak_rss_bytes"], 256 * 2**20)


if __name__ == "__main__":
    unittest.main()
