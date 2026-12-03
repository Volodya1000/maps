"""Synthetic forest polygons through both real package entry points."""

import hashlib
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from contextlib import closing
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]


def write_forests(path):
    osm = ET.Element("osm", version="0.6", generator="synthetic-forest-test")
    ET.SubElement(osm, "bounds", minlon="0", minlat="0", maxlon="0.01", maxlat="0.01")
    node_id = 0

    def ring(ident, x, tags=None, y=0.001, size=0.0005):
        nonlocal node_id
        nodes = []
        for dx, dy in ((0, 0), (size, 0), (size, size), (0, size)):
            node_id += 1
            nodes.append(node_id)
            ET.SubElement(
                osm,
                "node",
                id=str(node_id),
                version="1",
                lon=str(x + dx),
                lat=str(y + dy),
            )
        way = ET.SubElement(osm, "way", id=str(ident), version="1")
        for ref in [*nodes, nodes[0]]:
            ET.SubElement(way, "nd", ref=str(ref))
        for key, value in (tags or {}).items():
            ET.SubElement(way, "tag", k=key, v=value)

    for ident, leaf in enumerate(
        ("broadleaved", "needleleaved", "mixed", "deciduous", None), 1
    ):
        tags = {"natural": "wood"}
        if leaf is not None:
            tags["leaf_type"] = leaf
        ring(ident, ident * 0.001, tags)
    ring(6, 0.006)
    ring(7, 0.007)
    ring(8, 0.0061, y=0.0011, size=0.0001)
    relation = ET.SubElement(osm, "relation", id="10", version="1")
    for ident in (6, 7):
        ET.SubElement(relation, "member", type="way", ref=str(ident), role="outer")
    ET.SubElement(relation, "member", type="way", ref="8", role="inner")
    for key, value in {
        "type": "multipolygon",
        "landuse": "forest",
        "leaf_type": "mixed",
    }.items():
        ET.SubElement(relation, "tag", k=key, v=value)
    ET.ElementTree(osm).write(path, encoding="utf-8", xml_declaration=True)


class ForestAttributePackages(unittest.TestCase):
    def test_finalize_only_preserves_known_capability_and_legacy_unknown(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            source = folder / "synthetic.osm"
            write_forests(source)
            output = folder / "package"
            args = [
                sys.executable,
                str(ROOT / "tools/GeodataPreparation/prepare_country.py"),
                "--pbf",
                str(source),
                "--expected-sha256",
                hashlib.sha256(source.read_bytes()).hexdigest(),
                "--output",
                str(output),
            ]
            subprocess.run(args, check=True, capture_output=True)
            subprocess.run([*args, "--finalize-only"], check=True, capture_output=True)
            self.assertEqual(
                1,
                json.loads((output / "manifest.json").read_text()).get(
                    "forest_attributes_version"
                ),
            )
            with (
                closing(sqlite3.connect(output / "geodata.sqlite")) as connection,
                connection,
            ):
                connection.execute("DROP TABLE forest_attributes")
            subprocess.run([*args, "--finalize-only"], check=True, capture_output=True)
            self.assertNotIn(
                "forest_attributes_version",
                json.loads((output / "manifest.json").read_text()),
            )

    def test_both_importers_preserve_only_recognized_polygon_and_multipolygon_types(
        self,
    ):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            source = folder / "synthetic.osm"
            write_forests(source)
            digest = hashlib.sha256(source.read_bytes()).hexdigest()
            for importer in ("prepare.py", "prepare_country.py"):
                with self.subTest(importer=importer):
                    output = folder / importer
                    args = (
                        ["--osm", str(source), "--bounds", "0", "0", "0.01", "0.01"]
                        if importer == "prepare.py"
                        else ["--pbf", str(source)]
                    )
                    subprocess.run(
                        [
                            sys.executable,
                            str(ROOT / "tools/GeodataPreparation" / importer),
                            *args,
                            "--expected-sha256",
                            digest,
                            "--output",
                            str(output),
                        ],
                        check=True,
                        capture_output=True,
                    )
                    manifest = json.loads((output / "manifest.json").read_text())
                    self.assertEqual(1, manifest.get("forest_attributes_version"))
                    with (
                        closing(
                            sqlite3.connect(output / "geodata.sqlite")
                        ) as connection,
                        connection,
                    ):
                        self.assertEqual(
                            6,
                            connection.execute(
                                "SELECT count(*) FROM features WHERE kind='Forest'"
                            ).fetchone()[0],
                        )
                        rows = connection.execute(
                            "SELECT f.source_id,a.leaf_type FROM features f JOIN forest_attributes a ON a.feature_id=f.id ORDER BY f.source_id"
                        ).fetchall()
                        self.assertEqual(
                            [
                                ("relation/10", 3),
                                ("way/1", 1),
                                ("way/2", 2),
                                ("way/3", 3),
                            ],
                            rows,
                        )
                        from shapely import from_wkb
                        from shapely.geometry import Point

                        geometry = from_wkb(
                            connection.execute(
                                "SELECT wkb FROM features WHERE source_id='relation/10'"
                            ).fetchone()[0]
                        )
                        self.assertEqual("MultiPolygon", geometry.geom_type)
                        self.assertEqual(
                            1, sum(len(part.interiors) for part in geometry.geoms)
                        )
                        self.assertFalse(geometry.covers(Point(0.00615, 0.00115)))
