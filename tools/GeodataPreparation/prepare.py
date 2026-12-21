#!/usr/bin/env python3
"""Build a bounded, real OSM package. Network is used only with --download.
Unknown terrain remains unknown. No synthetic objects, terrain or crossings are inserted.
"""

import argparse
import gzip
import hashlib
import json
import math
import os
import sqlite3
import urllib.request
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path

from address_index import AddressImport, create_index, finalize_index, index_version
from feature_classification import (
    APPROVED_CROSSING_KIND,
    GAS_CROSSING_KIND,
    classify,
    is_surface_trail,
)
from forest_attributes import add_forest_attributes, create_forest_attributes
from map_trails import add_map_trail, create_map_trails
from pipeline_crossings import pipeline_road_candidates
from road_attributes import create_table as create_road_attributes
from road_attributes import store as store_road_attributes
from shapely import make_valid, wkb
from shapely.geometry import LineString, Polygon, box, shape
from shapely.ops import polygonize, transform, unary_union

# Mean meridional metres per degree = IUGG mean Earth radius (6_371_008.8 m) * pi / 180.
# Rounded to the same value used by existing prepared fixtures; see Domain/Geography.cs.
METRES_PER_DEGREE = 111195.0802335


def tags(element):
    return {t.attrib["k"]: t.attrib["v"] for t in element.findall("tag")}


