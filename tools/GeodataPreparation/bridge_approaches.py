"""Recover a routing-only water passage from mapped, shared bridge approaches."""

import json
import math
import shutil
import sqlite3
import tempfile
from collections import defaultdict
from pathlib import Path
from typing import NamedTuple

import osmium
from country_data import sha256
from feature_classification import LINE_WATERWAYS
from prepare import METRES_PER_DEGREE
from shapely import from_wkb, to_wkb
from shapely.affinity import scale, translate
from shapely.geometry import LineString, Point, Polygon
from shapely.ops import substring

_MIN_CROSSING_SINE = 0.5
_MIN_APPROACH_COSINE = 0.5
_MAX_APPROACH_METRES = 6
_DRY_BANK_CLEARANCE_METRES = 0.5
_MAX_APPROACH_NODES = 8
_CONTACT_TOLERANCE_METRES = 1e-6
_DIRECTION_TOLERANCE_RADIANS = 1e-9


class _PotentialBridge(NamedTuple):
    candidate_id: int
    bridge_way: int
    deck: LineString
    river_id: int
    river_way: int
    water: Polygon


def _nearby(connection, geometry):
    west, south, east, north = geometry.bounds
    for row_id, source, kind, wkb in connection.execute(
        """SELECT f.id,f.source_id,f.kind,f.wkb FROM feature_index i
        JOIN features f ON f.id=i.id
        WHERE i.minx<=? AND i.maxx>=? AND i.miny<=? AND i.maxy>=?
          AND f.kind IN ('River','Lake','Marsh','Building','Road')
        ORDER BY f.id""",
        (east, west, north, south),
    ):
        yield row_id, source, kind, from_wkb(wkb)


def _way_id(source):
    return int(source.removeprefix("way/")) if source.startswith("way/") else None


def _potential_bridges(connection):
    for candidate_id, source, wkb in connection.execute(
        "SELECT id,source_id,wkb FROM features WHERE kind='BridgeCandidate' "
        "AND approval_id IS NULL ORDER BY id"
    ):
        bridge_id = _way_id(source)
        if bridge_id is None:
            continue
        deck = from_wkb(wkb)
        if deck.geom_type != "LineString" or not deck.is_simple or deck.is_closed:
            continue
        waters = [
            (row_id, _way_id(source), kind, geometry)
            for row_id, source, kind, geometry in _nearby(connection, deck)
            if kind in ("River", "Lake") and geometry.intersects(deck)
        ]
        if len(waters) != 1:
            continue
        water_row, water_way, kind, water = waters[0]
        if (
            kind == "River"
            and water_way is not None
            and water.geom_type == "Polygon"
            and any(
                water.covers(Point(point))
                for point in (deck.coords[0], deck.coords[-1])
            )
        ):
            yield _PotentialBridge(
                candidate_id, bridge_id, deck, water_row, water_way, water
            )


def _bridge_and_river_nodes(pbf, bridges, rivers):
    bridge_nodes = {}
    river_nodes = {}
    for way in osmium.FileProcessor(pbf, osmium.osm.WAY).with_filter(
        osmium.filter.IdFilter(bridges | rivers)
    ):
        if len(way.nodes) < 2 or way.nodes[0].ref == way.nodes[-1].ref:
            continue
        if way.id in bridges and _bridge_deck(way.tags):
            bridge_nodes[way.id] = (way.nodes[0].ref, way.nodes[-1].ref)
        if (
            way.id in rivers
            and way.tags.get("waterway") in LINE_WATERWAYS
            and "width" not in way.tags
        ):
            river_nodes[way.id] = tuple(node.ref for node in way.nodes)
    return bridge_nodes, river_nodes


def _usable_highway(tags):
    return (
        tags.get("highway")
        not in {None, "proposed", "construction", "raceway", "platform", "ford"}
        and tags.get("tunnel", "no") == "no"
        and tags.get("ford", "no") == "no"
        and tags.get("access") not in ("no", "private")
    )


def _bridge_deck(tags):
    return (
        _usable_highway(tags)
        and tags.get("bridge") == "yes"
        and tags.get("layer", "0").removeprefix("+").isdecimal()
        and tags.get("location", "surface") in ("surface", "overground", "overhead")
    )


def _surface_approach(tags):
    return (
        _usable_highway(tags)
        and tags.get("bridge", "no") == "no"
        and tags.get("layer", "0") == "0"
        and tags.get("location", "surface") == "surface"
    )


