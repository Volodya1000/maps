"""Verify bridge approach evidence in packages emitted by the country converter."""

import hashlib
import json
import math
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

from shapely import from_wkb
from shapely.geometry import Point

CONVERTER = Path(__file__).resolve().parents[1] / "prepare_country.py"


def way(way_id, node_ids, **tags):
    refs = "".join(f'<nd ref="{value}"/>' for value in node_ids)
    attributes = "".join(f'<tag k="{key}" v="{value}"/>' for key, value in tags.items())
    return f'<way id="{way_id}" version="1">{refs}{attributes}</way>'


def fixture(
    *, west_node=4, west_longitude=26.99984, width=None, extra_way="", bridge_tags=None
):
    nodes = {
        1: (27, 53.9995),
        2: (27, 54.0005),
        3: (west_longitude, 54),
        4: (26.99994, 54),
        5: (27.00006, 54),
        6: (27.00016, 54),
        7: (26.99994, 54),
        8: (26.99992, 53.9995),
        9: (26.99992, 54.0005),
        10: (26.99985, 54.00002),
        11: (26.99990, 53.99995),
        12: (26.999925, 53.99995),
        13: (26.999925, 54.00005),
        14: (26.99990, 54.00005),
    }
    return "".join(
        [
            '<osm version="0.6"><bounds minlon="26" minlat="53" maxlon="28" maxlat="55"/>',
            *(
                f'<node id="{node}" version="1" lon="{lon}" lat="{lat}"/>'
                for node, (lon, lat) in nodes.items()
            ),
            way(1, [1, 2], waterway="stream", **({"width": width} if width else {})),
            way(2, [3, west_node], highway="path"),
            way(
                3,
                [4, 5],
                **(
                    {"highway": "path", "bridge": "yes", "layer": "1"}
                    | (bridge_tags or {})
                ),
            ),
            way(4, [5, 6], highway="path"),
            extra_way,
            "</osm>",
        ]
    )


def run_converter(source, output, *extra):
    subprocess.run(
        [
            sys.executable,
            str(CONVERTER),
            "--pbf",
            str(source),
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--output",
            str(output),
            *extra,
        ],
        capture_output=True,
        check=True,
        timeout=60,
    )


def recovered_geometry(connection):
    if not connection.execute(
        "SELECT 1 FROM sqlite_master WHERE name='bridge_approaches'"
    ).fetchone():
        return None
    row = connection.execute(
        "SELECT a.wkb FROM bridge_approaches a JOIN features f ON f.id=a.candidate_id "
        "WHERE f.kind='BridgeCandidate' AND f.source_id='way/3' AND f.approval_id IS NULL"
    ).fetchone()
    return from_wkb(row[0]) if row else None


