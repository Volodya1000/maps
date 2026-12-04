"""Fail-closed evidence handling for the isolated emulator acceptance route."""

import copy
import unittest

from tools.AndroidSearchFixture.run import validate_proof


class FixtureEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.contract = {
            "appSourceSha": "a" * 40,
            "appId": "by.cablerouteplanner.fixture.search79",
            "databaseSha256": "b" * 64,
            "query": "Fixtureville Birch Street 8A",
            "sourceId": "way/20",
        }
        self.proof = {
            "success": True,
            "appSourceSha": "a" * 40,
            "appId": self.contract["appId"],
            "installedDatabaseSha256": "b" * 64,
            "query": self.contract["query"],
            "sourceId": "way/20",
            "beforeStateSha256": "c" * 64,
            "afterStateSha256": "c" * 64,
            "waypointCount": 2,
            "routeCount": 1,
            "productionAcceptance": False,
            "searchMetadata": {
                "version": "1",
                "own_name_tokens": "1",
                "house_number_tokens": "1",
            },
            "focus": {"highlightedCoordinates": 6, "Width": 412, "Height": 860},
        }

    def test_accepts_complete_pinned_positive_emulator_proof(self):
        validate_proof(self.proof, self.contract)

    def test_rejects_startup_only_missing_or_wrong_installed_database(self):
        for field in ("sourceId", "installedDatabaseSha256", "appSourceSha", "query"):
            with self.subTest(field=field):
                value = copy.deepcopy(self.proof)
                value[field] = "wrong"
                with self.assertRaises(ValueError):
                    validate_proof(value, self.contract)

    def test_rejects_route_mutation_absent_index_or_failed_probe(self):
        for changes in (
            {"afterStateSha256": "d" * 64},
            {"searchMetadata": {}},
            {"success": False},
            {"waypointCount": 3},
            {"routeCount": 0},
            {"productionAcceptance": True},
        ):
            with self.subTest(changes=changes):
                with self.assertRaises(ValueError):
                    validate_proof(self.proof | changes, self.contract)

    def test_rejects_missing_highlight_or_non_phone_viewport(self):
        for focus in (
            {"highlightedCoordinates": 0, "Width": 412, "Height": 860},
            {"highlightedCoordinates": 6, "Width": 860, "Height": 412},
        ):
            with self.subTest(focus=focus):
                with self.assertRaises(ValueError):
                    validate_proof(self.proof | {"focus": focus}, self.contract)


if __name__ == "__main__":
    unittest.main()
