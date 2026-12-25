"""Real Python producers, the shipped C# SQLite reader and Android unpacker."""

import hashlib
import json
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from contextlib import closing
from pathlib import Path
from typing import get_args

import numpy as np
from affine import Affine
from shapely import from_wkb
from shapely.geometry import box, mapping

from research.chmv2.forest_polygons import split_forests
from tools.GeodataPreparation.terrain_kinds import TerrainKind
from tools.GeodataPreparation.tests.test_forest_attributes import write_forests
from tools.split_android_map import split_package

ROOT = Path(__file__).resolve().parents[3]
VERIFY_PROJECT = ROOT / "tools/CableRoutePlanner.Verify"
VERIFY = VERIFY_PROJECT / "bin/Release/net8.0/CableRoutePlanner.Verify.dll"


def run(*args):
    result = subprocess.run(args, cwd=ROOT, capture_output=True, timeout=120)
    if result.returncode:
        raise AssertionError(
            f"Command failed: {args!r}\n{result.stdout}\n{result.stderr}"
        )
    return result


def write_osm(path):
    osm = ET.Element("osm", version="0.6", generator="cross-language-contract-test")
    ET.SubElement(
        osm, "bounds", minlon="27", minlat="54", maxlon="27.01", maxlat="54.01"
    )
    next_node = 1
    next_way = 1

    def node(x, y, tags=None):
        nonlocal next_node
        ident = next_node
        next_node += 1
        item = ET.SubElement(
            osm,
            "node",
            id=str(ident),
            lon=str(27 + x / 100000),
            lat=str(54 + y / 100000),
            version="1",
        )
        for key, value in (tags or {}).items():
            ET.SubElement(item, "tag", k=key, v=value)
        return ident

    def way(points, tags):
        nonlocal next_way
        item = ET.SubElement(osm, "way", id=str(next_way), version="1")
        next_way += 1
        for ident in points:
            ET.SubElement(item, "nd", ref=str(ident))
        for key, value in tags.items():
            ET.SubElement(item, "tag", k=key, v=value)

    def line(points, tags):
        way([node(*point) for point in points], tags)

    line(
        [(100, 10), (100, 900)],
        {
            "highway": "primary",
            "surface": "sand",
            "lanes": "3",
            "lanes:forward": "1",
            "lanes:backward": "1",
            "lanes:both_ways": "1",
            "oneway": "no",
        },
    )
    line([(50, 100), (150, 100)], {"highway": "primary", "bridge": "yes"})
    line(
        [(50, 200), (150, 200)],
        {"man_made": "pipeline", "substance": "gas", "location": "overhead"},
    )
    entrances = [node(50, 300), node(150, 300)]
    way(entrances, {"highway": "footway", "tunnel": "yes", "layer": "-1"})
    way([node(30, 300), entrances[0]], {"highway": "footway"})
    way([entrances[1], node(170, 300)], {"highway": "footway"})
    for offset, extra in enumerate(({}, {"bridge": "yes"}, {"tunnel": "yes"})):
        line(
            [(400, 100 + offset * 50), (500, 100 + offset * 50)],
            {"railway": "rail", **extra},
        )
    line([(400, 300), (500, 300)], {"man_made": "cutline"})
    line([(400, 350), (500, 350)], {"waterway": "stream"})
    for offset, tags in enumerate(
        (
            {"natural": "wetland"},
            {"natural": "water"},
            {"natural": "wood", "leaf_type": "mixed"},
            {"landuse": "farmland"},
            {"building": "yes"},
        )
    ):
        x = 300 + offset * 100
        points = [node(x, 500), node(x + 20, 500), node(x + 20, 520), node(x, 520)]
        way([*points, points[0]], tags)
    node(700, 700, {"place": "town", "name": "Contract town"})
    node(750, 730, {"place": "village", "name:ru": "Ёлки", "name:be": "Елкі"})
    line(
        [(770, 730), (800, 730)],
        {
            "highway": "pedestrian",
            "name:ru": "Лесная улица",
            "name:be": "Лясная вуліца",
            "addr:village": "Ёлки",
        },
    )
    node(
        785,
        730,
        {
            "addr:street": "Лесная улица",
            "addr:village": "Ёлки",
            "addr:housenumber": "12А корп. 2",
        },
    )
    for index in range(105):
        x = 20 + 4 * index
        line(
            [(x, 820), (x + 1, 820)],
            {
                "highway": "pedestrian",
                "name": f"Тестовая {index}",
                "addr:village": "Позняя",
            },
        )
    late = [node(700, 820), node(710, 820), node(710, 830), node(700, 830)]
    way(
        [*late, late[0]],
        {"place": "village", "name": "Позняя", "landuse": "residential"},
    )
    for index, number in enumerate([*range(1001, 1106), 8]):
        node(
            20 + 4 * index,
            890,
            {
                "addr:city": "Минск",
                "addr:street": "8 Марта",
                "addr:housenumber": str(number),
            },
        )
    ET.ElementTree(osm).write(path, encoding="utf-8", xml_declaration=True)