class BridgeApproachTests(unittest.TestCase):
    def test_conflicting_deck_tags_leave_the_mapped_bridge_without_recovery(self):
        cases = [
            {"ford": "yes"},
            {"highway": "ford"},
            {"tunnel": "yes"},
            {"location": "underground"},
            {"layer": "-1"},
            {"access": "private"},
        ]
        for tags in cases:
            with self.subTest(tags=tags), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                source = root / "bridge.osm"
                source.write_text(fixture(bridge_tags=tags), encoding="utf-8")
                output = root / "country"
                run_converter(source, output)
                with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                    self.assertIsNone(recovered_geometry(connection))
                    self.assertEqual(
                        [("BridgeCandidate", None)],
                        connection.execute(
                            "SELECT kind,approval_id FROM features WHERE source_id='way/3'"
                        ).fetchall(),
                    )

    def test_channel_bend_touching_the_deck_is_not_a_crossing(self):
        scale_x = 111195 * math.cos(math.radians(54))
        local = [(-0.1, -40), (0, 0), (50, -5), (-30, 0), (-4, 0), (55, 0), (80, 0)]
        nodes = "".join(
            f'<node id="{i}" version="1" lon="{27 + x / scale_x:.7f}" lat="{54 + y / 111195:.7f}"/>'
            for i, (x, y) in enumerate(local, start=1)
        )
        osm = (
            '<osm version="0.6"><bounds minlon="26" minlat="53" maxlon="28" maxlat="55"/>'
            + nodes
            + way(1, [1, 2, 3], waterway="stream")
            + way(2, [4, 5], highway="path")
            + way(3, [5, 6], highway="path", bridge="yes", layer="1")
            + way(4, [6, 7], highway="path")
            + "</osm>"
        )
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "tangent.osm"
            source.write_text(osm, encoding="utf-8")
            output = root / "country"
            run_converter(source, output)
            with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                self.assertIsNone(recovered_geometry(connection))

    def test_shared_approaches_reach_dry_banks_and_preserve_mapped_bridge(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "bridge.osm"
            source.write_text(fixture(), encoding="utf-8")
            output = root / "country"
            run_converter(source, output)
            with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                recovery = recovered_geometry(connection)
                self.assertIsNotNone(recovery)
                water = from_wkb(
                    connection.execute(
                        "SELECT wkb FROM features WHERE kind='River'"
                    ).fetchone()[0]
                )
                deck = from_wkb(
                    connection.execute(
                        "SELECT wkb FROM features WHERE kind='BridgeCandidate'"
                    ).fetchone()[0]
                )
                self.assertTrue(water.covers(deck))
                self.assertTrue(recovery.covers(deck))
                self.assertFalse(water.intersects(Point(recovery.coords[0])))
                self.assertFalse(water.intersects(Point(recovery.coords[-1])))
                self.assertEqual([(26.99994, 54), (27.00006, 54)], list(deck.coords))
                self.assertEqual(
                    [deck],
                    [
                        from_wkb(raw)
                        for (raw,) in connection.execute(
                            "SELECT wkb FROM display_features WHERE kind='BridgeCandidate'"
                        )
                    ],
                )

    def test_requires_shared_node_and_rejects_explicit_water_width_or_blocked_approach(
        self,
    ):
        cases = {
            "same coordinates without shared node": fixture(west_node=7),
            "explicit width": fixture(width="12"),
            "approach stops in water": fixture(west_longitude=26.99992),
            "road crossing on the extended segment": fixture(
                extra_way=way(5, [8, 9], highway="primary")
            ),
            "ambiguous west bank": fixture(extra_way=way(5, [4, 10], highway="path")),
            "mapped water polygon on approach": fixture(
                extra_way=way(5, [11, 12, 13, 14, 11], natural="water", water="river")
            ),
        }
        for reason, osm in cases.items():
            with (
                self.subTest(reason=reason),
                tempfile.TemporaryDirectory() as temporary,
            ):
                root = Path(temporary)
                source = root / "bridge.osm"
                source.write_text(osm, encoding="utf-8")
                output = root / "country"
                run_converter(source, output)
                with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                    self.assertIsNone(recovered_geometry(connection))

    def test_verified_cached_package_is_recovered_in_a_new_directory(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "bridge.osm"
            source.write_text(fixture(), encoding="utf-8")
            original = root / "normal"
            run_converter(source, original)
            database = original / "geodata.sqlite"
            with closing(sqlite3.connect(database)) as connection, connection:
                expected = recovered_geometry(connection)
                candidate_id, raw = connection.execute(
                    "SELECT id,wkb FROM features WHERE kind='BridgeCandidate'"
                ).fetchone()
                west, south, east, north = from_wkb(raw).bounds
                connection.execute(
                    "UPDATE feature_index SET minx=?,maxx=?,miny=?,maxy=? WHERE id=?",
                    (west, east, south, north, candidate_id),
                )
                connection.execute("DROP TABLE bridge_approaches")
            original_bytes = database.read_bytes()
            manifest_path = original / "manifest.json"
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
            manifest["database_sha256"] = hashlib.sha256(original_bytes).hexdigest()
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")

            recovered = root / "recovered"
            run_converter(
                source,
                recovered,
                "--reuse-package-for-bridge-approaches",
                str(original),
            )

            output_db = recovered / "geodata.sqlite"
            output_manifest = json.loads(
                (recovered / "manifest.json").read_text(encoding="utf-8")
            )
            self.assertEqual(original_bytes, database.read_bytes())
            self.assertEqual(
                output_manifest["database_sha256"],
                hashlib.sha256(output_db.read_bytes()).hexdigest(),
            )
            with closing(sqlite3.connect(output_db)) as connection:
                self.assertEqual(expected, recovered_geometry(connection))