def _linked_approaches(pbf, bridge_endpoints):
    approaches = defaultdict(list)
    for way in osmium.FileProcessor(pbf, osmium.osm.WAY).with_filter(
        osmium.filter.KeyFilter("highway")
    ):
        nodes = way.nodes
        if len(nodes) < 2:
            continue
        first, last = nodes[0].ref, nodes[-1].ref
        if first == last or (
            first not in bridge_endpoints and last not in bridge_endpoints
        ):
            continue
        if not _surface_approach(way.tags):
            continue
        for endpoint, start, step in ((first, 0, 1), (last, -1, -1)):
            if endpoint in bridge_endpoints:
                indices = range(
                    start, start + step * min(len(nodes), _MAX_APPROACH_NODES), step
                )
                approaches[endpoint].append(
                    (way.id, tuple(nodes[i].ref for i in indices))
                )
    return approaches


def _locations(pbf, refs):
    return {
        node.id: (node.location.lon, node.location.lat)
        for node in osmium.FileProcessor(pbf, osmium.osm.NODE).with_filter(
            osmium.filter.IdFilter(refs)
        )
    }


def _direction(first, second):
    dx, dy = second[0] - first[0], second[1] - first[1]
    length = math.hypot(dx, dy)
    return (dx / length, dy / length) if length > 0 else (0, 0)


def _local_rays(line, contact):
    station = line.project(contact)
    distance = 0.0
    before = None
    coords = list(line.coords)
    for index, point in enumerate(coords):
        if index:
            distance += math.dist(coords[index - 1], point)
        if distance < station - _CONTACT_TOLERANCE_METRES:
            before = point
        elif distance > station + _CONTACT_TOLERANCE_METRES:
            if before is None:
                return None
            return _direction(contact.coords[0], before), _direction(
                contact.coords[0], point
            )
    return None


def _crosses_channel(deck, channel):
    contact = deck.intersection(channel)
    if contact.geom_type != "Point" or contact.is_empty or not deck.crosses(channel):
        return False
    deck_rays = _local_rays(deck, contact)
    channel_rays = _local_rays(channel, contact)
    if deck_rays is None or channel_rays is None:
        return False
    # GEOS crosses can include an isolated touch at an interior bend. A true
    # crossing alternates the four local rays around the common point.
    angles = sorted(
        (math.atan2(y, x), owner)
        for owner, rays in enumerate((deck_rays, channel_rays))
        for x, y in rays
    )
    for (angle, owner), (next_angle, next_owner) in zip(
        angles, angles[1:] + angles[:1], strict=True
    ):
        if (
            owner == next_owner
            or (next_angle - angle) % math.tau <= _DIRECTION_TOLERANCE_RADIANS
        ):
            return False
    dx, dy = _direction(*deck_rays)
    rx, ry = _direction(*channel_rays)
    return abs(dx * ry - dy * rx) >= _MIN_CROSSING_SINE


def _bank_segment(approach, water, deck_end, deck_neighbour):
    if not approach.is_simple or approach.coords[0] != deck_end:
        return None
    dx, dy = _direction(deck_neighbour, deck_end)
    ax, ay = _direction(deck_end, approach.coords[1])
    if dx * ax + dy * ay < _MIN_APPROACH_COSINE:
        return None
    approach = substring(approach, 0, min(approach.length, _MAX_APPROACH_METRES))
    if approach.geom_type != "LineString":
        return None
    contact = approach.intersection(water)
    if contact.is_empty:
        distance = _DRY_BANK_CLEARANCE_METRES
    elif contact.geom_type == "LineString" and contact.covers(Point(deck_end)):
        distance = contact.length + _DRY_BANK_CLEARANCE_METRES
    else:
        return None
    if approach.length < distance:
        return None
    segment = substring(approach, 0, distance)
    return None if water.covers(Point(segment.coords[-1])) else segment


def _continuation(connection, bridge, channel, first_approach, last_approach):
    deck, water = bridge.deck, bridge.water
    origin = deck.coords[0]
    longitude_scale = METRES_PER_DEGREE * math.cos(math.radians(origin[1]))

    def project(geometry):
        return scale(
            translate(geometry, -origin[0], -origin[1]),
            longitude_scale,
            METRES_PER_DEGREE,
            origin=(0, 0),
        )

    mapped_deck = project(deck)
    if not _crosses_channel(mapped_deck, project(channel)):
        return None
    mapped_water = project(water)
    first = _bank_segment(
        project(first_approach[1]),
        mapped_water,
        mapped_deck.coords[0],
        mapped_deck.coords[1],
    )
    last = _bank_segment(
        project(last_approach[1]),
        mapped_water,
        mapped_deck.coords[-1],
        mapped_deck.coords[-2],
    )
    if first is None or last is None:
        return None

    def restore(geometry):
        return translate(
            scale(geometry, 1 / longitude_scale, 1 / METRES_PER_DEGREE, origin=(0, 0)),
            *origin,
        )

    first, last = restore(first), restore(last)
    merged = LineString(
        [*list(first.coords)[:0:-1], *deck.coords, *list(last.coords)[1:]]
    )
    if not merged.is_simple or merged.intersection(water).geom_type != "LineString":
        return None
    for feature_id, source, kind, geometry in _nearby(connection, merged):
        if feature_id == bridge.river_id:
            continue
        if kind == "Road" and _way_id(source) in (first_approach[0], last_approach[0]):
            continue
        if merged.intersects(geometry):
            return None
    return merged


