"""The fixed-control run preserves comparable figures without interpreting route names as paths."""

import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image, ImageChops

from tools.expert_validation import synthetic
from tools.expert_validation.report import create_synthetic_report


class ReportMapsTests(unittest.TestCase):
    def test_all_panels_share_map_registration_and_only_distinct_pairs_get_a_zoom(self):
        search = {
            "status": "success",
            "elapsedMilliseconds": 1,
            "wallMilliseconds": 2,
            "peakWorkingSetBytes": 100,
            "error": None,
            "alternatives": [
                {
                    "ordinal": 1,
                    "name": "../../untrusted/name",
                    "points": synthetic.REFERENCES["north"],
                    "endpointMatch": True,
                    "intersectsObstacle": False,
                }
            ],
        }
        identity = dict.fromkeys(
            ("binaryCommit", "checkoutSha", "verifyDllSha256", "databaseSha256"),
            "synthetic",
        )
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            binary = root / "dummy.dll"
            binary.touch()
            with (
                patch.object(synthetic, "_production_search", return_value=search),
                patch.object(synthetic, "_provenance", return_value=identity),
            ):
                create_synthetic_report(root, binary)

            (run,) = root.glob("synthetic-*/")
            directory = run / "maps"
            self.assertEqual(
                {p.relative_to(run).as_posix() for p in run.rglob("*.png")},
                {
                    "maps/reference-1.png",
                    "maps/reference-2.png",
                    "maps/references.png",
                    "maps/automatic.png",
                    "maps/combined.png",
                    "maps/reference-1-alternative-1.png",
                    "maps/reference-2-alternative-1.png",
                    "maps/reference-2-alternative-1-zoom.png",
                },
            )
            buildings = {}
            for path in directory.glob("*.png"):
                with Image.open(path) as raster:
                    # The only filled map object in this fixture is the central building.
                    frame = raster.convert("RGB").crop((0, 80, raster.width, 790))
                    counts = sorted(
                        frame.getcolors(frame.width * frame.height), reverse=True
                    )
                    ink = counts[1][
                        1
                    ]  # The building occupies more pixels than any line.
                    mask = ImageChops.difference(
                        frame, Image.new("RGB", frame.size, ink)
                    ).convert("L")
                    bounds = mask.point(
                        lambda pixel: 255 if pixel == 0 else 0
                    ).getbbox()
                    self.assertGreater(bounds[2] - bounds[0], 100)
                    self.assertLess(bounds[2] - bounds[0], frame.width // 2)
                    buildings[path.stem] = bounds
            detail = buildings.pop("reference-2-alternative-1-zoom")
            self.assertEqual(1, len(set(buildings.values())))
            overview = buildings["combined"]
            self.assertGreater(detail[2] - detail[0], overview[2] - overview[0])
