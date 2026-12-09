"""Stream a verified Geofabrik OSM PBF into an offline SQLite/R-tree map and routing package.
Python and osmium run only while preparing distributable data, never in the application.
"""

import argparse
import gzip
import hashlib
import json
import math
import os
import shutil
import sqlite3
from collections import Counter
from pathlib import Path

import osmium
from address_index import AddressImport, create_index, finalize_index, index_version
from bridge_approaches import recover_bridge_approaches, reuse_bridge_package
from display_lod import include_in_display_lod
from feature_classification import (
    GAS_CROSSING_KIND,
    LINE_WATERWAYS,
    SETTLEMENT_KIND,
    classify,
)
from forest_attributes import add_forest_attributes, create_forest_attributes
from map_preview import prepare_map_preview
from pipeline_crossings import pipeline_road_candidates
from prepare import METRES_PER_DEGREE
from road_attributes import create_table as create_road_attributes
from road_attributes import store as store_road_attributes
from shapely import from_wkb, make_valid, to_wkb
from shapely.affinity import scale
from shapely.geometry import Point
from underpass import (
    create_staging,
    import_candidates,
    is_underpass,
    stage,
    stage_roof_perimeter,
)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pbf", type=Path, required=True)
    checksums = parser.add_mutually_exclusive_group(required=True)
    checksums.add_argument("--expected-sha256")
    checksums.add_argument("--expected-md5", help="Legacy local use; CI uses SHA-256")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument(
        "--compress",
        action="store_true",
        help="Create deterministic gzip asset for Android",
    )
    parser.add_argument("--audit-only", action="store_true")
    parser.add_argument("--finalize-only", action="store_true")
    parser.add_argument("--audit-report", type=Path)
    parser.add_argument(
        "--reuse-package-for-bridge-approaches",
        type=Path,
        help="Create a routing test package from a verified unpacked country database",
    )
    args = parser.parse_args()

    def digest(algorithm):
        h = hashlib.new(algorithm)
        with args.pbf.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                h.update(block)
        return h.hexdigest()

    algorithm = "sha256" if args.expected_sha256 else "md5"
    expected = args.expected_sha256 or args.expected_md5
    actual = digest(algorithm)
    if actual != expected.lower():
        raise ValueError(f"Geofabrik PBF {algorithm} checksum mismatch: {args.pbf}")
    if args.reuse_package_for_bridge_approaches:
        if (
            not args.expected_sha256
            or args.compress
            or args.audit_only
            or args.finalize_only
        ):
            parser.error(
                "Bridge recovery of a cached package requires SHA-256 and unpacked output"
            )
        count = reuse_bridge_package(
            args.reuse_package_for_bridge_approaches, args.output, args.pbf, actual
        )
        print(f"Recovered bridge approaches: {count}", flush=True)
        return
    args.output.mkdir(parents=True, exist_ok=True)
    db = args.output / "geodata.sqlite"
    if db.exists() and not args.finalize_only:
        db.unlink()
    connection = sqlite3.connect(":memory:" if args.audit_only else db)
    if not args.finalize_only:
        connection.executescript("""
        PRAGMA journal_mode=OFF;
        PRAGMA synchronous=OFF;
        PRAGMA cache_size=-65536;
        CREATE TABLE features(id INTEGER PRIMARY KEY,kind TEXT NOT NULL,wkb BLOB NOT NULL,
            name TEXT NOT NULL,approval_id TEXT,source_id TEXT NOT NULL);
        CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
        CREATE TABLE display_features(id INTEGER PRIMARY KEY,kind TEXT NOT NULL,wkb BLOB NOT NULL,
            name TEXT NOT NULL,lod INTEGER NOT NULL);
        CREATE VIRTUAL TABLE display_index USING rtree(id,minx,maxx,miny,maxy);
    """)
    if not args.finalize_only:
        create_road_attributes(connection)
        create_forest_attributes(connection)
        create_staging(connection)
        if not args.audit_only:
            create_index(connection)
    counts = Counter()
    errors = Counter()
    factory = osmium.geom.WKBFactory()

    def add(kind, geometry, tags, source):
        if geometry.is_empty:
            errors["empty_" + kind] += 1
            return
        if not geometry.is_valid:
            geometry = make_valid(geometry)
        name = tags.get("name:ru", tags.get("name", ""))
        west, south, east, north = geometry.bounds
        if args.audit_only:
            counts[kind] += 1
            return
        raw = to_wkb(geometry)
        row = connection.execute(
            "INSERT INTO features(kind,wkb,name,source_id) VALUES(?,?,?,?)",
            (kind, raw, name, source),
        ).lastrowid
        store_road_attributes(connection, row, kind, source, tags)
        add_forest_attributes(connection, row, kind, tags)
        connection.execute(
            "INSERT INTO feature_index VALUES(?,?,?,?,?)",
            (row, west, east, south, north),
        )
        counts[kind] += 1
        stage(connection, kind, geometry, tags, source, row)
        area = geometry.area
        for lod, tolerance in ((0, 0.003), (1, 0.0005), (2, 0.00005)):
            if not include_in_display_lod(kind, tags, area, lod):
                continue
            display = geometry.simplify(tolerance, preserve_topology=True)
            if display.is_empty:
                continue
            did = connection.execute(
                "INSERT INTO display_features(kind,wkb,name,lod) VALUES(?,?,?,?)",
                (kind, to_wkb(display), name, lod),
            ).lastrowid
            connection.execute(
                "INSERT INTO display_index VALUES(?,?,?,?,?)",
                (did, west, east, south, north),
            )
        if sum(counts.values()) % 10000 == 0:
            connection.commit()
            print(json.dumps(dict(counts)), flush=True)
        return row

    class Handler(AddressImport):
        def node(self, node):
            tags = dict(node.tags)
            if not args.audit_only:
                super().node(node, tags)
            if (
                tags.get("place") in ("city", "town", "village", "hamlet")
                and node.location.valid()
            ):
                add(
                    SETTLEMENT_KIND,
                    Point(node.location.lon, node.location.lat),
                    tags,
                    f"node/{node.id}",
                )

        def way(self, way):
            tags = dict(way.tags)
            if not args.audit_only:
                super().way(way, tags)
            kind = classify(tags)
            if (
                tags.get("highway") in ("footway", "path", "pedestrian", "steps")
                and tags.get("tunnel", "no") == "no"
                and tags.get("location") != "underground"
            ):
                connection.executemany(
                    "INSERT OR IGNORE INTO underpass_surface_nodes VALUES(?)",
                    ((node.ref,) for node in way.nodes),
                )
            if is_underpass(tags):
                geometry = from_wkb(bytes.fromhex(factory.create_linestring(way)))
                stage(connection, None, geometry, tags, f"way/{way.id}")
                connection.execute(
                    "INSERT OR REPLACE INTO underpass_source_nodes VALUES(?,?)",
                    (f"way/{way.id}", json.dumps([node.ref for node in way.nodes])),
                )
            # Areas are handled by osmium's multipolygon assembler, including closed ways and holes.
            if kind not in (
                "Road",
                "Railway",
                "RailwayBridge",
                "RailwayTunnel",
                "BridgeCandidate",
                "Clearing",
                "River",
                "OverheadGasPipeline",
            ):
                return
            if kind == "River" and tags.get("waterway") not in LINE_WATERWAYS:
                return
            try:
                geometry = from_wkb(bytes.fromhex(factory.create_linestring(way)))
                if kind in ("River", "Clearing"):
                    latitude = geometry.centroid.y
                    longitude_scale = METRES_PER_DEGREE * math.cos(
                        math.radians(latitude)
                    )
                    metres = scale(
                        geometry,
                        xfact=longitude_scale,
                        yfact=METRES_PER_DEGREE,
                        origin=(0, 0),
                    )
                    # OSM often lacks width. Conservative preparation assumptions:
                    # 12 m default / 6 m minimum for water, 4 m buffer for a clearing.
                    # These values are not surveyed widths or construction permissions.
                    try:
                        width = max(6, float(tags.get("width", "12")))
                    except ValueError:
                        width = 12
                    radius = width / 2 if kind == "River" else 4
                    geometry = scale(
                        metres.buffer(radius),
                        xfact=1 / longitude_scale,
                        yfact=1 / METRES_PER_DEGREE,
                        origin=(0, 0),
                    )
                add(kind, geometry, tags, f"way/{way.id}")
            except (RuntimeError, ValueError) as error:
                errors[kind + ":" + type(error).__name__] += 1

        def area(self, area):
            tags = dict(area.tags)
            if not args.audit_only:
                super().area(area, tags)
            kind = classify(tags)
            if kind is None or kind in (
                "Road",
                "Railway",
                "RailwayBridge",
                "RailwayTunnel",
                "BridgeCandidate",
                "Clearing",
                "OverheadGasPipeline",
            ):
                return
            try:
                geometry = from_wkb(bytes.fromhex(factory.create_multipolygon(area)))
                feature_id = add(
                    kind,
                    geometry,
                    tags,
                    ("way/" if area.from_way() else "relation/") + str(area.orig_id()),
                )
                if kind == "Building" and feature_id is not None:
                    stage_roof_perimeter(
                        connection,
                        tags,
                        feature_id,
                        (node.ref for ring in area.outer_rings() for node in ring),
                    )
            except (RuntimeError, ValueError) as error:
                errors[kind + ":" + type(error).__name__] += 1

    if not args.finalize_only:
        handler = Handler(connection)
        handler.apply_file(str(args.pbf), locations=True, idx="flex_mem")
        search_geometry_errors = handler.geometry_errors
        # pyosmium owns native worker resources. Release them before interpreter
        # shutdown, which can otherwise wait indefinitely on Windows.
        del handler
        if not args.audit_only:
            finalize_index(connection)
            if search_geometry_errors:
                errors["AddressSearchGeometry"] += search_geometry_errors
            import_candidates(connection, add)
            for geometry, source in pipeline_road_candidates(connection):
                add(
                    GAS_CROSSING_KIND,
                    geometry,
                    {"name": "Газопровод над дорогой"},
                    source,
                )
    else:
        counts.update(
            dict(connection.execute("SELECT kind,count(*) FROM features GROUP BY kind"))
        )
        if args.audit_report:
            audited = json.loads(args.audit_report.read_text())
            source_counts = {
                kind: count
                for kind, count in counts.items()
                if kind
                not in ("GasPipelineCrossingCandidate", "PedestrianUnderpassCandidate")
            }
            if source_counts != audited["feature_counts"]:
                raise ValueError("Independent audit feature counts differ")
            errors.update(audited["conversion_errors"])
    if not args.audit_only:
        count = recover_bridge_approaches(connection, args.pbf)
        if count:
            print(f"Recovered bridge approaches: {count}", flush=True)
    connection.commit()
    connection.execute(
        "CREATE INDEX IF NOT EXISTS display_lod ON display_features(lod)"
    )
    connection.execute("ANALYZE")
    connection.commit()
    reader = osmium.io.Reader(str(args.pbf))
    header = reader.header()
    boxes = [header.box()]
    bounds = [23.17, 51.25, 32.79, 56.18]
    if boxes:
        b = boxes[0]
        bounds = [
            b.bottom_left.lon,
            b.bottom_left.lat,
            b.top_right.lon,
            b.top_right.lat,
        ]
    reader.close()
    if not args.audit_only:
        prepare_map_preview(connection, bounds)
        connection.commit()
    search_version = index_version(connection)
    has_forest_attributes = (
        connection.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='forest_attributes'"
        ).fetchone()
        is not None
    )
    connection.close()
    h = hashlib.sha256()
    if not args.audit_only:
        with db.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                h.update(block)
    manifest = dict(
        schema_version=3,
        road_attributes_version=1,
        region_id="belarus",
        coordinate_system="EPSG:4326",
        bounds=bounds,
        database_sha256=h.hexdigest(),
        attribution="© OpenStreetMap contributors · ODbL 1.0 · Geofabrik",
        status="Belarus OSM offline package; construction approvals, DEM and ESA WorldCover absent.",
        sources=[
            dict(
                name="OpenStreetMap/Geofabrik",
                url="https://download.geofabrik.de/europe/belarus.html",
                source_file=args.pbf.name,
                md5=digest("md5"),
                sha256=digest("sha256"),
                license="ODbL-1.0",
                timestamp=header.get("osmosis_replication_timestamp"),
            )
        ],
        feature_counts=dict(counts),
        conversion_errors=dict(errors),
        terrain=False,
        worldcover=False,
        artifacts=[
            "base-map-vectors",
            "map-levels-of-detail",
            "obstacles",
            "routing-data",
            "spatial-index",
        ],
    )
    if search_version is not None:
        manifest["search_index_version"] = search_version
    if has_forest_attributes:
        manifest["forest_attributes_version"] = 1
    (args.output / "manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    if args.compress and not args.audit_only:
        with (
            db.open("rb") as source,
            (args.output / "geodata.sqlite.gz").open("wb") as target,
        ):
            with gzip.GzipFile(
                fileobj=target, mode="wb", compresslevel=6, mtime=0
            ) as compressed:
                shutil.copyfileobj(source, compressed, 1024 * 1024)
    print(json.dumps(manifest, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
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
