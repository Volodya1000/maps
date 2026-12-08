"""Benchmark evidence must distinguish streaming hashing and actual read-back."""

import unittest

from tools.benchmark_first_install import stages


class FirstInstallBenchmarkTests(unittest.TestCase):
    def test_baseline_extract_time_uses_observed_progress_boundaries(self):
        result = stages(
            "CRP_STARTUP_PROGRESS elapsedMs=12.5 Распаковка карты. Первый запуск\n"
            "CRP_STARTUP_PROGRESS elapsedMs=142.75 Проверка пакета карты…\n"
            "CRP_GEODATA_VALIDATION stage=sha256 elapsedMs=24\n"
            "CRP_GEODATA_VALIDATION stage=sqlite-integrity elapsedMs=35\n",
            baseline=True,
        )
        self.assertEqual(130.25, result["extract-write"])
        self.assertEqual(24, result["sha256"])
        self.assertEqual(35, result["sqlite-integrity"])

    def test_optimized_measurement_requires_streaming_without_readback(self):
        log = (
            "CRP_GEODATA_VALIDATION stage=stream-sha256 elapsedMs=12.125\n"
            "CRP_GEODATA_VALIDATION stage=extract-write-sha256 elapsedMs=120.5\n"
            "CRP_GEODATA_VALIDATION stage=sqlite-integrity source=build-verified elapsedMs=0\n"
        )
        result = stages(log, baseline=False)
        self.assertEqual(12.125, result["stream-sha256"])
        self.assertEqual(0, result["sqlite-integrity"])
        with self.assertRaises(ValueError):
            stages(log + "stage=sha256 elapsedMs=1\n", baseline=False)
        with self.assertRaises(ValueError):
            stages("", baseline=False)
        with self.assertRaises(ValueError):
            stages(log.replace(" source=build-verified", ""), baseline=False)
