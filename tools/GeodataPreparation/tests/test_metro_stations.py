"""A metro M must never stand for ordinary rail, an entrance, or a planned stop."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from export_metro import export, is_metro_station


class MetroStationTests(unittest.TestCase):
    def test_only_explicit_operating_subway_stations_receive_metro_symbol(self):
        for tags in (
            {"railway": "station", "station": "subway", "name": "Station"},
            {"railway": "station", "subway": "yes", "name:ru": "Станция"},
        ):
            with self.subTest(tags=tags):
                self.assertTrue(is_metro_station(tags))
        for tags in (
            {"railway": "station", "train": "yes", "name": "Train station"},
            {"railway": "halt", "subway": "yes", "name": "Halt"},
            {"railway": "subway_entrance", "subway": "yes", "name": "Entrance"},
            {"public_transport": "stop_position", "subway": "yes", "name": "Stop"},
            {"railway": "station", "station": "light_rail", "name": "Light rail"},
            {"railway": "station", "station": "subway", "name": " "},
        ):
            with self.subTest(tags=tags):
                self.assertFalse(is_metro_station(tags))

    def test_embedded_extract_matches_locked_source_and_has_unique_mapped_nodes(self):
        root = Path(__file__).resolve().parents[3]
        data = json.loads((root / "data/belarus-metro.json").read_text())
        lock = json.loads(
            (root / "tools/GeodataPreparation/belarus.lock.json").read_text()
        )
        self.assertEqual(lock["source"], data["source"])
        stations = data["stations"]
        self.assertEqual(36, len(stations))
        self.assertEqual(
            len(stations), len({station["osm_id"] for station in stations})
        )
        for station in stations:
            with self.subTest(node=station["osm_id"]):
                self.assertTrue(
                    is_metro_station({**station["tags"], "name": station["name"]})
                )
                self.assertTrue(53.8 < station["latitude"] < 54)
                self.assertTrue(27.4 < station["longitude"] < 27.75)

    def test_unverified_source_cannot_replace_station_extract(self):
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "wrong.pbf"
            source.write_bytes(b"unverified")
            output = Path(directory) / "stations.json"
            with self.assertRaises(ValueError):
                export(source, output)
            self.assertFalse(output.exists())

    def test_inactive_station_is_not_shown_as_operating(self):
        for lifecycle in ("disused", "abandoned", "construction"):
            with self.subTest(lifecycle=lifecycle):
                self.assertFalse(
                    is_metro_station(
                        {
                            "railway": "station",
                            "station": "subway",
                            "name": "Future station",
                            lifecycle: "yes",
                        }
                    )
                )


if __name__ == "__main__":
    unittest.main()