def recover_bridge_approaches(connection, pbf):
    """Write supported continuations without replacing the mapped bridge geometry."""
    if connection.execute(
        "SELECT 1 FROM sqlite_master WHERE name='bridge_approaches'"
    ).fetchone():
        return connection.execute("SELECT COUNT(*) FROM bridge_approaches").fetchone()[
            0
        ]
    candidates = list(_potential_bridges(connection))
    if not candidates:
        return 0
    bridge_nodes, river_nodes = _bridge_and_river_nodes(
        pbf,
        {row.bridge_way for row in candidates},
        {row.river_way for row in candidates},
    )
    candidates = [
        row
        for row in candidates
        if row.bridge_way in bridge_nodes and row.river_way in river_nodes
    ]
    if not candidates:
        return 0
    approaches = _linked_approaches(
        pbf, {node for row in candidates for node in bridge_nodes[row.bridge_way]}
    )
    candidates = [
        row
        for row in candidates
        if all(len(approaches[node]) == 1 for node in bridge_nodes[row.bridge_way])
    ]
    if not candidates:
        return 0
    refs = {
        node
        for row in candidates
        for end in bridge_nodes[row.bridge_way]
        for node in approaches[end][0][1]
    }
    refs.update(node for row in candidates for node in river_nodes[row.river_way])
    locations = _locations(pbf, refs)

    def line(nodes):
        if not all(node in locations for node in nodes):
            return None
        geometry = LineString([locations[node] for node in nodes])
        return geometry if geometry.length > 0 else None

    rows = []
    for bridge in candidates:
        first_node, last_node = bridge_nodes[bridge.bridge_way]
        first_id, first_refs = approaches[first_node][0]
        last_id, last_refs = approaches[last_node][0]
        first, last, channel = (
            line(first_refs),
            line(last_refs),
            line(river_nodes[bridge.river_way]),
        )
        if first is None or last is None or channel is None or first_id == last_id:
            continue
        recovery = _continuation(
            connection,
            bridge,
            channel,
            (first_id, first),
            (last_id, last),
        )
        if recovery is not None:
            rows.append((bridge.candidate_id, recovery))
    if not rows:
        return 0
    connection.execute(
        "CREATE TABLE bridge_approaches(candidate_id INTEGER PRIMARY KEY "
        "REFERENCES features(id),wkb BLOB NOT NULL)"
    )
    for candidate_id, recovery in rows:
        connection.execute(
            "INSERT INTO bridge_approaches VALUES(?,?)",
            (candidate_id, to_wkb(recovery)),
        )
        west, south, east, north = recovery.bounds
        connection.execute(
            "UPDATE feature_index SET minx=?,maxx=?,miny=?,maxy=? WHERE id=?",
            (west, east, south, north, candidate_id),
        )
    return len(rows)


def reuse_bridge_package(source, output, pbf, source_sha256):
    """Run the same recovery against a verified cached country database copy."""
    manifest = json.loads((source / "manifest.json").read_text(encoding="utf-8"))
    if manifest["sources"][0]["sha256"] != source_sha256:
        raise ValueError("Cached package source SHA-256 differs from the verified PBF")
    db = source / "geodata.sqlite"
    if sha256(db) != manifest["database_sha256"]:
        raise ValueError("Cached package database SHA-256 differs from its manifest")
    if output.exists():
        raise FileExistsError(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as stage:
        target = Path(stage) / "data"
        target.mkdir()
        copy = target / db.name
        shutil.copyfile(db, copy)
        connection = sqlite3.connect(copy)
        try:
            with connection:
                count = recover_bridge_approaches(connection, pbf)
        finally:
            connection.close()
        manifest["database_sha256"] = sha256(copy)
        (target / "manifest.json").write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
        )
        target.rename(output)
    return count
