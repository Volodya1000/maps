"""Build trust must come from a complete SQLite check of exact package bytes."""

import gzip
import hashlib
import json
import sqlite3
import tempfile
import unittest
from pathlib import Path

from tools.verify_bundled_geodata import verify_package


class BundledIntegrityTests(unittest.TestCase):
    def test_plain_gzip_and_fragmented_packages_bind_integrity_to_same_digest(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            database = root / "source.sqlite"
            with sqlite3.connect(database) as connection:
                connection.execute("CREATE TABLE payload (value TEXT)")
                connection.execute("INSERT INTO payload VALUES ('complete map bytes')")
            connection.close()
            data = database.read_bytes()
            expected = hashlib.sha256(data).hexdigest()
            for kind in ("plain", "gzip", "chunks"):
                with self.subTest(kind=kind):
                    source = root / kind
                    source.mkdir()
                    (source / "manifest.json").write_text(
                        json.dumps({"database_sha256": expected})
                    )
                    if kind == "plain":
                        (source / "geodata.sqlite").write_bytes(data)
                    elif kind == "gzip":
                        (source / "geodata.sqlite.gz").write_bytes(gzip.compress(data))
                    else:
                        (source / "geodata.0001.gz").write_bytes(
                            gzip.compress(data[4093:])
                        )
                        (source / "geodata.0000.gz").write_bytes(
                            gzip.compress(data[:4093])
                        )
                    result = verify_package(source)
                    self.assertEqual(expected, result["database_sha256"])
                    self.assertEqual(len(data), result["database_bytes"])
                    self.assertEqual("ok", result["integrity_check"])

    def test_correct_checksum_for_invalid_sqlite_cannot_create_trust(self):
        with tempfile.TemporaryDirectory() as scratch:
            source = Path(scratch)
            data = b"not a SQLite database"
            (source / "geodata.sqlite").write_bytes(data)
            (source / "manifest.json").write_text(
                json.dumps({"database_sha256": hashlib.sha256(data).hexdigest()})
            )
            with self.assertRaises(sqlite3.DatabaseError):
                verify_package(source)

    def test_wrong_checksum_cannot_create_trust(self):
        with tempfile.TemporaryDirectory() as scratch:
            source = Path(scratch)
            (source / "geodata.sqlite").write_bytes(b"bytes")
            (source / "manifest.json").write_text(
                json.dumps({"database_sha256": "0" * 64})
            )
            with self.assertRaises(ValueError):
                verify_package(source)
