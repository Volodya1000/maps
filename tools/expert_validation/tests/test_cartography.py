"""Synthetic map comparisons use identical viewports and actual feature geometries."""

import sqlite3
import tempfile
import unittest
from collections import Counter
from contextlib import closing
from pathlib import Path

from PIL import Image
from shapely.geometry import LineString, Point, Polygon

from tools.expert_validation.cartography import (
    divergence_zones,
    nearby_features,
    render_map,
)


class CartographyTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.directory = Path(temporary.name)
        self.map_db = self.directory / "synthetic.sqlite"
        features = [
            (1, "Road", "w/13", LineString([(11.999, 45), (12.001, 45)])),
            (
                2,
                "Forest",
                "r/42",
                Polygon([(12, 45.0005), (12.0002, 45.0005), (12, 45.002)]),
            ),
            # Its bbox intersects the search circle, but its geometry is outside.
            (
                3,
                "River",
                "w/51",
                LineString([(11.98, 45), (11.98, 45.02), (12, 45.02)]),
            ),
            (4, "Settlement", "n/99", Point(13, 46)),
        ]
        with closing(sqlite3.connect(self.map_db)) as db, db:
            db.executescript("""
                CREATE TABLE features(id INTEGER PRIMARY KEY,kind TEXT,source_id TEXT,wkb BLOB);
                CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
                """)
            for row_id, kind, source_id, geom in features:
                db.execute(
                    "INSERT INTO features VALUES(?,?,?,?)",
                    (row_id, kind, source_id, geom.wkb),
                )
                w, s, e, n = geom.bounds
                db.execute(
                    "INSERT INTO feature_index VALUES(?,?,?,?,?)", (row_id, w, e, s, n)
                )

    def test_nearby_features_measure_geometry_and_return_source_identity(self):
        actual = nearby_features(self.map_db, (12, 45), radius_metres=100)
        self.assertEqual(
            [(1, "w/13", "Road"), (2, "r/42", "Forest")],
            [(item["featureId"], item["sourceId"], item["kind"]) for item in actual],
        )
        self.assertAlmostEqual(0, actual[0]["distanceMetres"])
        self.assertAlmostEqual(55.6, actual[1]["distanceMetres"], delta=0.2)
        self.assertEqual(actual[:1], nearby_features(self.map_db, (12, 45), 100, 1))

    def test_overview_uses_shared_extent_and_keeps_coincident_routes_visible(self):
        lines = {
            "Эксперт": [(11.998, 45), (12.002, 45)],
            "Вариант": [(11.996, 45), (12.004, 45)],
        }
        panels = {}
        for name, layers in [
            ("expert", {"Эксперт": lines["Эксперт"]}),
            ("automatic", {"Вариант": lines["Вариант"]}),
            ("overlay", lines),
            ("empty", {}),
        ]:
            panels[name] = render_map(
                self.map_db, layers, lines, self.directory / f"{name}.png"
            )

        self.assertEqual(1, len({tuple(panel["bounds"]) for panel in panels.values()}))
        self.assertEqual(1, len({panel["metresPerPixel"] for panel in panels.values()}))
        self.assertLess(panels["expert"]["bounds"][0], 11.996)
        self.assertGreater(panels["expert"]["bounds"][2], 12.004)
        self.assertEqual({"Road": 1, "Forest": 1}, panels["overlay"]["featureCounts"])
        # The middle of the frame contains a long stretch shared by both traces.
        colors = {}
        for name in panels:
            with Image.open(self.directory / f"{name}.png") as im:
                box = (
                    int(im.width * 0.40),
                    80,
                    int(im.width * 0.60),
                    int(im.height * 0.72),
                )
                colors[name] = Counter(im.crop(box).getdata())
        expert_ink = (
            colors["expert"].keys()
            - colors["empty"].keys()
            - colors["automatic"].keys()
        )
        auto_ink = (
            colors["automatic"].keys()
            - colors["empty"].keys()
            - colors["expert"].keys()
        )
        for ink in (expert_ink, auto_ink):
            self.assertGreater(sum(colors["overlay"][rgb] for rgb in ink), 50)

    def test_zoom_uses_local_metres_and_reports_only_intersecting_features(self):
        lines = {"Линия": [(12, 45), (12.06, 45)]}
        center = (12, 45)
        overview = render_map(
            self.map_db, lines, lines, self.directory / "overview.png"
        )
        closeup = render_map(
            self.map_db, lines, lines, self.directory / "detail.png", zoom=(center, 20)
        )
        self.assertLess(closeup["metresPerPixel"], overview["metresPerPixel"])
        west, south, east, north = closeup["bounds"]
        self.assertAlmostEqual((south + north) / 2, center[1])
        self.assertAlmostEqual((west + east) / 2, center[0])
        self.assertAlmostEqual((north - south) * 111132, 40, delta=0.3)
        self.assertEqual({"Road": 1}, closeup["featureCounts"])

    def test_divergence_keeps_separated_excursions_and_the_opposite_witness(self):
        expert = [(12, 45), (12.03, 45)]
        alternative = [
            (12, 45),
            (12.006, 45.003),
            (12.012, 45),
            (12.018, 45),
            (12.024, 44.998),
            (12.03, 45),
        ]
        actual = divergence_zones(
            expert, alternative, threshold_metres=160, separation_metres=600
        )
        self.assertEqual(2, len(actual))
        for item, (tip, foot, gap) in zip(
            actual,
            [
                ((12.006, 45.003), (12.006, 45), 333.4),
                ((12.024, 44.998), (12.024, 45), 222.3),
            ],
            strict=True,
        ):
            self.assertEqual("alternativeToExpert", item["direction"])
            self.assertAlmostEqual(tip[0], item["point"][0])
            self.assertAlmostEqual(tip[1], item["point"][1])
            self.assertAlmostEqual(foot[0], item["nearestPoint"][0])
            self.assertAlmostEqual(foot[1], item["nearestPoint"][1])
            self.assertAlmostEqual(gap, item["gapMetres"], delta=0.4)
        swapped = divergence_zones(alternative, expert, threshold_metres=320)
        self.assertEqual(
            ["expertToAlternative"], [zone["direction"] for zone in swapped]
        )
        self.assertEqual([], divergence_zones(expert, expert))
