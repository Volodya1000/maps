"""Exercise offline address package preparation with a synthetic map."""

import gzip
import hashlib
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

from shapely import from_wkb
from shapely.geometry import LineString, Point, Polygon

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from address_index import (
    create_index,
    finalize_index,
    index_version,
    stage_place,
)


class AddressIndexTests(unittest.TestCase):
    def setUp(self):
        self.connection = sqlite3.connect(":memory:")
        self.addCleanup(self.connection.close)

    def test_optional_capability_is_advertised_after_finalization(self):
        self.assertIsNone(index_version(self.connection))
        create_index(self.connection)
        self.assertIsNone(index_version(self.connection))
        finalize_index(self.connection)
        self.assertEqual(1, index_version(self.connection))
        self.connection.execute("DROP INDEX search_tokens_by_place")
        self.connection.execute(
            "CREATE INDEX search_tokens_by_place ON search_tokens(token,place_id)"
        )
        self.assertIsNone(index_version(self.connection))
        self.connection.execute("DROP TABLE search_metadata")
        self.connection.execute("CREATE TABLE search_metadata(unrelated TEXT)")
        self.assertIsNone(index_version(self.connection))

    def test_closed_addressed_highway_way_prefers_its_mapped_area(self):
        source = """<osm version="0.6">
<node id="1" version="1" lon="27" lat="54"/>
<node id="2" version="1" lon="27.01" lat="54"/>
<node id="3" version="1" lon="27.01" lat="54.01"/>
<way id="1" version="1"><nd ref="1"/><nd ref="2"/><nd ref="3"/><nd ref="1"/>
<tag k="building" v="yes"/><tag k="highway" v="pedestrian"/>
<tag k="name" v="Лесная"/><tag k="addr:street" v="Лесная"/>
<tag k="addr:housenumber" v="7"/></way>
<way id="2" version="1"><nd ref="1"/><nd ref="2"/><nd ref="3"/><nd ref="1"/>
<tag k="area" v="no"/><tag k="highway" v="pedestrian"/>
<tag k="name" v="Речная"/><tag k="addr:street" v="Речная"/>
<tag k="addr:housenumber" v="8"/></way></osm>"""
        # Keep libosmium in the importer process. Its DLL shutdown can otherwise
        # hang the Windows test runner after all assertions have passed.
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            osm = directory / "addresses.osm"
            osm.write_text(source, encoding="utf-8")
            output = directory / "package"
            subprocess.run(
                [
                    sys.executable,
                    Path(__file__).resolve().parents[1] / "prepare.py",
                    "--osm",
                    osm,
                    "--bounds",
                    "26",
                    "53",
                    "28",
                    "55",
                    "--expected-sha256",
                    hashlib.sha256(osm.read_bytes()).hexdigest(),
                    "--output",
                    output,
                ],
                check=True,
                timeout=60,
            )
            with closing(sqlite3.connect(output / "geodata.sqlite")) as package:
                self.assertEqual(
                    [("way/1", "House", "7"), ("way/2", "Street", "")],
                    package.execute(
                        "SELECT source_id,kind,house_number FROM search_places ORDER BY source_id"
                    ).fetchall(),
                )

    def test_settlement_area_keeps_aliases_from_duplicate_label_node(self):
        create_index(self.connection)
        stage_place(
            self.connection,
            Point(27.002, 54.002),
            {"place": "village", "name": "Дубки", "name:be": "Дубкі"},
            "node/1",
        )
        stage_place(
            self.connection,
            Polygon([(27, 54), (27.1, 54), (27.1, 54.1), (27, 54.1)]),
            {"place": "village", "name": "Дубки"},
            "relation/1",
        )
        finalize_index(self.connection)
        self.assertEqual(
            [("relation/1", "Дубки")],
            self.connection.execute(
                "SELECT source_id,name FROM search_places"
            ).fetchall(),
        )
        self.assertEqual(
            ["дубки", "дубкі"],
            [
                row[0]
                for row in self.connection.execute(
                    "SELECT token FROM search_tokens WHERE token IN ('дубки','дубкі') ORDER BY token"
                )
            ],
        )

    def test_uses_real_variants_spatial_context_and_indexed_house_prefix(self):
        create_index(self.connection)
        area = Polygon([(27, 54), (27.1, 54), (27.1, 54.1), (27, 54.1)])
        stage_place(
            self.connection,
            area,
            {"place": "village", "name:ru": "Ёлки", "name:be": "Елкі"},
            "relation/1",
        )
        stage_place(
            self.connection,
            LineString([(27.01, 54.01), (27.08, 54.08)]),
            {
                "highway": "residential",
                "name:ru": "Лесная улица",
                "name:be": "Лясная вуліца",
            },
            "way/1",
        )
        stage_place(
            self.connection,
            Point(27.02, 54.02),
            {"addr:street": "Лесная улица", "addr:housenumber": "12А корп. 2"},
            "node/1",
        )
        stage_place(
            self.connection,
            Point(27.03, 54.03),
            {"addr:street": "Лесная улица"},
            "node/2",
        )
        finalize_index(self.connection)
        found = self.connection.execute(
            "SELECT context, house_number, names FROM search_places WHERE kind='House'"
        ).fetchall()
        self.assertEqual(1, len(found))
        context, house_number, names = found[0]
        self.assertEqual(("Ёлки", "12А корп. 2"), (context, house_number))
        self.assertIn("Лясная вуліца", json.loads(names))
        geometry, x, y = self.connection.execute(
            "SELECT wkb,longitude,latitude FROM search_places WHERE kind='Street'"
        ).fetchone()
        self.assertTrue(from_wkb(geometry).covers(Point(x, y)))
        query = """SELECT place_id FROM search_tokens
                   WHERE token >= ? AND token < ? ORDER BY token, place_id LIMIT 100"""
        parameters = ("12ак", "12ак\uffff")
        self.assertEqual(
            [("node/1",)],
            self.connection.execute(
                f"SELECT source_id FROM search_places WHERE id IN ({query})", parameters
            ).fetchall(),
        )
        self.assertIn(
            "SEARCH search_tokens USING PRIMARY KEY (token>? AND token<?)",
            self.connection.execute(
                "EXPLAIN QUERY PLAN " + query, parameters
            ).fetchone()[3],
        )
        by_place = self.connection.execute(
            """EXPLAIN QUERY PLAN SELECT 1 FROM search_tokens
               WHERE place_id=? AND token>=? AND token<? LIMIT 1""",
            (1, *parameters),
        ).fetchone()[3]
        self.assertIn("USING COVERING INDEX search_tokens_by_place", by_place)
        found = self.connection.execute(
            "SELECT token FROM search_tokens JOIN search_places ON place_id=id WHERE source_id='node/1'"
        ).fetchall()
        self.assertEqual(
            {"\x1e12ак2", "12ак2", "елки", "елкі", "лесная", "лясная"},
            {token for (token,) in found},
        )

    def test_ambiguous_street_aliases_are_not_applied_to_an_address(self):
        create_index(self.connection)
        stage_place(
            self.connection,
            Polygon([(27, 54), (27.1, 54), (27.1, 54.1), (27, 54.1)]),
            {"place": "village", "name": "Дубки"},
            "relation/1",
        )
        for i, variant in enumerate(("Лясная", "Баравая")):
            stage_place(
                self.connection,
                LineString([(27.01, 54.01 + i / 100), (27.08, 54.01 + i / 100)]),
                {"highway": "residential", "name:ru": "Лесная", "name:be": variant},
                f"way/{i + 1}",
            )
        stage_place(
            self.connection,
            Point(27.02, 54.02),
            {"addr:street": "Лесная", "addr:housenumber": "12"},
            "node/1",
        )
        finalize_index(self.connection)
        names = self.connection.execute(
            "SELECT names FROM search_places WHERE kind='House'"
        ).fetchone()[0]
        self.assertEqual(["Лесная", "Дубки"], json.loads(names))

    def test_own_name_tokens_separate_real_variants_from_context(self):
        create_index(self.connection)
        stage_place(
            self.connection,
            LineString([(27, 54), (27.01, 54)]),
            {
                "highway": "residential",
                "name:ru": "Лесная улица",
                "name:be": "вуліца Лясная",
                "addr:village": "Ёлки",
            },
            "way/1",
        )
        finalize_index(self.connection)
        tokens = self.connection.execute("SELECT token FROM search_tokens").fetchall()
        self.assertIn(("\x1fлесная",), tokens)
        self.assertIn(("\x1fлясная",), tokens)
        self.assertIn(("елки",), tokens)
        self.assertNotIn(("\x1fелки",), tokens)
        self.assertEqual(
            self.connection.execute(
                "SELECT value FROM search_metadata WHERE key='own_name_tokens'"
            ).fetchone(),
            ("1",),
        )

    def test_distinguishes_localities_and_places_anchors_inside_areas(self):
        create_index(self.connection)
        building = Polygon(
            [
                (27, 54),
                (27.08, 54),
                (27.08, 54.08),
                (27.06, 54.08),
                (27.06, 54.05),
                (27, 54.05),
            ],
            [[(27.02, 54.01), (27.05, 54.01), (27.05, 54.04), (27.02, 54.04)]],
        )
        for i, city in enumerate(("Дубки", "Малые Дубки")):
            stage_place(
                self.connection,
                building,
                {"addr:city": city, "addr:street": "Новая", "addr:housenumber": "1/3Б"},
                f"way/{i}",
            )
        stage_place(
            self.connection,
            Point(27.03, 54.03),
            {"entrance": "main"},
            "node/4",
        )
        finalize_index(self.connection)
        results = self.connection.execute(
            "SELECT context, wkb, longitude, latitude, anchor FROM search_places ORDER BY context"
        ).fetchall()
        self.assertEqual(["Дубки", "Малые Дубки"], [row[0] for row in results])
        for _, wkb, longitude, latitude, anchor in results:
            self.assertTrue(from_wkb(wkb).equals(building))
            self.assertTrue(building.contains(Point(longitude, latitude)))
            self.assertEqual("Точка внутри здания", anchor)
        self.assertEqual(
            2,
            self.connection.execute(
                "SELECT count(*) FROM search_tokens WHERE token='1/3б'"
            ).fetchone()[0],
        )

    def test_verified_building_entrance_and_duplicate_address_node(self):
        create_index(self.connection)
        building = Polygon([(27, 54), (27.01, 54), (27.01, 54.01), (27, 54.01)])
        address = {
            "addr:village": "Дубки",
            "addr:street": "Новая",
            "addr:housenumber": "6",
        }
        stage_place(self.connection, Point(27.001, 54.001), address, "node/9")
        stage_place(self.connection, Point(27, 54.005), {"entrance": "yes"}, "node/10")
        stage_place(
            self.connection, Point(27.01, 54.005), {"entrance": "main"}, "node/11"
        )
        stage_place(self.connection, Point(27, 54.006), {"entrance": "main"}, "node/1")
        stage_place(self.connection, building, address, "way/8", (10, 11))
        finalize_index(self.connection)
        self.assertEqual(
            [("way/8", 27.01, 54.005, "Вход")],
            self.connection.execute(
                "SELECT source_id,longitude,latitude,anchor FROM search_places"
            ).fetchall(),
        )

    def test_building_keeps_street_aliases_from_duplicate_address_node(self):
        create_index(self.connection)
        address = {"addr:street": "Лесная", "addr:housenumber": "7"}
        stage_place(
            self.connection,
            Point(27.001, 54.001),
            {**address, "addr:street:be": "Лясная"},
            "node/9",
        )
        stage_place(
            self.connection,
            Polygon([(27, 54), (27.01, 54), (27.01, 54.01), (27, 54.01)]),
            address,
            "way/8",
        )
        finalize_index(self.connection)
        self.assertEqual(
            [("way/8", "лясная")],
            self.connection.execute(
                """SELECT source_id,token FROM search_places
                   JOIN search_tokens ON place_id=id WHERE token='лясная'"""
            ).fetchall(),
        )
        self.assertEqual(
            [("way/8", "House", "7")],
            self.connection.execute(
                "SELECT source_id,kind,house_number FROM search_places"
            ).fetchall(),
        )

    def test_connected_street_segments_merge_without_merging_disconnected_names(self):
        create_index(self.connection)
        street = {"highway": "residential", "name:ru": "Лесная улица"}
        for i, (start, end) in enumerate(
            [(27, 27.01), (27.01, 27.02), (27.02, 27.03), (28, 28.01)]
        ):
            stage_place(
                self.connection,
                LineString([(start, 54), (end, 54)]),
                {**street, "name:be": "Лясная вуліца"} if i == 1 else street,
                f"way/{i + 1}",
            )
        finalize_index(self.connection)
        rows = self.connection.execute(
            """SELECT p.source_id,p.minx,p.maxx,p.wkb,p.longitude,p.latitude,
                      (SELECT COUNT(*) FROM search_tokens WHERE place_id=p.id AND token='лясная')
               FROM search_places p ORDER BY p.minx"""
        ).fetchall()
        self.assertEqual(
            [("way/1", 27, 27.03, 1), ("way/4", 28, 28.01, 0)],
            [
                (source, minx, maxx, be_token)
                for source, minx, maxx, _, _, _, be_token in rows
            ],
        )
        for _, _, _, wkb, longitude, latitude, _ in rows:
            self.assertTrue(from_wkb(wkb).covers(Point(longitude, latitude)))

    def test_cli_importers_package_search_without_changing_terrain_schema(self):
        source_text = """<osm version="0.6">
<bounds minlon="26" minlat="53" maxlon="28" maxlat="55"/>
<node id="1" version="1" lon="27" lat="54"><tag k="place" v="village"/><tag k="name:be" v="Дубкі"/></node>
<node id="2" version="1" lon="27.002" lat="54"><tag k="addr:place" v="Дубкі"/><tag k="addr:housenumber" v="8"/></node>
<node id="3" version="1" lon="27" lat="54.002"/>
<way id="4" version="1"><nd ref="2"/><nd ref="3"/><tag k="highway" v="pedestrian"/><tag k="name:ru" v="Речная"/></way>
</osm>"""
        tools = Path(__file__).resolve().parents[1]
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            source = directory / "addresses.osm.gz"
            source.write_bytes(gzip.compress(source_text.encode()))
            for file, input_args, schema in [
                ("prepare_country.py", ["--pbf", str(source), "--compress"], 3),
                (
                    "prepare.py",
                    ["--osm", str(source), "--bounds", "26", "53", "28", "55"],
                    1,
                ),
            ]:
                with self.subTest(importer=file):
                    output = directory / file
                    if schema == 1:
                        unordered = source_text.replace(
                            "</osm>",
                            '<way id="3" version="1"><nd ref="2"/><nd ref="3"/></way></osm>',
                        )
                        source.write_bytes(gzip.compress(unordered.encode()))
                    run = subprocess.run(
                        [
                            sys.executable,
                            str(tools / file),
                            *input_args,
                            "--expected-sha256",
                            hashlib.sha256(source.read_bytes()).hexdigest(),
                            "--output",
                            str(output),
                        ],
                        capture_output=True,
                        timeout=60,
                        check=False,
                    )
                    self.assertEqual(0, run.returncode, run.stderr.decode())
                    manifest = json.loads((output / "manifest.json").read_text())
                    self.assertEqual(schema, manifest["schema_version"])
                    self.assertEqual(1, manifest["search_index_version"])
                    database = output / "geodata.sqlite"
                    self.assertEqual(
                        manifest["database_sha256"],
                        hashlib.sha256(database.read_bytes()).hexdigest(),
                    )
                    if schema == 3:
                        self.assertEqual(
                            database.read_bytes(),
                            gzip.decompress(
                                (output / "geodata.sqlite.gz").read_bytes()
                            ),
                        )
                    with closing(sqlite3.connect(database)) as package:
                        self.assertEqual(
                            [
                                ("House", "Дубкі"),
                                ("Settlement", "Дубкі"),
                                ("Street", "Речная"),
                            ],
                            package.execute(
                                "SELECT kind, name FROM search_places ORDER BY kind"
                            ).fetchall(),
                        )
                        self.assertEqual(
                            "ok",
                            package.execute("PRAGMA integrity_check").fetchone()[0],
                        )
