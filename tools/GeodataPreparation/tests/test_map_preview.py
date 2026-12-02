import io
import sqlite3
import unittest

from PIL import Image
from shapely.geometry import Polygon

from tools.GeodataPreparation.map_preview import prepare_map_preview


class MapPreviewTests(unittest.TestCase):
    def test_preview_covers_source_and_preserves_a_lake_island(self):
        bounds = (26, 53, 27, 54)
        with sqlite3.connect(":memory:") as db:
            db.executescript("""
                CREATE TABLE features(id INTEGER PRIMARY KEY,kind TEXT,name TEXT);
                CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
                CREATE TABLE display_features(id INTEGER PRIMARY KEY,kind TEXT,name TEXT,lod INTEGER,wkb BLOB);
                CREATE VIRTUAL TABLE display_index USING rtree(id,minx,maxx,miny,maxy);
                INSERT INTO features VALUES(3,'Settlement','Город');
                INSERT INTO feature_index VALUES(3,26,27,53,54);
                """)
            water = Polygon(
                [(26, 53), (27, 53), (27, 54), (26, 54)],
                holes=[[(26.4, 53.4), (26.6, 53.4), (26.6, 53.6), (26.4, 53.6)]],
            )
            for lod in (0, 1):
                db.execute(
                    "INSERT INTO display_features VALUES(?,'Lake','',?,?)",
                    (lod + 1, lod, water.wkb),
                )
                db.execute(
                    "INSERT INTO display_index VALUES(?,26,27,53,54)", (lod + 1,)
                )
            prepare_map_preview(db, bounds)
            # --finalize-only can retry against the already populated country database.
            prepare_map_preview(db, bounds)
            png = db.execute("SELECT png FROM map_overview").fetchone()[0]
            with Image.open(io.BytesIO(png)) as image:
                w, h = image.size
                self.assertNotEqual(
                    image.getpixel((w // 2, h // 2)), image.getpixel((w // 4, h // 4))
                )
            self.assertEqual(
                [(-3,)], db.execute("SELECT id FROM settlement_index").fetchall()
            )
            self.assertGreater(
                db.execute("SELECT count(*) FROM regional_previews").fetchone()[0], 0
            )
