"""Only generated geometry and a synthetic subprocess boundary enter these tests."""

import hashlib
import json
import sqlite3
import subprocess
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

import shapely
from shapely.geometry import LineString

from tools.expert_validation import synthetic
from tools.expert_validation.gpx import read_gpx


def read_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


class FixedSyntheticStudyTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()

    def test_fixed_package_and_gpx_associate_two_distinct_control_lines_with_one_request(
        self,
    ):
        synthetic.create_fixture(self.root)
        package = self.root / "package"
        database = package / "geodata.sqlite"
        manifest = read_json(package / "manifest.json")
        self.assertEqual(
            hashlib.sha256(database.read_bytes()).hexdigest(),
            manifest["database_sha256"],
        )
        with closing(sqlite3.connect(database)) as connection:
            rows = connection.execute("select kind,wkb from features").fetchall()
        self.assertEqual(["Building"], [row[0] for row in rows])
        obstacle = shapely.from_wkb(rows[0][1])
        points = read_json(self.root / "scenario.json")["points"]
        endpoints = [(p["Longitude"], p["Latitude"]) for p in points]
        self.assertEqual([(-0.002, 0), (0.002, 0)], endpoints)
        self.assertTrue(LineString(endpoints).crosses(obstacle))
        north, south = read_gpx(self.root / "references.gpx")
        self.assertEqual(["trk-1-seg-1", "trk-2-seg-1"], [north.id, south.id])
        for part in (north, south):
            self.assertEqual(endpoints, [part.points[0], part.points[-1]])
            self.assertFalse(LineString(part.points).intersects(obstacle))
        self.assertGreater(north.points[1][1], 0)
        self.assertLess(south.points[1][1], 0)

    def test_all_candidates_are_compared_per_reference_and_endpoint_obstacle_checks_are_independent(
        self,
    ):
        verify = self.root / "CableRoutePlanner.Verify.dll"
        verify.touch()

        def verify_response(command, **kwargs):
            _, _, flag, _, scenario, result = command
            self.assertEqual("--crossing", flag)
            inputs = read_json(Path(scenario))
            self.assertEqual({"routingOptions", "points"}, set(inputs))
            start, end = inputs["points"]
            geometry = [
                [
                    start,
                    {"Longitude": -0.00083, "Latitude": -0.00082},
                    {"Longitude": 0.0009, "Latitude": -0.00082},
                    end,
                ],
                [
                    start,
                    {"Longitude": -0.0009, "Latitude": 0.00105},
                    {"Longitude": 0.00085, "Latitude": 0.00105},
                    end,
                ],
                [start, end],
                [end, start],
            ]
            Path(result).write_text(
                json.dumps(
                    {
                        "status": "success",
                        "error": None,
                        "alternatives": [
                            {"name": str(i), "geometry": p, "metrics": {}}
                            for i, p in enumerate(geometry)
                        ],
                        "elapsedMilliseconds": 5,
                        "peakWorkingSetBytes": 123,
                    }
                ),
                encoding="utf-8",
            )
            return subprocess.CompletedProcess(command, 0)

        with (
            patch.object(
                synthetic, "_provenance", return_value={"binaryCommit": "synthetic"}
            ),
            patch("subprocess.run", side_effect=verify_response),
        ):
            first = synthetic.run(verify, self.root)
            second = synthetic.run(verify, self.root)
        self.assertNotEqual(first, second)
        report = read_json(first / "report.json")
        search = report["search"]
        self.assertEqual("success", search["status"])
        self.assertEqual(5, search["elapsedMilliseconds"])
        north, south = report["references"]
        self.assertEqual(
            [2, 1], [north["bestAlternativeOrdinal"], south["bestAlternativeOrdinal"]]
        )
        for ref in (north, south):
            self.assertEqual([1, 2, 3, 4], [c["ordinal"] for c in ref["comparisons"]])
            self.assertAlmostEqual(
                0,
                ref["comparisons"][ref["bestAlternativeOrdinal"] - 1]["metrics"][
                    "hausdorff_m"
                ],
            )
        routes = search["alternatives"]
        self.assertEqual(
            ["south", "north"], [r["closestReferenceId"] for r in routes[:2]]
        )
        self.assertEqual(
            [False, False, True, True], [r["intersectsObstacle"] for r in routes]
        )
        self.assertEqual(
            [True, True, True, False], [r["endpointMatch"] for r in routes]
        )

    def test_timeout_with_partial_result_contains_no_candidates(self):
        verify = self.root / "CableRoutePlanner.Verify.dll"
        verify.touch()

        def timeout(command, **kwargs):
            Path(command[-1]).write_text('{"status":"success"}', encoding="utf-8")
            raise subprocess.TimeoutExpired(command, 1)

        with (
            patch.object(synthetic, "_provenance", return_value={}),
            patch("subprocess.run", side_effect=timeout),
        ):
            directory = synthetic.run(verify, self.root)
        report = read_json(directory / "report.json")
        self.assertFalse((directory / "result.json").exists())
        self.assertEqual("timeout", report["search"]["status"])
        self.assertEqual([], report["search"]["alternatives"])
        self.assertEqual(
            [None, None], [r["bestAlternativeOrdinal"] for r in report["references"]]
        )


if __name__ == "__main__":
    unittest.main()
