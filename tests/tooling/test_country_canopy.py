"""A valid ordinary country map must not impersonate measured forest data."""

import gzip
import hashlib
import json
import sqlite3
import struct
import tempfile
import unittest
import zipfile
import zlib
from contextlib import closing
from pathlib import Path

from tools.check_apk_map import verify
from tools.verify_country_canopy import INVENTORY, check_canopy


class CountryCanopyTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.database = self.root / "geodata.sqlite"
        tiles = [item["tile"] for item in json.loads(INVENTORY.read_text())["results"]]
        self.manifest = {
            "region_id": "belarus",
            "canopy_grid_version": 3,
            "canopy_previews": True,
            "sources": [
                {
                    "name": "Meta/WRI CHMv2",
                    "source_tiles": len(tiles),
                    "license": "CC BY 4.0",
                }
            ],
        }
        with closing(sqlite3.connect(self.database)) as db, db:
            db.executescript(
                "CREATE TABLE canopy_sources(tile TEXT PRIMARY KEY);"
                "CREATE TABLE canopy_blocks(x INTEGER,y INTEGER,payload BLOB);"
                "CREATE TABLE map_overview(canopy_png BLOB);"
                "CREATE TABLE regional_previews(canopy_png BLOB);"
            )
            db.execute(
                "INSERT INTO canopy_blocks VALUES(1,2,?)",
                (zlib.compress(bytes(65536)),),
            )

            def chunk(kind, data):
                return (
                    struct.pack(">I", len(data))
                    + kind
                    + data
                    + struct.pack(">I", zlib.crc32(kind + data))
                )

            png = (
                b"\x89PNG\r\n\x1a\n"
                + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 6, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(bytes(5)))
                + chunk(b"IEND", b"")
            )
            db.execute("INSERT INTO map_overview VALUES(?)", (png,))
            db.execute("INSERT INTO regional_previews VALUES(?)", (png,))
            db.executemany(
                "INSERT INTO canopy_sources VALUES(?)", ((x,) for x in tiles)
            )

    def test_complete_inventory_and_measurements_are_recorded(self):
        result = check_canopy(self.database, self.manifest)
        self.assertEqual(3, result["grid_version"])
        self.assertEqual(
            self.manifest["sources"][0]["source_tiles"], result["source_tiles"]
        )
        self.assertEqual(1, result["blocks"])

    def test_plain_osm_manifest_is_rejected(self):
        with self.assertRaises(ValueError):
            check_canopy(self.database, {"region_id": "belarus"})

    def test_equal_tile_count_with_a_wrong_source_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute(
                "UPDATE canopy_sources SET tile='wrong' WHERE tile=(SELECT min(tile) FROM canopy_sources)"
            )
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_missing_source_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute(
                "DELETE FROM canopy_sources WHERE tile=(SELECT min(tile) FROM canopy_sources)"
            )
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_inventory_without_measurements_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute("DELETE FROM canopy_blocks")
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_uncoloured_region_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute("UPDATE regional_previews SET canopy_png=NULL")
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_nonempty_but_undecodable_measurements_are_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute("UPDATE canopy_blocks SET payload=X'01'")
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_complete_zlib_with_wrong_grid_size_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute(
                "UPDATE canopy_blocks SET payload=?", (zlib.compress(bytes(65535)),)
            )
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_nonempty_but_invalid_preview_is_rejected(self):
        with closing(sqlite3.connect(self.database)) as db, db:
            db.execute("UPDATE map_overview SET canopy_png=X'01'")
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_source_attribution_cannot_be_omitted(self):
        self.manifest["sources"][0]["license"] = "unknown"
        with self.assertRaises(ValueError):
            check_canopy(self.database, self.manifest)

    def test_final_apk_reports_verified_canopy(self):
        payload = self.database.read_bytes()
        self.manifest["database_sha256"] = hashlib.sha256(payload).hexdigest()
        manifest = self.root / "manifest.json"
        manifest.write_text(json.dumps(self.manifest))
        apk = self.root / "forest.apk"
        with zipfile.ZipFile(apk, "w") as archive:
            archive.writestr("assets/Data/manifest.json", manifest.read_bytes())
            archive.writestr("assets/Data/geodata.0000.gz", gzip.compress(payload))
            archive.writestr("assets/Data/licenses/CHMv2.md", "Meta/WRI CC BY 4.0")
        self.assertEqual(
            1, verify(apk, manifest, require_canopy=True)["canopy"]["blocks"]
        )
