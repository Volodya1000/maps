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

from shapely.geometry import box, mapping

from tools.GeodataPreparation.terrain_kinds import TerrainKind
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
            {"natural": "wood"},
            {"landuse": "farmland"},
            {"building": "yes"},
        )
    ):
        x = 300 + offset * 100
        points = [node(x, 500), node(x + 20, 500), node(x + 20, 520), node(x, 520)]
        way([*points, points[0]], tags)
    node(700, 700, {"place": "town", "name": "Contract town"})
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
        for points in (
            ((53.955890, 27.485706), (53.956214, 27.484725)),
            ((53.955850, 27.485400), (53.955820, 27.484700)),
            ((53.956020, 27.485480), (53.956270, 27.484750)),
        ):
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
                self.assertEqual(result["conceptualAlternativeCount"], 1)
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
        self.assertEqual(result["conceptualAlternativeCount"], 1)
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

    def test_python_reader_preserves_road_attributes_links_and_source_topology(self):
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
        self.assertEqual(self.inspect(installed), self.inspect(self.package))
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
