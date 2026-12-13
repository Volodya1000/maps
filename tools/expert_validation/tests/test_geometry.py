"""Synthetic polylines with independently known WGS84 lengths and deviations."""

import json
import math
import unittest

from tools.expert_validation.geometry import compare_routes, length_metres


def equator(metres):
    return math.degrees(metres / 6_378_137), 0.0


class GeometryTests(unittest.TestCase):
    def test_wgs84_length_handles_equator_meridian_dateline_and_antipodes(self):
        self.assertAlmostEqual(length_metres([(0, 0), (1, 0)]), 111_319.4908, places=3)
        self.assertAlmostEqual(length_metres([(0, 0), (0, 1)]), 110_574.3886, places=3)
        self.assertAlmostEqual(
            length_metres([(179.5, 0), (-179.5, 0)]), 111_319.4908, places=3
        )
        self.assertAlmostEqual(
            length_metres([(0, 0), (180, 0)]), 20_003_931.4586, places=3
        )
        for points in ([], [(14, 2)], [(14, 2), (14, 2)]):
            self.assertEqual(length_metres(points), 0.0)

    def test_distributions_and_overlap_use_length_and_direction(self):
        expert = [equator(metre) for metre in [0, 2, 8, 20, 21, 22, 23, 24, 200]]
        automatic = [equator(0), equator(100)]
        result = compare_routes(expert, automatic, sample_step_m=1)
        json.dumps(result, allow_nan=False)
        self.assertAlmostEqual(result["expert_length_m"], 200, places=6)
        self.assertAlmostEqual(result["automatic_length_m"], 100, places=6)
        self.assertAlmostEqual(result["absolute_length_difference_m"], 100, places=6)
        self.assertAlmostEqual(result["relative_length_difference"], 0.5, places=6)
        self.assertAlmostEqual(result["hausdorff_m"], 100, places=6)
        self.assertAlmostEqual(result["frechet_m"], 100, places=6)
        outward = result["expert_to_automatic"]
        for key, expected in [
            ("mean_m", 25),
            ("median_m", 0),
            ("p95_m", 90),
            ("max_m", 100),
        ]:
            self.assertAlmostEqual(outward[key], expected, delta=1)
        self.assertEqual(set(outward["overlap_fraction"]), {"10", "25", "50"})
        for threshold, fraction in [("10", 0.55), ("25", 0.625), ("50", 0.75)]:
            self.assertAlmostEqual(
                outward["overlap_fraction"][threshold], fraction, delta=0.006
            )
        inward = result["automatic_to_expert"]
        self.assertAlmostEqual(inward["max_m"], 0.0, places=6)
        self.assertEqual(inward["overlap_fraction"], {"10": 1, "25": 1, "50": 1})

    def test_reverse_traversal_affects_frechet_at_the_dateline(self):
        expert = [(179.99, 60), (-179.99, 60)]
        reverse = expert[::-1]
        result = compare_routes(expert, reverse)
        self.assertAlmostEqual(result["hausdorff_m"], 0, places=6)
        self.assertAlmostEqual(result["frechet_m"], 1116.0, delta=1)
        self.assertLess(result["projection"]["max_radius_m"], 600)

    def test_shared_endpoints_do_not_hide_an_interior_detour(self):
        direct = [equator(0), equator(200)]
        detour = [direct[0], (equator(100)[0], 0.0009), direct[1]]
        result = compare_routes(direct, detour, sample_step_m=1)
        self.assertAlmostEqual(result["expert_to_automatic"]["max_m"], 70.6, delta=1)
        self.assertAlmostEqual(result["automatic_to_expert"]["max_m"], 99.5, delta=1)
        self.assertAlmostEqual(result["frechet_m"], 99.5, delta=1)
        self.assertAlmostEqual(result["hausdorff_m"], 99.5, delta=1)

    def test_zero_length_reference_has_defined_distances_and_undefined_ratio(self):
        result = compare_routes([equator(0)] * 3, [equator(100)])
        self.assertEqual(result["absolute_length_difference_m"], 0)
        self.assertIsNone(result["relative_length_difference"])
        self.assertAlmostEqual(result["frechet_m"], 100, places=6)
        for direction in ["expert_to_automatic", "automatic_to_expert"]:
            self.assertAlmostEqual(result[direction]["mean_m"], 100, places=6)
            self.assertEqual(result[direction]["overlap_fraction"]["50"], 0)
        json.dumps(result, allow_nan=False)
        point_and_line = compare_routes([equator(0)], [equator(0), equator(100)])
        self.assertAlmostEqual(point_and_line["frechet_m"], 100, places=6)
        self.assertAlmostEqual(
            point_and_line["expert_to_automatic"]["mean_m"], 0, places=6
        )

    def test_reports_actual_sampling_when_the_budget_coarsens_a_long_route(self):
        result = compare_routes(
            [equator(0), equator(700)],
            [equator(0), equator(200)],
            sample_step_m=0.01,
            max_samples=8,
        )
        for direction, expected_step in [("expert", 100), ("automatic", 200 / 7)]:
            sampling = result["sampling"][direction]
            self.assertEqual(sampling["intervals"], 7)
            self.assertAlmostEqual(sampling["actual_step_m"], expected_step, places=6)

    def test_rejects_missing_geometry_invalid_settings_and_invalid_coordinates(self):
        line = [(0, 0), (0, 1)]
        for first, second, options in [
            ([], line, {}),
            (line, [], {}),
            (line, line, {"sample_step_m": 0}),
            (line, line, {"sample_step_m": math.nan}),
            (line, line, {"max_samples": 1}),
            (line, line, {"max_samples": 1_000_000}),
            ([(180.1, 0)], line, {}),
            (line, [(0, math.inf)], {}),
        ]:
            with (
                self.subTest(first=first, second=second, options=options),
                self.assertRaises(ValueError),
            ):
                compare_routes(first, second, **options)
        with self.assertRaises(ValueError):
            length_metres([(0, 91)])
