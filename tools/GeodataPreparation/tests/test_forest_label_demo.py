"""Validate the small synthetic package advertised for Android label review."""

import hashlib
import json
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

from tools.GeodataPreparation.forest_label_demo import create_package


class ForestLabelDemo(unittest.TestCase):
    def test_demo_has_three_reported_types_and_one_untyped_forest(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)
            create_package(output)
            manifest = json.loads((output / "manifest.json").read_text())
            self.assertEqual("synthetic-forest-label-demo", manifest["region_id"])
            self.assertEqual(
                hashlib.sha256((output / "geodata.sqlite").read_bytes()).hexdigest(),
                manifest["database_sha256"],
            )
            with closing(sqlite3.connect(output / "geodata.sqlite")) as connection:
                self.assertEqual(
                    [(1, 1), (2, 2), (3, 3), (4, None)],
                    connection.execute(
                        "SELECT f.id,a.leaf_type FROM features f LEFT JOIN forest_attributes a ON a.feature_id=f.id ORDER BY f.id"
                    ).fetchall(),
                )
                self.assertEqual(
                    4,
                    connection.execute("SELECT count(*) FROM feature_index").fetchone()[
                        0
                    ],
                )
                self.assertEqual(
                    [], connection.execute("PRAGMA foreign_key_check").fetchall()
                )
