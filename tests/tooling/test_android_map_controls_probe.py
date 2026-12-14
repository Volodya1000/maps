"""Keep Android capture startup tolerant of an Activity with no window yet."""

import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from unittest.mock import patch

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
