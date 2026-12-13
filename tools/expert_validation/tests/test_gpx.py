"""Synthetic GPX structures only; the importer is a read-only operation."""

import tempfile
import unittest
from pathlib import Path

from tools.expert_validation.gpx import read_gpx


class GpxTests(unittest.TestCase):
    def test_segments_keep_their_source_and_order_without_connecting_gaps(self):
        source = """<gpx xmlns="http://www.topografix.com/GPX/1/1" xmlns:x="urn:x">
          <rte><name>first</name><rtept lat="20" lon="-14"/></rte>
          <trk><name>é 1</name><trkseg><trkpt lat="2" lon="3"/>
          <trkpt lat="2" lon="3"/><trkpt lat="3" lon="5"/></trkseg>
          <trkseg/><trkseg><trkpt lat="8" lon="-6"/></trkseg></trk>
          <trk/><rte><extensions><x:rtept lat="1" lon="2"/></extensions></rte>
          <wpt lat="0" lon="0"/><x:trk><x:trkseg/></x:trk>
        </gpx>"""
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "synthetic.gpx"
            path.write_text(source, encoding="utf-8")
            original = path.read_bytes()
            parts = read_gpx(path)
            self.assertEqual(original, path.read_bytes())
        self.assertEqual(
            [
                (
                    p.id,
                    p.source_id,
                    p.kind,
                    p.source_index,
                    p.segment_index,
                    p.name,
                    p.points,
                )
                for p in parts
            ],
            [
                ("rte-1", "rte-1", "rte", 1, None, "first", ((-14.0, 20.0),)),
                (
                    "trk-1-seg-1",
                    "trk-1",
                    "trkseg",
                    1,
                    1,
                    "é 1",
                    ((3.0, 2.0), (3.0, 2.0), (5.0, 3.0)),
                ),
                ("trk-1-seg-2", "trk-1", "trkseg", 1, 2, "é 1", ()),
                ("trk-1-seg-3", "trk-1", "trkseg", 1, 3, "é 1", ((-6.0, 8.0),)),
                ("trk-2", "trk-2", "trk", 2, None, None, ()),
                ("rte-2", "rte-2", "rte", 2, None, None, ()),
            ],
        )
        self.assertEqual({p.source_path for p in parts}, {path})

    def test_gpx10_and_unnamespaced_exports_are_read_in_lon_lat_order(self):
        for namespace in ("", ' xmlns="http://www.topografix.com/GPX/1/0"'):
            with (
                self.subTest(namespace=namespace),
                tempfile.TemporaryDirectory() as directory,
            ):
                path = Path(directory) / "unit.gpx"
                path.write_text(
                    f'<gpx{namespace}><rte><rtept lat="-3" lon="140"/></rte></gpx>'
                )
                self.assertEqual(read_gpx(path)[0].points, ((140.0, -3.0),))

    def test_invalid_input_never_silently_removes_a_point_and_connects_the_gap(self):
        for content in (
            "<other/>",
            '<gpx xmlns="urn:unrelated"/>',
            "<gpx>",
            '<gpx><rte><rtept lat="1"/></rte></gpx>',
            '<gpx><trk><trkseg><trkpt lat="91" lon="6"/></trkseg></trk></gpx>',
            '<gpx><rte><rtept lat="0" lon="-181"/></rte></gpx>',
            '<gpx><rte><rtept lat="NaN" lon="6"/></rte></gpx>',
        ):
            with (
                self.subTest(content=content),
                tempfile.TemporaryDirectory() as directory,
            ):
                path = Path(directory) / "invalid.gpx"
                path.write_text(content)
                with self.assertRaises(ValueError):
                    read_gpx(path)