class CrossLanguageContracts(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not shutil.which("dotnet"):
            raise RuntimeError("dotnet is required for Python/C# contract tests")
        run(
            "dotnet",
            "build",
            str(VERIFY_PROJECT),
            "-c",
            "Release",
            "-p:RestoreLockedMode=true",
        )

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.folder = Path(self.directory.name)
        self.osm = self.folder / "source.osm"
        write_osm(self.osm)
        self.package = self.folder / "v3"
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare_country.py"),
            "--pbf",
            str(self.osm),
            "--expected-sha256",
            hashlib.sha256(self.osm.read_bytes()).hexdigest(),
            "--output",
            str(self.package),
            "--compress",
        )

    def inspect(self, package):
        output = self.folder / "inspection.json"
        run("dotnet", str(VERIFY), "--inspect-features", str(package), str(output))
        return json.loads(output.read_text(encoding="utf-8"))

    def test_synthetic_enclosed_forest_uses_real_entrypoint_and_separate_proposal_status(
        self,
    ):
        source = ROOT / "samples/synthetic-enclosed-forest.osm"
        package = self.folder / "synthetic-ring"
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(source),
            "--bounds",
            "27",
            "54",
            "27.006",
            "54.006",
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--output",
            str(package),
        )
        scenario = self.folder / "synthetic-scenario.json"
        scenario.write_text(
            json.dumps(
                {
                    "points": [
                        {"Latitude": 54.0014, "Longitude": 27.0014},
                        {"Latitude": 54.0014, "Longitude": 27.003},
                    ],
                    "routingOptions": {"CellSizeMetres": 20, "MaxNodes": 100000},
                    "includeDiagnostics": True,
                }
            ),
            encoding="utf-8",
        )
        output = self.folder / "synthetic-result.json"
        run(
            "dotnet",
            str(VERIFY),
            "--crossing",
            str(package),
            str(scenario),
            str(output),
        )
        without_coverage = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(without_coverage["status"], "conceptual_only")
        self.assertEqual(
            without_coverage["alternatives"][0]["conceptualCrossings"][0]["Witness"][
                "Reason"
            ],
            "RoadAfterConventionalSearch",
        )
        manifest_path = package / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        # Only this authored synthetic fixture attests its complete rectangle.
        manifest["coverage_boundary"] = [
            [27, 54],
            [27.006, 54],
            [27.006, 54.006],
            [27, 54.006],
            [27, 54],
        ]
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        run(
            "dotnet",
            str(VERIFY),
            "--crossing",
            str(package),
            str(scenario),
            str(output),
        )
        result = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(result["status"], "conceptual_only")
        self.assertEqual(result["ordinaryAlternativeCount"], 0)
        self.assertEqual(result["conceptualAlternativeCount"], 1)
        self.assertEqual(len(result["alternatives"]), 1)
        alternative = result["alternatives"][0]
        self.assertEqual(alternative["metrics"]["ProposedOverheadCrossings"], 1)
        self.assertEqual(alternative["metrics"]["ApprovedWaterCrossings"], 0)
        self.assertGreater(alternative["metrics"]["ForestMetres"], 0)
        self.assertEqual(
            alternative["conceptualCrossings"][0]["Witness"]["Reason"],
            "ClosedRoadBoundaryWithoutPermittedExits",
        )

    def assert_forest_detour(self, result):
        self.assertEqual(result["conceptualAlternativeCount"], 2)
        original, detour = result["alternatives"]
        self.assertEqual(detour["geometry"][0], original["geometry"][0])
        self.assertEqual(detour["geometry"][-1], original["geometry"][-1])
        self.assertNotEqual(detour["geometry"], original["geometry"])
        self.assertLess(
            detour["metrics"]["ForestMetres"], original["metrics"]["ForestMetres"]
        )
        self.assertLessEqual(
            detour["metrics"]["LengthMetres"],
            original["metrics"]["LengthMetres"] * 1.35,
        )
        self.assertEqual(detour["metrics"]["RoadCrossings"], 1)
        self.assertEqual(detour["metrics"]["ProposedOverheadCrossings"], 1)
        self.assertEqual(detour["metrics"]["ApprovedWaterCrossings"], 0)
        (crossing,) = detour["conceptualCrossings"]
        self.assertEqual(
            crossing["Witness"]["SourceId"],
            original["conceptualCrossings"][0]["Witness"]["SourceId"],
        )
        self.assertEqual(crossing["Witness"]["Reason"], "RoadAfterConventionalSearch")

    def test_real_minsk_gravel_track_offers_air_crossing_for_screenshot_coordinates(
        self,
    ):
        package = self.folder / "real-minsk"
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/rebuild_sample.py"),
            "--output",
            str(package),
        )
        scenario = self.folder / "real-scenario.json"
        output = self.folder / "real-result.json"
        scenarios = (
            ((53.955890, 27.485706), (53.956214, 27.484725)),
            ((53.955850, 27.485400), (53.955820, 27.484700)),
            ((53.956020, 27.485480), (53.956270, 27.484750)),
        )
        for points, expected_count in zip(scenarios, (2, 1, 1), strict=True):
            with self.subTest(points=points):
                scenario.write_text(
                    json.dumps(
                        {
                            "points": [
                                {"Latitude": lat, "Longitude": lon}
                                for lat, lon in points
                            ],
                            "routingOptions": {
                                "CellSizeMetres": 10,
                                "MaxNodes": 100000,
                            },
                        }
                    ),
                    encoding="utf-8",
                )
                run(
                    "dotnet",
                    str(VERIFY),
                    "--crossing",
                    str(package),
                    str(scenario),
                    str(output),
                )
                result = json.loads(output.read_text(encoding="utf-8"))
                self.assertEqual(result["status"], "conceptual_only")
                self.assertEqual(result["ordinaryAlternativeCount"], 0)
                self.assertEqual(result["conceptualAlternativeCount"], expected_count)
                self.assertEqual(len(result["alternatives"]), expected_count)
                if expected_count == 2:
                    self.assert_forest_detour(result)
                alternative = result["alternatives"][0]
                self.assertEqual(alternative["metrics"]["ProposedOverheadCrossings"], 1)
                self.assertEqual(alternative["metrics"]["ApprovedWaterCrossings"], 0)
                witness = alternative["conceptualCrossings"][0]["Witness"]
                self.assertEqual(witness["SourceId"], "way/484756601")
                self.assertEqual(witness["Reason"], "LocalRoadAfterConventionalSearch")
                self.assertIsNone(witness["Attributes"]["TotalLanes"])
                self.assertEqual(witness["Attributes"]["Direction"], 0)

    def test_bundled_minsk_offers_air_crossing_without_a_manual_map_rebuild(self):
        scenario = self.folder / "bundled-scenario.json"
        scenario.write_text(
            json.dumps(
                {
                    "points": [
                        {"Latitude": 53.955890, "Longitude": 27.485706},
                        {"Latitude": 53.956214, "Longitude": 27.484725},
                    ],
                    "routingOptions": {"CellSizeMetres": 10, "MaxNodes": 100000},
                }
            ),
            encoding="utf-8",
        )
        output = self.folder / "bundled-result.json"
        run(
            "dotnet",
            str(VERIFY),
            "--crossing",
            str(ROOT / "samples/real-geodata-fixtures/minsk"),
            str(scenario),
            str(output),
        )
        result = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(result["status"], "conceptual_only")
        self.assertEqual(
            result["alternatives"][0]["conceptualCrossings"][0]["Witness"]["SourceId"],
            "way/484756601",
        )

    def test_bundled_minsk_service_road_offers_air_crossing_for_new_screenshot(self):
        scenario = self.folder / "service-road-scenario.json"
        points = [
            {"Latitude": 53.946396, "Longitude": 27.499958},
            {"Latitude": 53.946878, "Longitude": 27.500456},
        ]
        scenario.write_text(
            json.dumps(
                {
                    "points": points,
                    "routingOptions": {"CellSizeMetres": 10, "MaxNodes": 100000},
                }
            ),
            encoding="utf-8",
        )
        output = self.folder / "service-road-result.json"
        run(
            "dotnet",
            str(VERIFY),
            "--crossing",
            str(ROOT / "samples/real-geodata-fixtures/minsk"),
            str(scenario),
            str(output),
        )
        result = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual(result["status"], "conceptual_only")
        self.assertEqual(result["ordinaryAlternativeCount"], 0)
        self.assert_forest_detour(result)
        alternative = result["alternatives"][0]
        self.assertEqual(alternative["metrics"]["ProposedOverheadCrossings"], 1)
        self.assertEqual(alternative["metrics"]["ApprovedWaterCrossings"], 0)
        self.assertEqual(alternative["geometry"], points)
        witness = alternative["conceptualCrossings"][0]["Witness"]
        self.assertEqual(witness["SourceId"], "way/479303157")
        self.assertEqual(witness["Reason"], "RoadAfterConventionalSearch")
        self.assertEqual(witness["Attributes"]["Surface"], 0)
        self.assertIsNone(witness["Attributes"]["TotalLanes"])

    def test_synthetic_conditional_road_tags_allow_overhead_without_enclosure_proof(
        self,
    ):
        for key in (
            "oneway:conditional",
            "lanes:both_ways:conditional",
            "surface:conditional",
        ):
            with self.subTest(key=key):
                source = self.folder / "conditional.osm"
                document = ET.parse(ROOT / "samples/synthetic-enclosed-forest.osm")
                ET.SubElement(document.find("way"), "tag", k=key, v="yes @ (Mo-Fr)")
                document.write(source, encoding="utf-8", xml_declaration=True)
                package = self.folder / key.replace(":", "-")
                run(
                    sys.executable,
                    str(ROOT / "tools/GeodataPreparation/prepare.py"),
                    "--osm",
                    str(source),
                    "--bounds",
                    "27",
                    "54",
                    "27.006",
                    "54.006",
                    "--expected-sha256",
                    hashlib.sha256(source.read_bytes()).hexdigest(),
                    "--output",
                    str(package),
                )
                self.attest_synthetic_rectangle(package)
                scenario = ROOT / "samples/synthetic-enclosed-forest.json"
                output = self.folder / "conditional-result.json"
                run(
                    "dotnet",
                    str(VERIFY),
                    "--crossing",
                    str(package),
                    str(scenario),
                    str(output),
                )
                result = json.loads(output.read_text(encoding="utf-8"))
                self.assertEqual(result["status"], "conceptual_only")
                witness = result["alternatives"][0]["conceptualCrossings"][0]["Witness"]
                self.assertEqual(witness["Reason"], "RoadAfterConventionalSearch")
                self.assertEqual(
                    json.loads(witness["Attributes"]["SourceTags"])[key],
                    "yes @ (Mo-Fr)",
                )

    def test_incomplete_surface_search_reports_a_resource_limit_in_real_entrypoint(
        self,
    ):
        result = self.surface_search_with_dense_road(54.0018)
        self.assertEqual(result["status"], "resource_limit")
        self.assertEqual(result["alternatives"], [])
        self.assertTrue(result["error"]["searchWasIncomplete"])

    def test_distant_geometry_does_not_exhaust_local_surface_search_in_real_entrypoint(
        self,
    ):
        result = self.surface_search_with_dense_road(54.004)
        self.assertEqual(result["status"], "conceptual_only")
        self.assertEqual(result["ordinaryAlternativeCount"], 0)
        self.assertEqual(result["conceptualAlternativeCount"], 1)
        self.assertEqual(len(result["alternatives"]), 1)
        self.assertEqual(
            result["alternatives"][0]["metrics"]["ProposedOverheadCrossings"], 1
        )

    def surface_search_with_dense_road(self, latitude):
        document = ET.parse(ROOT / "samples/synthetic-enclosed-forest.osm")
        root = document.getroot()
        road = ET.SubElement(root, "way", id="20", version="1")
        ET.SubElement(road, "tag", k="highway", v="residential")
        for index in range(4500):
            ident = str(index + 100)
            ET.SubElement(
                root,
                "node",
                id=ident,
                version="1",
                lon=str(27.001 + index / 3000000),
                # Keep the same source complexity inside or outside the local
                # route area; only nearby geometry should exhaust its budget.
                lat=str(latitude + index % 2 / 100000),
            )
            ET.SubElement(road, "nd", ref=ident)
        source = self.folder / "bounded-surface.osm"
        document.write(source, encoding="utf-8", xml_declaration=True)
        package = self.folder / "bounded-surface"
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(source),
            "--bounds",
            "27",
            "54",
            "27.006",
            "54.006",
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--output",
            str(package),
        )
        self.attest_synthetic_rectangle(package)
        scenario = json.loads(
            (ROOT / "samples/synthetic-enclosed-forest.json").read_text()
        )
        scenario["routingOptions"]["MaxNodes"] = 1000
        request = self.folder / "bounded-surface.json"
        request.write_text(json.dumps(scenario), encoding="utf-8")
        output = self.folder / "bounded-result.json"
        run(
            "dotnet", str(VERIFY), "--crossing", str(package), str(request), str(output)
        )
        return json.loads(output.read_text(encoding="utf-8"))

    @staticmethod
    def attest_synthetic_rectangle(package):
        manifest_path = package / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        manifest["coverage_boundary"] = [
            [27, 54],
            [27.006, 54],
            [27.006, 54.006],
            [27, 54.006],
            [27, 54],
        ]
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")

    def inspect_search(self, package, query):
        output = self.folder / "place-search.json"
        queries = self.folder / "place-queries.json"
        queries.write_text(json.dumps([query]), encoding="utf-8")
        run(
            "dotnet",
            str(VERIFY),
            "--inspect-place-search",
            str(package),
            str(queries),
            str(output),
        )
        return json.loads(output.read_text(encoding="utf-8"))["searches"][0]

    def test_python_address_package_is_searchable_with_shipped_reader(self):
        manifest = json.loads(
            (self.package / "manifest.json").read_text(encoding="utf-8")
        )
        self.assertEqual(manifest["search_index_version"], 1)
        loaded = self.inspect_search(self.package, "№ 12а к 2 вул. Лясная Ёлки")
        self.assertEqual(loaded["availability"], "Available")
        self.assertEqual(len(loaded["results"]), 1)
        address = loaded["results"][0]
        self.assertEqual(address["kind"], "House")
        self.assertEqual(address["houseNumber"], "12А корп. 2")
        self.assertEqual(address["context"], "Ёлки")
        self.assertGreater(address["wkbBytes"], 0)
        self.assertTrue(address["markerInBounds"])

        typo = self.inspect_search(self.package, "Ляснаа Ёлки")
        self.assertEqual([item["kind"] for item in typo["results"]], ["Street"])
        self.assertEqual(self.inspect_search(self.package, "Лясная 999")["results"], [])
        shutil.copytree(self.package, self.folder / "legacy")
        with closing(
            sqlite3.connect(self.folder / "legacy" / "geodata.sqlite")
        ) as connection:
            connection.executescript(
                "DROP TABLE search_tokens; DROP TABLE search_places; DROP TABLE search_metadata;"
            )
        legacy = self.inspect_search(self.folder / "legacy", "Лясная")
        self.assertEqual(legacy, {"availability": "MissingIndex", "results": []})

    def test_late_named_settlement_precedes_more_than_one_hundred_context_matches(self):
        result = self.inspect_search(self.package, "позняя")
        self.assertEqual(len(result["results"]), 20)
        self.assertEqual(result["results"][0]["kind"], "Settlement")
        self.assertEqual(result["results"][0]["name"], "Позняя")

    def test_late_exact_house_number_precedes_numeric_street_token_matches(self):
        result = self.inspect_search(self.package, "Минск 8 Марта 8")
        self.assertEqual(len(result["results"]), 20)
        self.assertEqual(result["results"][0]["kind"], "House")
        self.assertEqual(result["results"][0]["houseNumber"], "8")

    def test_contextual_numeric_long_street_preserves_explicit_house_priority(self):
        tree = ET.parse(self.osm)
        root = tree.getroot()
        node_ids = []
        for index in range(4097):
            ident = str(90000000 + index)
            ET.SubElement(
                root,
                "node",
                id=ident,
                version="1",
                lon=str(27.0001 + 0.0098 * index / 4096),
                lat=str(54.0092 + 0.0001 * (index % 2)),
            )
            node_ids.append(ident)
        street = ET.SubElement(root, "way", id="90000000", version="1")
        for ident in node_ids:
            ET.SubElement(street, "nd", ref=ident)
        for key, value in {
            "highway": "residential",
            "name": "8 Марта",
            "name:be": "8 Сакавіка",
            "addr:city": "Минск",
        }.items():
            ET.SubElement(street, "tag", k=key, v=value)
        source = self.folder / "numeric-long.osm"
        tree.write(source, encoding="utf-8", xml_declaration=True)
        package = self.folder / "numeric-long"
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(source),
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--bounds",
            "27",
            "54",
            "27.01",
            "54.01",
            "--output",
            str(package),
        )
        for query in ("Минск 8 Марта", "8 Сакавіка Минск"):
            result = self.inspect_search(package, query)
            self.assertEqual(result["availability"], "Available")
            self.assertEqual(len(result["results"]), 20)
            self.assertEqual(result["results"][0]["sourceId"], "way/90000000")
            self.assertEqual(result["results"][0]["kind"], "Street")
            self.assertEqual(result["results"][0]["wkbBytes"], 65561)
        for query in ("Минск 8 Марта 8", "8 Минск 8 Марта"):
            result = self.inspect_search(package, query)
            self.assertEqual(result["results"][0]["kind"], "House")
            self.assertEqual(result["results"][0]["houseNumber"], "8")
        self.assertEqual(
            self.inspect_search(package, "Минск 8 Марта 9999")["results"], []
        )

    def _assert_generated_crowded_address(self, literal_street):
        for mapped_alias in (False, True):
            with self.subTest(literal_street=literal_street, mapped_alias=mapped_alias):
                root = ET.Element(
                    "osm", version="0.6", generator="crowded-address-regression"
                )
                ET.SubElement(
                    root,
                    "bounds",
                    minlon="27",
                    minlat="54",
                    maxlon="27.01",
                    maxlat="54.01",
                )

                def node(ident, x, y, tags=None, parent=root):
                    item = ET.SubElement(
                        parent,
                        "node",
                        id=str(ident),
                        version="1",
                        lon=str(27 + x / 100000),
                        lat=str(54 + y / 100000),
                    )
                    for key, value in (tags or {}).items():
                        ET.SubElement(item, "tag", k=key, v=value)

                for index in range(105):
                    node(
                        index + 1,
                        20 + 4 * index,
                        100,
                        {
                            "addr:street": f"8 Марта Северная {1001 + index}",
                            "addr:city": "Минск",
                            "addr:housenumber": "8",
                        },
                    )
                primary = "Восьмого Марта" if mapped_alias else "8 Марта"
                node(
                    1000,
                    500,
                    100,
                    {
                        "addr:street": primary,
                        "addr:city": "Минск",
                        "addr:housenumber": "8",
                    },
                )
                for ident, x, y in (
                    (2001, 10, 200),
                    (2002, 900, 200),
                    (2003, 10, 300),
                    (2004, 900, 300),
                ):
                    node(ident, x, y)

                for index in range(105):
                    node(4000 + 2 * index, 20 + 4 * index, 350)
                    node(4001 + 2 * index, 22 + 4 * index, 350)

                def street(ident, refs, names, parent=root):
                    item = ET.SubElement(parent, "way", id=str(ident), version="1")
                    for ref in refs:
                        ET.SubElement(item, "nd", ref=str(ref))
                    for key, value in {
                        "highway": "residential",
                        "addr:city": "Минск",
                        **names,
                    }.items():
                        ET.SubElement(item, "tag", k=key, v=value)

                street(2000, (2001, 2002), {"name": primary, "alt_name": "8 Марта"})
                if literal_street:
                    street(2005, (2003, 2004), {"name": "8 Марта 8"})
                for index in range(105):
                    street(
                        4000 + index,
                        (4000 + 2 * index, 4001 + 2 * index),
                        {"name": f"8 Марта Северная {1001 + index}"},
                    )
                source = self.folder / f"crowded-{literal_street}-{mapped_alias}.osm"
                package = source.with_suffix("")
                ET.ElementTree(root).write(
                    source, encoding="utf-8", xml_declaration=True
                )
                run(
                    sys.executable,
                    str(ROOT / "tools/GeodataPreparation/prepare.py"),
                    "--osm",
                    str(source),
                    "--expected-sha256",
                    hashlib.sha256(source.read_bytes()).hexdigest(),
                    "--bounds",
                    "27",
                    "54",
                    "27.01",
                    "54.01",
                    "--output",
                    str(package),
                )
                for query in ("Минск 8 Марта 8", "8 Минск Марта 8"):
                    result = self.inspect_search(package, query)
                    self.assertEqual(result["availability"], "Available")
                    self.assertEqual(len(result["results"]), 20)
                    self.assertEqual(result["results"][0]["sourceId"], "node/1000")
                    self.assertEqual(result["results"][0]["houseNumber"], "8")
                    if literal_street:
                        self.assertEqual(result["results"][1]["sourceId"], "way/2005")
                no_house = self.inspect_search(package, "Минск 8 Марта")
                self.assertEqual(no_house["results"][0]["sourceId"], "way/2000")

    def test_generated_crowded_exact_address_without_literal_street(self):
        self._assert_generated_crowded_address(False)

    def test_generated_crowded_exact_address_with_literal_street(self):
        self._assert_generated_crowded_address(True)

    def test_forest_types_reach_reader_with_source_identity_and_legacy_unknowns(self):
        write_forests(self.osm)
        digest = hashlib.sha256(self.osm.read_bytes()).hexdigest()
        for importer in ("prepare.py", "prepare_country.py"):
            output = self.folder / importer
            args = (
                ["--osm", str(self.osm), "--bounds", "0", "0", "0.01", "0.01"]
                if importer == "prepare.py"
                else ["--pbf", str(self.osm)]
            )
            run(
                sys.executable,
                str(ROOT / "tools/GeodataPreparation" / importer),
                *args,
                "--expected-sha256",
                digest,
                "--output",
                str(output),
            )
            forests = [
                f for f in self.inspect(output)["features"] if f["kind"] == "Forest"
            ]
            known = [
                f.get("forestAttributes")
                for f in forests
                if f.get("forestAttributes") is not None
            ]
            self.assertEqual(
                {
                    ("way/1", "Broadleaved"),
                    ("way/2", "Needleleaved"),
                    ("way/3", "Mixed"),
                    ("relation/10", "Mixed"),
                },
                {(f["sourceId"], f["leafType"]) for f in known},
            )
            self.assertEqual(2, sum(f.get("forestAttributes") is None for f in forests))
            manifest_path = output / "manifest.json"
            manifest = json.loads(manifest_path.read_text())
            database = output / "geodata.sqlite"
            with closing(sqlite3.connect(database)) as connection, connection:
                connection.execute("PRAGMA ignore_check_constraints=ON")
                connection.execute(
                    "UPDATE forest_attributes SET leaf_type=99 WHERE feature_id=(SELECT id FROM features WHERE source_id='way/1')"
                )
            manifest["database_sha256"] = hashlib.sha256(
                database.read_bytes()
            ).hexdigest()
            manifest_path.write_text(json.dumps(manifest))
            unknown = next(
                f["forestAttributes"]
                for f in self.inspect(output)["features"]
                if f.get("forestAttributes", {})
                and f["forestAttributes"]["sourceId"] == "way/1"
            )
            self.assertEqual("Unknown", unknown["leafType"])
            del manifest["forest_attributes_version"]
            for version in (1, 2, 3):
                manifest["schema_version"] = version
                if version >= 3 and importer == "prepare.py":
                    continue
                manifest_path.write_text(json.dumps(manifest))
                self.assertTrue(
                    all(
                        f.get("forestAttributes") is None
                        for f in self.inspect(output)["features"]
                    )
                )

    def test_declared_forest_capability_rejects_missing_table_and_unsupported_version(
        self,
    ):
        manifest_path = self.package / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        database = self.package / "geodata.sqlite"
        with closing(sqlite3.connect(database)) as connection, connection:
            connection.execute("DROP TABLE forest_attributes")
        manifest["database_sha256"] = hashlib.sha256(database.read_bytes()).hexdigest()
        for version in (1, 2):
            manifest["forest_attributes_version"] = version
            manifest_path.write_text(json.dumps(manifest))
            result = subprocess.run(
                [
                    "dotnet",
                    str(VERIFY),
                    "--inspect-features",
                    str(self.package),
                    str(self.folder / "invalid.json"),
                ],
                capture_output=True,
                timeout=30,
            )
            self.assertNotEqual(0, result.returncode)

    def test_surface_trails_are_display_only_in_country_and_bounded_maps(self):
        source = self.folder / "trails.osm"
        root = ET.Element("osm", version="0.6")
        ET.SubElement(
            root, "bounds", minlon="27", minlat="54", maxlon="27.01", maxlat="54.01"
        )
        for index, tags in enumerate(
            (
                {"highway": "path"},
                {"highway": "footway"},
                {"man_made": "cutline", "highway": "path"},
                {"man_made": "cutline"},
                {"highway": "track"},
                {"highway": "footway", "tunnel": "yes"},
                {"highway": "path", "location": "underground"},
                {"highway": "path", "area": "yes"},
                {"highway": "proposed", "proposed": "footway"},
                {"highway": "path", "bridge": "yes"},
            ),
            start=1,
        ):
            way = ET.Element("way", id=str(index), version="1")
            for offset, lon in enumerate(("27.001", "27.009")):
                ref = str(2 * index + offset)
                ET.SubElement(
                    root,
                    "node",
                    id=ref,
                    version="1",
                    lon=lon,
                    lat=f"{54 + index / 1000:.3f}",
                )
                ET.SubElement(way, "nd", ref=ref)
            for key, value in tags.items():
                ET.SubElement(way, "tag", k=key, v=value)
            root.append(way)
        ET.ElementTree(root).write(source, encoding="utf-8", xml_declaration=True)
        for script, args, east in (
            (
                "prepare.py",
                ["--osm", source, "--bounds", "27", "54", "27.005", "54.01"],
                27.005,
            ),
            ("prepare_country.py", ["--pbf", source], 27.009),
        ):
            with self.subTest(script=script):
                package = self.folder / script
                run(
                    sys.executable,
                    ROOT / "tools/GeodataPreparation" / script,
                    *args,
                    "--expected-sha256",
                    hashlib.sha256(source.read_bytes()).hexdigest(),
                    "--output",
                    package,
                )
                loaded = self.inspect(package)
                self.assertCountEqual(
                    ["Clearing", "Clearing", "Road", "BridgeCandidate"],
                    [feature["kind"] for feature in loaded["features"]],
                )
                self.assertEqual(
                    [1, 2, 3], [trail["osmWayId"] for trail in loaded["trails"]]
                )
                with closing(sqlite3.connect(package / "geodata.sqlite")) as db:
                    rows = db.execute(
                        "SELECT osm_way_id,wkb FROM map_trails ORDER BY osm_way_id"
                    ).fetchall()
                    self.assertEqual(
                        [
                            (
                                index,
                                [
                                    (27.001, 54 + index / 1000),
                                    (east, 54 + index / 1000),
                                ],
                            )
                            for index in (1, 2, 3)
                        ],
                        [(ident, list(from_wkb(wkb).coords)) for ident, wkb in rows],
                    )

    def test_python_reader_preserves_road_and_forest_attributes_links_and_source_topology(
        self,
    ):
        loaded = self.inspect(self.package)
        self.assertEqual(loaded["schemaVersion"], 3)
        self.assertEqual(
            loaded["attribution"], "© OpenStreetMap contributors · ODbL 1.0 · Geofabrik"
        )
        features = loaded["features"]
        road = next(feature for feature in features if feature["kind"] == "Road")
        attributes = road["roadAttributes"]
        self.assertEqual(attributes["surface"], "Sand")
        self.assertEqual(attributes["surfaceValue"], "sand")
        self.assertEqual(attributes["sourceId"], "way/1")
        self.assertEqual(attributes["direction"], "Both")
        self.assertEqual(attributes["centreLanes"], 1)
        self.assertEqual(attributes["forwardLanes"], 1)
        self.assertEqual(attributes["backwardLanes"], 1)
        self.assertEqual(attributes["conflicts"], [])
        forest = next(feature for feature in features if feature["kind"] == "Forest")
        self.assertEqual(
            forest["forestAttributes"], {"leafType": "Mixed", "sourceId": "way/14"}
        )
        self.assertIsNone(forest["roadAttributes"])
        self.assertIsNone(road["forestAttributes"])
        tunnel = next(
            feature
            for feature in features
            if feature["kind"] == "PedestrianUnderpassCandidate"
        )
        self.assertEqual(tunnel["underpassRoadIds"], [road["id"]])
        self.assertEqual(tunnel["underpassTopology"]["networkId"], tunnel["id"])
        self.assertEqual(len(tunnel["underpassTopology"]["nodeIds"]), 2)
        self.assertEqual(
            tunnel["underpassTopology"]["entranceNodeIds"],
            tunnel["underpassTopology"]["nodeIds"],
        )
        with closing(sqlite3.connect(self.package / "geodata.sqlite")) as connection:
            self.assertEqual(
                connection.execute("PRAGMA foreign_key_check").fetchall(), []
            )
            for table, columns in {
                "features": {"id", "kind", "wkb", "name", "approval_id", "source_id"},
                "underpass_roads": {
                    "candidate_id",
                    "road_id",
                    "tunnel_osm_id",
                    "road_osm_id",
                },
                "underpass_topology": {
                    "candidate_id",
                    "network_id",
                    "node_ids",
                    "entrance_node_ids",
                },
                "feature_index": {"id", "minx", "maxx", "miny", "maxy"},
            }.items():
                self.assertEqual(
                    {
                        row[1]
                        for row in connection.execute(f"PRAGMA table_info({table})")
                    },
                    columns,
                )
        self.assertTrue(all(feature["wkbBytes"] > 0 for feature in features))

    def test_exact_producer_kind_set_matches_authoritative_domain_and_legacy_readers(
        self,
    ):
        v3 = self.inspect(self.package)
        legacy = self.folder / "v1"
        crossings = self.folder / "crossings.json"
        crossings.write_text(
            json.dumps(
                {
                    "features": [
                        {
                            "properties": {"approval_id": "contract-review"},
                            "geometry": mapping(box(27.008, 54.008, 27.009, 54.009)),
                        }
                    ]
                }
            )
        )
        run(
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(self.osm),
            "--expected-sha256",
            hashlib.sha256(self.osm.read_bytes()).hexdigest(),
            "--bounds",
            "27",
            "54",
            "27.01",
            "54.01",
            "--output",
            str(legacy),
            "--crossings",
            str(crossings),
        )
        v1 = self.inspect(legacy)
        produced = {feature["kind"] for feature in v3["features"] + v1["features"]}
        # CHMv2 classes require measured canopies. Plain OSM must never emit either class.
        canopy_kinds = {"DenseForest", "OpenCanopyForest"}
        self.assertTrue(produced.isdisjoint(canopy_kinds))
        canopy = self.folder / "canopy"
        shutil.copytree(legacy, canopy)
        database = canopy / "geodata.sqlite"
        with closing(sqlite3.connect(database)) as connection, connection:
            split_forests(
                connection,
                np.array([[2, 0]], dtype=np.uint8),
                Affine(0.0001, 0, 27.005, 0, -0.0002, 54.0052),
            )
        manifest_path = canopy / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        manifest["database_sha256"] = hashlib.sha256(database.read_bytes()).hexdigest()
        manifest_path.write_text(json.dumps(manifest))
        measured = {feature["kind"] for feature in self.inspect(canopy)["features"]}
        self.assertEqual(measured - produced, canopy_kinds)
        produced |= measured
        self.assertEqual(produced, set(v3["terrainKinds"]))
        self.assertEqual(set(get_args(TerrainKind)), produced)
        self.assertEqual(v1["schemaVersion"], 1)
        self.assertTrue(
            all(feature["underpassRoadIds"] is None for feature in v1["features"])
        )
        manifest_path = legacy / "manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest.pop("road_attributes_version")
        manifest_path.write_text(json.dumps(manifest))
        v1 = self.inspect(legacy)
        self.assertTrue(
            all(feature["roadAttributes"] is None for feature in v1["features"])
        )
        manifest["schema_version"] = 2
        manifest_path.write_text(json.dumps(manifest))
        v2 = self.inspect(legacy)
        self.assertEqual(v2["schemaVersion"], 2)
        self.assertEqual(v2["features"], v1["features"])

    def test_python_android_chunks_install_through_runtime_unpacker_and_reader(self):
        assets = self.folder / "assets"
        split_package(self.package, assets, chunk_bytes=1024)
        self.assertGreater(len(list(assets.glob("geodata.*.gz"))), 1)
        installed = self.folder / "installed"
        run("dotnet", str(VERIFY), "--install-assets", str(assets), str(installed))
        self.assertEqual(
            (installed / "geodata.sqlite").read_bytes(),
            (self.package / "geodata.sqlite").read_bytes(),
        )
        installed_map = self.inspect(installed)
        self.assertEqual(installed_map, self.inspect(self.package))
        self.assertEqual(
            [5, 6], [trail["osmWayId"] for trail in installed_map["trails"]]
        )
        self.assertEqual(
            self.inspect_search(installed, "Лясная"),
            self.inspect_search(self.package, "Лясная"),
        )
        self.assertFalse((installed / "geodata.sqlite.tmp").exists())

    def test_legacy_v3_has_no_invented_road_attributes(self):
        path = self.package / "manifest.json"
        manifest = json.loads(path.read_text())
        manifest.pop("road_attributes_version")
        path.write_text(json.dumps(manifest))
        self.assertTrue(
            all(
                feature["roadAttributes"] is None
                for feature in self.inspect(self.package)["features"]
            )
        )
        forest = next(
            feature
            for feature in self.inspect(self.package)["features"]
            if feature["kind"] == "Forest"
        )
        self.assertEqual(
            forest["forestAttributes"], {"leafType": "Mixed", "sourceId": "way/14"}
        )

    def test_declared_road_attributes_fail_closed_on_missing_or_corrupt_data(self):
        database = self.package / "geodata.sqlite"
        original_database = database.read_bytes()
        manifest_path = self.package / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        for mutation in (
            "DROP TABLE road_attributes",
            "DELETE FROM road_attributes",
            "UPDATE road_attributes SET surface='invented'",
            "UPDATE road_attributes SET surface='Dirt' WHERE surface='Sand'",
            "UPDATE road_attributes SET surface_value='asphalt' WHERE surface='Sand'",
            "UPDATE road_attributes SET source_tags=json_set(source_tags,'$.surface','asphalt') WHERE surface='Sand'",
            "UPDATE road_attributes SET geometry_direction='reversed'",
            "UPDATE road_attributes SET lanes_forward=-1",
            "UPDATE road_attributes SET lanes_forward=1.5",
            "UPDATE road_attributes SET source_tags='[]'",
            "UPDATE road_attributes SET conflicts='null'",
        ):
            with self.subTest(mutation=mutation):
                database.write_bytes(original_database)
                with closing(sqlite3.connect(database)) as connection:
                    connection.execute("PRAGMA ignore_check_constraints=ON")
                    connection.execute(mutation)
                    connection.commit()
                manifest["database_sha256"] = hashlib.sha256(
                    database.read_bytes()
                ).hexdigest()
                manifest_path.write_text(json.dumps(manifest))
                output = self.folder / "invalid-attributes.json"
                output.unlink(missing_ok=True)
                result = subprocess.run(
                    [
                        "dotnet",
                        str(VERIFY),
                        "--inspect-features",
                        str(self.package),
                        str(output),
                    ],
                    capture_output=True,
                    timeout=30,
                )
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(output.exists())

    def test_v3_missing_required_links_table_is_rejected_by_csharp_reader(self):
        database = self.package / "geodata.sqlite"
        with closing(sqlite3.connect(database)) as connection:
            connection.execute("DROP TABLE underpass_roads")
            connection.commit()
        manifest_path = self.package / "manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest["database_sha256"] = hashlib.sha256(database.read_bytes()).hexdigest()
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        output = self.folder / "invalid-inspection.json"
        result = subprocess.run(
            [
                "dotnet",
                str(VERIFY),
                "--inspect-features",
                str(self.package),
                str(output),
            ],
            capture_output=True,
            timeout=30,
        )
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(output.exists())

    def test_missing_android_chunk_is_not_read_as_a_complete_package(self):
        assets = self.folder / "assets"
        split_package(self.package, assets, chunk_bytes=1024)
        chunks = sorted(assets.glob("geodata.*.gz"))
        missing = chunks[len(chunks) // 2]
        missing_bytes = missing.read_bytes()
        missing.unlink()
        installed = self.folder / "installed"
        shutil.copytree(self.package, installed)
        original = self.inspect(installed)
        previous_database = (installed / "geodata.sqlite").read_bytes()
        previous_manifest = (installed / "manifest.json").read_bytes()
        manifest_path = assets / "manifest.json"
        updated_manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        updated_manifest["attribution"] = "Updated contract package"
        manifest_path.write_text(json.dumps(updated_manifest), encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(VERIFY), "--install-assets", str(assets), str(installed)],
            capture_output=True,
            timeout=30,
        )
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((installed / "geodata.sqlite").read_bytes(), previous_database)
        self.assertEqual((installed / "manifest.json").read_bytes(), previous_manifest)
        self.assertEqual(self.inspect(installed), original)
        self.assertEqual(list(installed.glob("*.tmp")), [])
        self.assertEqual(list(installed.glob(".geodata-install-*")), [])

        missing.write_bytes(missing_bytes)
        run("dotnet", str(VERIFY), "--install-assets", str(assets), str(installed))
        self.assertEqual(
            self.inspect(installed),
            original | {"attribution": "Updated contract package"},
        )
        self.assertEqual(
            json.loads((installed / "manifest.json").read_text(encoding="utf-8")),
            updated_manifest,
        )
