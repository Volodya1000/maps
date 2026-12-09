"""Real generated v1 context roles, complete query consumption and candidate caps."""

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

from shapely.geometry import LineString, Point, Polygon

from tools.GeodataPreparation.address_index import (
    create_index,
    finalize_index,
    stage_place,
)
from tools.GeodataPreparation.tests.test_cross_language_contracts import (
    ROOT,
    VERIFY,
    VERIFY_PROJECT,
    run,
)


def build_context_package(folder, crowded):
    root = ET.Element("osm", version="0.6", generator="synthetic-context-diagnosis")
    ET.SubElement(
        root, "bounds", minlon="27", minlat="54", maxlon="27.02", maxlat="54.02"
    )

    def node(i, x, y, tags=None):
        e = ET.SubElement(
            root,
            "node",
            id=str(i),
            version="1",
            lon=str(27 + x / 100000),
            lat=str(54 + y / 100000),
        )
        for k, v in (tags or {}).items():
            ET.SubElement(e, "tag", k=k, v=v)

    def way(i, refs, tags):
        e = ET.SubElement(root, "way", id=str(i), version="1")
        for ref in refs:
            ET.SubElement(e, "nd", ref=str(ref))
        for k, v in tags.items():
            ET.SubElement(e, "tag", k=k, v=v)

    # Two independently mapped same-name settlements, distinct known parents.
    for zone, y, district in ((0, 0, "Северный"), (1, 1000, "Южный")):
        b = 10000 + zone * 10
        for j, (x, dy) in enumerate(((0, 0), (900, 0), (900, 900), (0, 900))):
            node(b + j, x, y + dy)
        way(
            9000 + zone,
            [b, b + 1, b + 2, b + 3, b],
            {
                "place": "town",
                "name": "Городок",
                "name:be": "Гарадок",
                "addr:suburb": "Центр",
                "addr:district": district,
            },
        )
        context = {
            "addr:city": "Городок",
            "addr:suburb": "Центр",
            "addr:district": district,
        }
        for offset, primary, alias in (
            (0, "Восьмого Марта", "8 Марта"),
            (1, "Лесная", "Лясная"),
        ):
            n = 2000 + zone * 100 + offset * 10
            node(n, 100, y + 300 + offset * 100)
            node(n + 1, 800, y + 300 + offset * 100)
            way(
                n,
                [n, n + 1],
                {
                    "highway": "residential",
                    "name": primary,
                    "alt_name": alias,
                    **context,
                },
            )
            node(
                1000 + zone * 10 + offset,
                500,
                y + 300 + offset * 100,
                {"addr:street": primary, "addr:housenumber": "8", **context},
            )
        n = 2200 + zone * 10
        node(n, 100, y + 600)
        node(n + 1, 800, y + 600)
        way(n, [n, n + 1], {"highway": "residential", "name": "8 Марта 8", **context})
        if crowded:
            for i in range(105):
                for offset, primary in ((0, "8 Марта"), (1, "Лесная")):
                    node(
                        1 + zone * 500 + offset * 200 + i,
                        20 + i * 4,
                        y + 310 + offset * 100,
                        {
                            "addr:street": f"{primary} Длинная {3000 + i}",
                            "addr:housenumber": "8",
                            **context,
                        },
                    )
    source = folder / f"crowded-{crowded}.osm"
    package = source.with_suffix("")
    ET.ElementTree(root).write(source, encoding="utf-8", xml_declaration=True)
    subprocess.run(
        [
            sys.executable,
            str(ROOT / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(source),
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--bounds",
            "27",
            "54",
            "27.02",
            "54.02",
            "--output",
            str(package),
        ],
        cwd=ROOT,
        stdout=subprocess.DEVNULL,
        check=True,
    )
    return package


class PlaceContextContracts(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        run(
            "dotnet",
            "build",
            str(VERIFY_PROJECT),
            "-c",
            "Release",
            "-p:RestoreLockedMode=true",
        )
        cls.directory = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.directory.cleanup)
        cls.folder = Path(cls.directory.name)
        cls.packages = {
            crowded: build_context_package(cls.folder, crowded)
            for crowded in (False, True)
        }

    def search(self, crowded, queries, package=None):
        path = self.folder / "queries.json"
        output = self.folder / "report.json"
        path.write_text(json.dumps(queries, ensure_ascii=False), encoding="utf-8")
        run(
            "dotnet",
            str(VERIFY),
            "--inspect-place-search",
            str(self.packages[crowded] if package is None else package),
            str(path),
            str(output),
        )
        responses = json.loads(output.read_text(encoding="utf-8"))["searches"]
        self.assertEqual(len(queries), len(responses))
        for response in responses:
            self.assertEqual(response["availability"], "Available")
            self.assertLessEqual(len(response["results"]), 20)
            self.assertTrue(all(row["markerInBounds"] for row in response["results"]))
        return [
            [row["sourceId"] for row in response["results"]] for response in responses
        ]

    def test_complete_context_matrix_precedes_approximate_houses(self):
        scenarios = []
        for street in ("Восьмого Марта", "8 Марта", "Лесная", "Лясная"):
            numeric = "Марта" in street
            for locality in ("Городок", "Гарадок"):
                for parent, south, conflict in (
                    ("", False, False),
                    ("Центр", False, False),
                    ("Северный", False, False),
                    ("Центр Северный", False, False),
                    ("Южный", True, False),
                    ("Центр Западный", False, True),
                ):
                    target = f"node/{(1010 if south else 1000) + (0 if numeric else 1)}"
                    for reorder in (False, True):
                        query = (
                            f"{parent} 8 {street} {locality}"
                            if reorder
                            else f"{locality} {parent} {street} 8"
                        )
                        scenarios.append(
                            (
                                query,
                                target,
                                conflict,
                                parent == "" or parent == "Центр",
                                numeric,
                            )
                        )
        self.assertEqual(len(scenarios), 96)
        for crowded in (False, True):
            rows = self.search(crowded, [scenario[0] for scenario in scenarios])
            for (query, target, conflict, ambiguous, numeric), ids in zip(
                scenarios, rows, strict=True
            ):
                with self.subTest(crowded=crowded, query=query):
                    if conflict:
                        self.assertFalse(
                            set(ids)
                            & {"node/1000", "node/1001", "node/1010", "node/1011"}
                        )
                    else:
                        self.assertEqual(ids[0], target)
                        if ambiguous:
                            other = "node/1010" if numeric else "node/1011"
                            self.assertIn(other, ids)
                        if numeric and "8 Марта" in query:
                            self.assertIn(
                                "way/2210" if target == "node/1010" else "way/2200", ids
                            )

    def test_context_street_and_numeric_controls_keep_interpretations_separate(self):
        queries = [
            "Гарадок 8 Марта",
            "Городок 8 Марта",
            "Гарадок Северный 8 Марта",
            "Гарадок Северный Лесн 8",
            "8",
            "Гарадок Северный 8 Марта 9999",
        ]
        for crowded in (False, True):
            rows = self.search(crowded, queries)
            for query, ids in zip(queries, rows, strict=True):
                with self.subTest(crowded=crowded, query=query):
                    if query.endswith("9999"):
                        self.assertEqual(ids, [])
                    elif query == "8":
                        self.assertTrue(ids)
                        self.assertTrue(ids[0].startswith("node/"))
                    elif "Лесн" in query:
                        # Prefix fallback remains approximate and capped.
                        self.assertTrue(ids)
                    else:
                        self.assertEqual(ids[0], "way/2000")
                        self.assertNotIn("node/1000", ids[:1])
                        if "Северный" not in query:
                            self.assertIn("way/2100", ids)

    def test_missing_parents_do_not_borrow_aliases_or_components_from_homonyms(self):
        package = self.folder / "missing-parent"
        package.mkdir()
        with closing(sqlite3.connect(package / "geodata.sqlite")) as connection:
            create_index(connection)
            stage_place(
                connection,
                Polygon([(27, 54), (27.005, 54), (27.005, 54.005), (27, 54.005)]),
                {
                    "place": "town",
                    "name": "Городок",
                    "name:be": "Гарадок",
                    "addr:district": "Северный",
                },
                "way/1",
            )
            stage_place(
                connection,
                Polygon([(27, 54.01), (27.005, 54.01), (27.005, 54.015), (27, 54.015)]),
                {
                    "place": "town",
                    "name": "Городок",
                    "name:be": "Горадзе",
                    "addr:district": "Южный",
                },
                "way/2",
            )
            stage_place(
                connection,
                Point(27.002, 54.012),
                {
                    "addr:city": "Городок",
                    "addr:street": "Лесная",
                    "addr:street:be": "Гарадок Северный",
                    "addr:housenumber": "8",
                },
                "node/3",
            )
            stage_place(
                connection,
                LineString([(27.001, 54.013), (27.004, 54.013)]),
                {
                    "highway": "residential",
                    "name": "Гарадок Северный Лесная 8",
                    "addr:city": "Городок",
                },
                "way/4",
            )
            # A second exact literal street exposes unproven locality-only alias
            # admission, even when no parent token was requested.
            stage_place(
                connection,
                LineString([(27.001, 54.014), (27.004, 54.014)]),
                {
                    "highway": "residential",
                    "name": "Гарадок Лесная 8",
                    "addr:city": "Городок",
                },
                "way/5",
            )
            finalize_index(connection)
            connection.commit()
        queries = [
            "Гарадок Северный Лесная 8",
            "Северный 8 Лесная Гарадок",
            "Гарадок Лесная 8",
            "Горадзе Лесная 8",
        ]
        rows = self.search(False, queries, package)
        self.assertEqual(rows[0][0], "way/4")
        self.assertEqual(rows[1][0], "way/4")
        self.assertEqual(rows[2][0], "way/5")
        # The genuine southern alias remains ordinary fallback: v1 lacks the
        # parent link needed to select one of the same-name settlements.
        self.assertIn("node/3", rows[3])

    def test_street_witness_cannot_supply_missing_feature_parent(self):
        package = self.folder / "missing-street-parent"
        package.mkdir()
        with closing(sqlite3.connect(package / "geodata.sqlite")) as connection:
            create_index(connection)
            stage_place(
                connection,
                LineString([(27.001, 54.001), (27.004, 54.001)]),
                {
                    "highway": "residential",
                    "name": "Восьмого Марта",
                    "alt_name": "8 Марта",
                    "addr:city": "Городок",
                    "addr:district": "Северный",
                },
                "way/1",
            )
            stage_place(
                connection,
                Point(27.002, 54.012),
                {
                    "addr:city": "Городок",
                    "addr:street:ru": "Восьмого Марта",
                    "addr:street": "8 Марта",
                    "addr:street:be": "Северный",
                    "addr:housenumber": "8",
                },
                "node/3",
            )
            stage_place(
                connection,
                LineString([(27.001, 54.013), (27.004, 54.013)]),
                {"highway": "residential", "name": "Городок Северный 8 Марта 8"},
                "way/4",
            )
            finalize_index(connection)
            connection.commit()
        for ids in self.search(
            False, ["Городок Северный 8 Марта 8", "Северный 8 Марта Городок 8"], package
        ):
            self.assertEqual(ids[0], "way/4")
            self.assertIn(
                "node/3", ids
            )  # Ordinary fallback still contains the mapped house.
