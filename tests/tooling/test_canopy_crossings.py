"""The measured waypoint requires both a bridge and a dense forest distance."""

import unittest

from tools.verify_offline_demo import crossing_matches


class CanopyCrossingTests(unittest.TestCase):
    def setUp(self):
        self.points = [
            {"Latitude": 53.920114, "Longitude": 27.914711},
            {"Latitude": 53.920216, "Longitude": 27.915262},
        ]
        self.blocked = {
            "status": "invalid_input",
            "alternatives": [],
            "error": {
                "reason": "BlockedTerrain",
                "terrainKind": "DenseForest",
                "searchWasIncomplete": False,
            },
        }
        self.bridge = {
            "status": "success",
            "alternatives": [
                {
                    "geometry": self.points,
                    "metrics": {
                        "ApprovedWaterCrossings": 0,
                        "PotentialBridgeCrossings": 1,
                    },
                    "underpassPassages": [],
                }
            ],
        }

    def test_measured_waypoint_requires_bridge_and_dense_subset(self):
        self.assertFalse(
            crossing_matches(self.blocked, self.points, "bridge", dense_waypoint=True)
        )
        self.assertFalse(
            crossing_matches(self.bridge, self.points, "bridge", dense_waypoint=True)
        )
        metrics = self.bridge["alternatives"][0]["metrics"]
        metrics.update(LengthMetres=40, ForestMetres=20, DenseForestMetres=15)
        self.assertTrue(
            crossing_matches(self.bridge, self.points, "bridge", dense_waypoint=True)
        )
        for distance in (0, -1, 21):
            metrics["DenseForestMetres"] = distance
            self.assertFalse(
                crossing_matches(
                    self.bridge, self.points, "bridge", dense_waypoint=True
                )
            )
        metrics.update(DenseForestMetres=15, PotentialBridgeCrossings=0)
        self.assertFalse(
            crossing_matches(self.bridge, self.points, "bridge", dense_waypoint=True)
        )

    def test_plain_osm_keeps_the_successful_bridge_requirement(self):
        self.assertTrue(crossing_matches(self.bridge, self.points, "bridge"))
        self.assertFalse(crossing_matches(self.blocked, self.points, "bridge"))

    def test_unfinished_search_cannot_impersonate_a_measured_route(self):
        self.blocked["error"]["searchWasIncomplete"] = True
        self.assertFalse(
            crossing_matches(self.blocked, self.points, "bridge", dense_waypoint=True)
        )

    def test_unrelated_barrier_is_not_the_expected_canopy_result(self):
        self.blocked["error"]["terrainKind"] = "Building"
        self.assertFalse(
            crossing_matches(self.blocked, self.points, "bridge", dense_waypoint=True)
        )

    def test_dense_rejection_does_not_replace_underpass_acceptance(self):
        self.assertFalse(crossing_matches(self.blocked, self.points, "underpass"))
