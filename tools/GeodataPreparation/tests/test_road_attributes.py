"""The real bounded/country importers must retain the same conservative OSM evidence."""

import hashlib
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
TOOLS = ROOT / "tools/GeodataPreparation"


class RoadAttributePackages(unittest.TestCase):
    def test_both_entrypoints_store_versioned_attributes_without_lane_guesses(self):
        with tempfile.TemporaryDirectory() as temporary:
            folder = Path(temporary)
            source = folder / "source.osm"
            source.write_text(
                """<osm version="0.6">
                <bounds minlon="27" minlat="54" maxlon="27.01" maxlat="54.01"/>
                <node id="1" version="1" lon="27.001" lat="54.001"/>
                <node id="2" version="1" lon="27.009" lat="54.009"/>
                <way id="12" version="1"><nd ref="1"/><nd ref="2"/>
                  <tag k="highway" v="secondary"/><tag k="surface" v="earth"/>
                  <tag k="lanes" v="2"/><tag k="oneway" v="-1"/>
                </way></osm>""",
                encoding="utf-8",
            )
            digest = hashlib.sha256(source.read_bytes()).hexdigest()
            rows = []
            for country in (False, True):
                output = folder / str(country)
                arguments = (
                    ["--pbf", str(source)]
                    if country
                    else [
                        "--osm",
                        str(source),
                        "--bounds",
                        "27",
                        "54",
                        "27.01",
                        "54.01",
                    ]
                )
                subprocess.run(
                    [
                        sys.executable,
                        str(
                            TOOLS / ("prepare_country.py" if country else "prepare.py")
                        ),
                        *arguments,
                        "--expected-sha256",
                        digest,
                        "--output",
                        str(output),
                    ],
                    check=True,
                    capture_output=True,
                    timeout=60,
                )
                manifest = json.loads((output / "manifest.json").read_text())
                self.assertEqual(manifest["schema_version"], 3 if country else 1)
                self.assertEqual(manifest["road_attributes_version"], 1)
                with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                    row = connection.execute(
                        "SELECT source_id,surface,surface_value,direction,lanes_total,"
                        "lanes_forward,lanes_backward,lanes_centre,conflicts,source_tags "
                        "FROM road_attributes"
                    ).fetchone()
                    self.assertEqual(
                        connection.execute("PRAGMA foreign_key_check").fetchall(), []
                    )
                self.assertEqual(
                    row[:8],
                    ("way/12", "Dirt", "earth", "Backward", 2, None, None, None),
                )
                self.assertEqual(json.loads(row[8]), [])
                self.assertEqual(json.loads(row[9])["oneway"], "-1")
                self.assertEqual(json.loads(row[9])["highway"], "secondary")
                rows.append(row)
            self.assertEqual(rows[0], rows[1])

    def test_all_conditional_road_tags_are_retained_and_ineligible(self):
        sys.path.insert(0, str(TOOLS))
        from road_attributes import normalize

        for key in (
            "oneway:conditional",
            "lanes:conditional",
            "lanes:forward:conditional",
            "lanes:backward:conditional",
            "lanes:both_ways:conditional",
            "surface:conditional",
            "highway:conditional",
            "turn:lanes:conditional",
        ):
            with self.subTest(key=key):
                result = normalize(
                    {
                        "highway": "residential",
                        "surface": "asphalt",
                        "oneway": "no",
                        "lanes": "2",
                        "lanes:forward": "1",
                        "lanes:backward": "1",
                        "lanes:both_ways": "0",
                        key: "yes @ (Mo-Fr)",
                    }
                )
                self.assertEqual(result["source_tags"][key], "yes @ (Mo-Fr)")
                self.assertIn(key, result["conflicts"])

    def test_normalization_keeps_ambiguity_centre_lanes_and_other_surfaces(self):
        sys.path.insert(0, str(TOOLS))
        from road_attributes import normalize

        for source, surface in (
            ("ground", "Dirt"),
            ("dirt", "Dirt"),
            ("earth", "Dirt"),
            ("sand", "Sand"),
            ("asphalt", "Asphalt"),
            ("gravel", "Other"),
            ("unpaved", "Other"),
            ("", "Unknown"),
            ("unknown", "Unknown"),
            ("sand;asphalt", "Conflict"),
        ):
            with self.subTest(surface=source):
                self.assertEqual(normalize({"surface": source})["surface"], surface)
        total = normalize({"lanes": "2"})
        self.assertIsNone(total["lanes_forward"])
        self.assertIsNone(total["lanes_backward"])
        self.assertEqual(total["direction"], "Unknown")
        central = normalize(
            {
                "lanes": "3",
                "lanes:forward": "1",
                "lanes:backward": "1",
                "lanes:both_ways": "1",
                "oneway": "no",
            }
        )
        self.assertEqual(central["lanes_centre"], 1)
        self.assertEqual(central["conflicts"], [])
        for tags in (
            {"lanes": "1", "lanes:forward": "2"},
            {"lanes": "2", "lanes:forward": "2", "lanes:both_ways": "1"},
            {"oneway": "yes", "lanes:both_ways": "1"},
            {"lanes": "2", "lanes:forward": "2", "lanes:backward": "1"},
            {"lanes": "2;3"},
            {"lanes": "0"},
            {"lanes:forward": "1.5"},
            {"oneway": "yes", "lanes:backward": "1"},
            {"oneway": "-1", "lanes:forward": "1"},
            {"oneway": "maybe"},
        ):
            with self.subTest(tags=tags):
                self.assertTrue(normalize(tags)["conflicts"])
        self.assertEqual(normalize({"oneway": "reversible"})["direction"], "Reversible")


if __name__ == "__main__":
    unittest.main()