def fetch(url):
    req = urllib.request.Request(
        url,
        headers={
            "User-Agent": "CableRoutePlanner-data-preparation/0.1 (offline engineering research)"
        },
    )
    with urllib.request.urlopen(req, timeout=120) as response:
        return response.read()


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--osm", type=Path, required=True)
    ap.add_argument(
        "--bounds", nargs=4, type=float, required=True, metavar=("W", "S", "E", "N")
    )
    ap.add_argument("--output", type=Path, required=True)
    ap.add_argument("--download", action="store_true")
    ap.add_argument(
        "--expected-sha256", help="Required when rebuilding from an existing source"
    )
    ap.add_argument(
        "--crossings",
        type=Path,
        help="Reviewed GeoJSON polygons with nonempty approval_id properties",
    )
    args = ap.parse_args()
    source_url = "https://api.openstreetmap.org/api/0.6/map?bbox=" + ",".join(
        map(str, args.bounds)
    )
    if args.download:
        raw = fetch(source_url)
        args.osm.parent.mkdir(parents=True, exist_ok=True)
        if args.osm.suffix == ".gz":
            with args.osm.open("wb") as f:
                f.write(gzip.compress(raw, mtime=0))
        else:
            args.osm.write_bytes(raw)
    source_bytes = args.osm.read_bytes()
    source_hash = hashlib.sha256(source_bytes).hexdigest()
    if not args.download and not args.expected_sha256:
        ap.error("--expected-sha256 is required for existing source data")
    if args.expected_sha256 and args.expected_sha256.lower() != source_hash:
        ap.error("Source checksum mismatch")
    raw = gzip.decompress(source_bytes) if args.osm.suffix == ".gz" else source_bytes
    root = ET.fromstring(raw)
    source_tags = {
        f"{element.tag}/{element.attrib['id']}": tags(element)
        for element in root
        if element.tag in ("way", "relation")
    }
    nodes = {
        e.attrib["id"]: (float(e.attrib["lon"]), float(e.attrib["lat"]))
        for e in root.findall("node")
    }
    ways = {e.attrib["id"]: e for e in root.findall("way")}

    def coords(way):
        refs = [n.attrib["ref"] for n in way.findall("nd")]
        if not all(n in nodes for n in refs):
            raise ValueError("Missing way nodes")
        return [nodes[n] for n in refs]

    extent = box(*args.bounds)
    center_lat = (args.bounds[1] + args.bounds[3]) / 2
    sx = METRES_PER_DEGREE * math.cos(math.radians(center_lat))
    sy = METRES_PER_DEGREE

    def buffer_metres(g, metres):
        local = transform(lambda x, y, z=None: (x * sx, y * sy), g)
        return transform(lambda x, y, z=None: (x / sx, y / sy), local.buffer(metres))

    features = []
    consumed = set()
    for relation in root.findall("relation"):
        t = tags(relation)
        kind = classify(t)
        if t.get("type") != "multipolygon" or not kind or kind.startswith("Railway"):
            continue
        members = [m for m in relation.findall("member") if m.attrib["type"] == "way"]
        if any(m.attrib["ref"] not in ways for m in members):
            # Incomplete obstacles must never silently disappear from a planning package.
            raise ValueError(
                f"Incomplete {kind} relation {relation.attrib['id']}; download relation/full and merge before rebuilding"
            )
        outer = [
            LineString(coords(ways[m.attrib["ref"]]))
            for m in members
            if m.attrib.get("role") in ("outer", "")
        ]
        inner = [
            LineString(coords(ways[m.attrib["ref"]]))
            for m in members
            if m.attrib.get("role") == "inner"
        ]
        polygons = list(polygonize(unary_union(outer)))
        if not polygons:
            raise ValueError("Unclosed multipolygon " + relation.attrib["id"])
        g = unary_union(polygons)
        if inner:
            g = g.difference(unary_union(list(polygonize(unary_union(inner)))))
        features.append(
            (
                kind,
                make_valid(g),
                t.get("name", ""),
                None,
                "relation/" + relation.attrib["id"],
            )
        )
        consumed.update(m.attrib["ref"] for m in members)
    for way_id, way in ways.items():
        if way_id in consumed:
            continue
        t = tags(way)
        kind = classify(t)
        if not kind:
            continue
        c = coords(way)
        if len(c) < 2:
            continue
        if (
            kind in ("Marsh", "Lake", "Forest", "Field", "Building")
            or kind == "River"
            and t.get("waterway") is None
        ):
            if c[0] != c[-1] or len(c) < 4:
                raise ValueError(f"Unclosed area way/{way_id}")
            g = make_valid(Polygon(c))
        else:
            g = LineString(c)
            if kind == "River":
                try:
                    width = max(6, float(t.get("width", "12")))
                except ValueError:
                    width = 12
                g = buffer_metres(g, width / 2)
            if kind == "Clearing":
                g = buffer_metres(g, 4)
        features.append((kind, g, t.get("name", ""), None, "way/" + way_id))
    if args.crossings:
        for f in json.loads(args.crossings.read_text())["features"]:
            approval = f["properties"].get("approval_id", "").strip()
            g = shape(f["geometry"])
            if (
                not approval
                or g.geom_type not in ("Polygon", "MultiPolygon")
                or not g.is_valid
            ):
                raise ValueError("Crossings require valid polygons and an approval_id")
            features.append(
                (
                    APPROVED_CROSSING_KIND,
                    g,
                    f["properties"].get("name", ""),
                    approval,
                    "reviewed",
                )
            )
    args.output.mkdir(parents=True, exist_ok=True)
    db = args.output / "geodata.sqlite"
    if db.exists():
        db.unlink()
    con = sqlite3.connect(db)
    con.executescript("""CREATE TABLE features(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, wkb BLOB NOT NULL,
        name TEXT NOT NULL, approval_id TEXT, source_id TEXT NOT NULL);
        CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);""")
    create_road_attributes(con)
    create_forest_attributes(con)
    create_map_trails(con)
    for way_id, way in ways.items():
        if is_surface_trail(source_tags["way/" + way_id]):
            points = coords(way)
            if len(points) >= 2:
                add_map_trail(con, int(way_id), LineString(points).intersection(extent))
    counts = Counter()
    for kind, g, name, approval, source_id in features:
        if not g.intersects(extent):
            continue
        g = make_valid(g.intersection(extent))
        if g.is_empty:
            continue
        if not g.is_valid:
            raise ValueError("Invalid geometry: " + source_id)
        cur = con.execute(
            "INSERT INTO features(kind,wkb,name,approval_id,source_id) VALUES(?,?,?,?,?)",
            (kind, wkb.dumps(g), name, approval, source_id),
        )
        source_way = (
            ways.get(source_id.removeprefix("way/"))
            if source_id.startswith("way/")
            else None
        )
        if source_way is not None:
            store_road_attributes(con, cur.lastrowid, kind, source_id, tags(source_way))
        west, south, east, north = g.bounds
        add_forest_attributes(con, cur.lastrowid, kind, source_tags.get(source_id, {}))
        con.execute(
            "INSERT INTO feature_index VALUES(?,?,?,?,?)",
            (cur.lastrowid, west, east, south, north),
        )
        counts[kind] += 1
    for geometry, source in pipeline_road_candidates(con):
        raw = wkb.dumps(geometry)
        row = con.execute(
            "INSERT INTO features(kind,wkb,name,source_id) VALUES(?,?,?,?)",
            (GAS_CROSSING_KIND, raw, "Газопровод над дорогой", source),
        ).lastrowid
        west, south, east, north = geometry.bounds
        con.execute(
            "INSERT INTO feature_index VALUES(?,?,?,?,?)",
            (row, west, east, south, north),
        )
        counts[GAS_CROSSING_KIND] += 1
    create_index(con)
    address_import = AddressImport(con, extent)
    address_import.apply_bounded_xml(root)
    finalize_index(con)
    search_version = index_version(con)
    con.commit()
    con.execute("VACUUM")
    con.close()
    manifest = dict(
        schema_version=1,
        road_attributes_version=1,
        forest_attributes_version=1,
        region_id="minsk-drozdy-novinki",
        coordinate_system="EPSG:4326",
        bounds=args.bounds,
        database_sha256=hashlib.sha256(db.read_bytes()).hexdigest(),
        attribution="© OpenStreetMap contributors · ODbL 1.0",
        status="OSM-only preliminary package. DEM and ESA WorldCover absent. Survey required.",
        sources=[
            dict(
                name="OpenStreetMap",
                url=source_url,
                sha256=source_hash,
                license="ODbL-1.0",
                license_url="https://www.openstreetmap.org/copyright",
                snapshot_timestamp=root.attrib.get("timestamp")
                or (
                    root.find("meta").attrib.get("osm_base")
                    if root.find("meta") is not None
                    else None
                ),
            )
        ],
        artifacts=["base-map-vectors", "obstacles", "spatial-index"],
        feature_counts=dict(sorted(counts.items())),
        terrain=False,
        worldcover=False,
        approved_crossings=counts["ApprovedCrossing"],
        limitations=[
            "No construction authorization inferred from OSM bridge tags",
            "Unmapped obstacles remain unknown",
            "Line waterways use tagged width or conservative 12 m default",
            "No elevation or landcover completeness claim",
        ],
    )
    if search_version is not None:
        manifest["search_index_version"] = search_version
    (args.output / "manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    print(json.dumps(dict(counts), ensure_ascii=False), flush=True)


def finish_import():
    # pyosmium/libosmium may leave its native reader thread alive after all work
    # is complete on Windows. Every database and archive stream is closed here;
    # terminate before libosmium's affected DLL finalization path. os._exit()
    # still calls ExitProcess on Windows and can wait in that same path.
    if os.name == "nt":
        import ctypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.GetCurrentProcess.restype = ctypes.c_void_p
        kernel32.TerminateProcess.argtypes = [ctypes.c_void_p, ctypes.c_uint]
        kernel32.TerminateProcess.restype = ctypes.c_int
        kernel32.TerminateProcess(kernel32.GetCurrentProcess(), 0)
        raise OSError(ctypes.get_last_error(), "TerminateProcess failed")


if __name__ == "__main__":
    main()
    finish_import()
