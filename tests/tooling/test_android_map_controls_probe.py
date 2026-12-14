"""Keep Android capture startup tolerant of an Activity with no window yet."""

import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from unittest.mock import call, patch

from tools import android_map_controls_probe as probe


class AndroidMapControlsProbeTests(unittest.TestCase):
    def test_waits_for_control_after_transient_missing_root(self):
        root = ET.Element("hierarchy")
        expected = ET.SubElement(root, "node", {"content-desc": probe.MODE})
        with (
            patch.object(probe, "tree", side_effect=[None, root]),
            patch.object(probe.time, "sleep"),
        ):
            self.assertIs(expected, probe.wait_for(Path("unused"), probe.MODE))

    def test_missing_root_never_becomes_a_successful_capture(self):
        with (
            patch.object(probe, "tree", return_value=None),
            patch.object(probe.time, "sleep"),
        ):
            with self.assertRaises(ValueError):
                probe.wait_for(Path("unused"), probe.MODE)
            with self.assertRaises(ValueError):
                probe.capture(Path("unused"), "not-captured", False, True)

    def test_missing_dump_is_retried_without_reading_stale_geometry(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory)
            with (
                patch.object(probe, "adb"),
                patch.object(
                    probe.subprocess,
                    "run",
                    return_value=subprocess.CompletedProcess([], 1, "", "not ready"),
                ),
            ):
                self.assertIsNone(probe.tree(output))
            with (
                patch.object(probe, "adb"),
                patch.object(
                    probe.subprocess,
                    "run",
                    return_value=subprocess.CompletedProcess(
                        [],
                        0,
                        '<hierarchy><node content-desc="ready" /></hierarchy>',
                        "",
                    ),
                ),
            ):
                root = probe.tree(output)
                self.assertIsNotNone(root)
                self.assertIsNotNone(probe.find(root, "ready"))
            self.assertTrue((output / "last-accessibility.xml").is_file())

    def test_enables_gps_by_tapping_switch_track_and_checks_result(self):
        before = ET.Element(
            "node",
            {
                "text": probe.LOCATION_SETTING,
                "checked": "false",
                "bounds": "[28,200][300,255]",
            },
        )
        ready = ET.Element("hierarchy")
        ET.SubElement(
            ready, "node", {"text": probe.LOCATION_SETTING, "checked": "true"}
        )
        with tempfile.TemporaryDirectory() as directory:
            with (
                patch.object(probe, "wait_for", return_value=before),
                patch.object(probe, "tree", side_effect=[None, ready]),
                patch.object(probe.time, "sleep"),
                patch.object(probe, "adb") as device,
            ):
                probe.enable_location(Path(directory))
                self.assertIn(
                    call("shell", "input", "tap", "48", "239"), device.mock_calls
                )
            self.assertTrue((Path(directory) / "gps-setting.xml").is_file())

    def test_does_not_report_gps_enabled_when_switch_stays_unchecked(self):
        root = ET.Element("hierarchy")
        setting = ET.SubElement(
            root,
            "node",
            {
                "text": probe.LOCATION_SETTING,
                "checked": "false",
                "bounds": "[28,200][300,255]",
            },
        )
        with tempfile.TemporaryDirectory() as directory:
            with (
                patch.object(probe, "wait_for", return_value=setting),
                patch.object(probe, "tree", return_value=root),
                patch.object(probe.time, "sleep"),
                patch.object(probe, "adb"),
            ):
                with self.assertRaises(ValueError):
                    probe.enable_location(Path(directory))

    def test_keeps_already_enabled_gps_without_toggling_it_off(self):
        root = ET.Element("hierarchy")
        setting = ET.SubElement(
            root, "node", {"text": probe.LOCATION_SETTING, "checked": "true"}
        )
        with tempfile.TemporaryDirectory() as directory:
            with (
                patch.object(probe, "wait_for", return_value=setting),
                patch.object(probe, "tree", return_value=root),
                patch.object(probe, "adb") as device,
            ):
                probe.enable_location(Path(directory))
                device.assert_not_called()
