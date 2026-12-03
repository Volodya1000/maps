"""Build the optional v1 offline place index from explicitly mapped OSM data."""

import json
import re
import unicodedata
from collections import defaultdict
from functools import lru_cache
from itertools import groupby, islice
from math import dist
from operator import itemgetter
from xml.etree.ElementTree import tostring

import osmium
from shapely import from_wkb, line_merge, make_valid, to_wkb
from shapely.geometry import MultiLineString, Point

VERSION = 1
_OWN_NAME_TOKEN_PREFIX = "\x1f"
_HOUSE_NUMBER_TOKEN_PREFIX = "\x1e"
_MAX_STREET_GROUP_SEGMENTS = 2048
_MAX_STREET_GROUP_GEOMETRY_BYTES = 8 * 1024 * 1024
_SETTLEMENTS = {"city", "town", "village", "hamlet", "isolated_dwelling"}
_STREET_TYPES = {"ул", "улица", "вул", "вуліца", "ul", "vul"}
_CORPUS = re.compile(r"(?<=\d)([^\W\d_])?\s*(?:корпус|корп|[кk])\.?\s*(?=\d)")
_TOKEN = re.compile(r"[^\W_]+(?:/(?=\d)[^\W_]+)*")
_NAME_TAGS = ("name:ru", "name", "name:be", "alt_name:ru", "alt_name:be", "alt_name")
_LOCALITY_TAGS = ("addr:city", "addr:village", "addr:town", "addr:hamlet", "addr:place")
_ENTRANCE_PRIORITY = {"main": 0, "yes": 1, "entrance": 1, "home": 1, "staircase": 1}


def search_tokens(value):
    value = unicodedata.normalize("NFC", value).lower().replace("ё", "е")
    value = _CORPUS.sub(lambda match: (match[1] or "") + "к", value)
    return tuple(token for token in _TOKEN.findall(value) if token not in _STREET_TYPES)


def create_index(connection):
    connection.executescript("""
        CREATE TABLE search_metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE search_places(
            id INTEGER PRIMARY KEY, source_id TEXT UNIQUE NOT NULL,
            kind TEXT NOT NULL CHECK(kind IN ('Settlement', 'Street', 'House')),
            name TEXT NOT NULL CHECK(length(name)>0), context TEXT NOT NULL,
            house_number TEXT NOT NULL, names TEXT NOT NULL, wkb BLOB NOT NULL,
            minx REAL NOT NULL, miny REAL NOT NULL, maxx REAL NOT NULL, maxy REAL NOT NULL,
            longitude REAL NOT NULL, latitude REAL NOT NULL, anchor TEXT NOT NULL,
            CHECK(minx BETWEEN -180 AND 180 AND maxx BETWEEN minx AND 180),
            CHECK(miny BETWEEN -90 AND 90 AND maxy BETWEEN miny AND 90),
            CHECK(longitude BETWEEN minx AND maxx AND latitude BETWEEN miny AND maxy),
            CHECK((kind='House') = (house_number<>''))
        );
        CREATE TABLE search_tokens(
            token TEXT NOT NULL CHECK(length(token)>0),
            place_id INTEGER NOT NULL REFERENCES search_places(id),
            PRIMARY KEY(token, place_id)
        ) WITHOUT ROWID;
        CREATE TEMP TABLE address_own_tokens(
            place_id INTEGER NOT NULL, token TEXT NOT NULL,
            PRIMARY KEY(place_id,token)
        ) WITHOUT ROWID;
        CREATE TEMP TABLE address_details(
            id INTEGER PRIMARY KEY, address_key TEXT NOT NULL,
            locality TEXT NOT NULL, district TEXT NOT NULL, dimension INTEGER NOT NULL
        );
        CREATE VIRTUAL TABLE temp.address_areas USING rtree(id,minx,maxx,miny,maxy);
        CREATE TEMP TABLE address_entrance_points(
            id INTEGER PRIMARY KEY, longitude REAL, latitude REAL, priority INTEGER
        );
        CREATE TEMP TABLE address_building_entrances(
            building INTEGER, entrance INTEGER, PRIMARY KEY(building, entrance)
        ) WITHOUT ROWID;
        CREATE TEMP TABLE address_street_groups(
            name TEXT, context TEXT, place_id INTEGER, PRIMARY KEY(name,context,place_id)
        ) WITHOUT ROWID;
        CREATE TEMP TABLE address_street_aliases(
            alias TEXT, locality TEXT, names TEXT,
            PRIMARY KEY(alias,locality,names)
        ) WITHOUT ROWID;
    """)


def index_version(connection):
    objects = dict(
        connection.execute(
            """SELECT name,type FROM sqlite_schema WHERE name IN
            ('search_metadata','search_places','search_tokens','search_tokens_by_place')"""
        )
    )
    if objects != {
        "search_metadata": "table",
        "search_places": "table",
        "search_tokens": "table",
        "search_tokens_by_place": "index",
    }:
        return None
    required_columns = {
        "search_metadata": {"key", "value"},
        "search_places": {
            "id",
            "source_id",
            "kind",
            "name",
            "context",
            "house_number",
            "names",
            "wkb",
            "minx",
            "miny",
            "maxx",
            "maxy",
            "longitude",
            "latitude",
            "anchor",
        },
        "search_tokens": {"token", "place_id"},
    }
    for table, required in required_columns.items():
        actual = {row[1] for row in connection.execute(f"PRAGMA table_info('{table}')")}
        if not required.issubset(actual):
            return None
    token_pk = {
        row[1]: row[5]
        for row in connection.execute("PRAGMA table_info('search_tokens')")
    }
    by_place = [
        row[2]
        for row in connection.execute("PRAGMA index_info('search_tokens_by_place')")
    ]
    if token_pk != {"token": 1, "place_id": 2} or by_place != ["place_id", "token"]:
        return None
    version = connection.execute(
        "SELECT value FROM search_metadata WHERE key='version'"
    ).fetchone()
    return VERSION if version == (str(VERSION),) else None


def _values(tags, keys):
    return list(
        dict.fromkeys(tags[key].strip() for key in keys if tags.get(key, "").strip())
    )


def _place_names(tags):
    return list(
        dict.fromkeys(
            name.strip()
            for value in _values(tags, _NAME_TAGS)
            for name in value.split(";")
            if name.strip()
        )
    )


def _classification(tags, dimension):
    if dimension == 2 and tags.get("area") == "no":
        return None
    if dimension != 1 and tags.get("place") in _SETTLEMENTS:
        names = _place_names(tags)
        if names:
            return "Settlement", names, ""
    highway = tags.get("highway")
    if dimension == 1:
        if (
            highway
            and highway not in {"construction", "proposed", "abandoned", "disused"}
            and tags.get("area") != "yes"
        ):
            names = _place_names(tags)
            if names:
                return "Street", names, ""
        return None
    number = tags.get("addr:housenumber", "").strip()
    if not number or tags.get("addr:interpolation"):
        return None
    address = _values(
        tags,
        (
            "addr:street:ru",
            "addr:street",
            "addr:street:be",
            "addr:place",
            *_LOCALITY_TAGS,
        ),
    )
    if address:
        return "House", address, number
    return None


def _geometry_anchor(geometry, kind):
    if geometry.geom_type in {"Polygon", "MultiPolygon"}:
        label = "Точка внутри здания" if kind == "House" else "Центр населённого пункта"
        return geometry.representative_point(), label
    if geometry.geom_type in {"LineString", "MultiLineString"}:
        if geometry.geom_type == "MultiLineString":
            geometry = max(geometry.geoms, key=lambda line: line.length)
        middle = geometry.interpolate(0.5, normalized=True)
        if not geometry.covers(middle):
            # Floating-point interpolation can be off a diagonal line by
            # a few ulps. In that case use a verified vertex on the line.
            xy = middle.x, middle.y
            middle = Point(min(geometry.coords, key=lambda vertex: dist(vertex, xy)))
        return middle, "Точка на улице"
    label = "Центр населённого пункта" if kind == "Settlement" else "Адресная точка"
    return geometry, label


def stage_place(connection, geometry, tags, source_id, boundary_node_ids=()):
    if geometry.is_empty:
        return
    dimension = {
        "Point": 0,
        "LineString": 1,
        "MultiLineString": 1,
        "Polygon": 2,
        "MultiPolygon": 2,
    }.get(geometry.geom_type)
    if dimension is None:
        return
    if dimension == 0 and tags.get("entrance") in _ENTRANCE_PRIORITY:
        connection.execute(
            "INSERT INTO address_entrance_points VALUES(?,?,?,?)",
            (
                int(source_id.split("/")[-1]),
                geometry.x,
                geometry.y,
                _ENTRANCE_PRIORITY[tags["entrance"]],
            ),
        )
    classification = _classification(tags, dimension)
    if classification is None:
        return
    kind, names, number = classification
    if not geometry.is_valid:
        geometry = make_valid(geometry)
        if geometry.geom_type not in {"Polygon", "MultiPolygon"} or geometry.is_empty:
            return
    marker, anchor = _geometry_anchor(geometry, kind)
    bounds = geometry.bounds
    west, south, east, north = bounds
    locality = next(iter(_values(tags, _LOCALITY_TAGS)), "")
    district = ", ".join(_values(tags, ("addr:suburb", "addr:district")))
    address_key = " ".join(search_tokens(names[0]))
    row = connection.execute(
        """INSERT INTO search_places
           (source_id,kind,name,context,house_number,names,wkb,minx,miny,maxx,maxy,
            longitude,latitude,anchor) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)""",
        (
            source_id,
            kind,
            names[0],
            "",
            number,
            json.dumps(names, ensure_ascii=False),
            to_wkb(geometry),
            *bounds,
            marker.x,
            marker.y,
            anchor,
        ),
    ).lastrowid
    connection.execute(
        "INSERT INTO address_details VALUES(?,?,?,?,?)",
        (row, address_key, locality, district, dimension),
    )
    if dimension == 2 and kind in {"Settlement", "House"}:
        connection.execute(
            "INSERT INTO address_areas VALUES(?,?,?,?,?)",
            (row, west, east, south, north),
        )
    if kind == "House" and dimension == 2:
        connection.executemany(
            """INSERT OR IGNORE INTO address_building_entrances
               SELECT ?,id FROM address_entrance_points WHERE id=?""",
            ((row, node_id) for node_id in boundary_node_ids),
        )


def _containing_areas(connection, x, y, kind):
    return connection.execute(
        """SELECT p.id,p.names,p.wkb,p.house_number,d.address_key,d.locality
           FROM address_areas a CROSS JOIN search_places p ON p.id=a.id
           JOIN address_details d ON d.id=p.id
           WHERE a.minx<=? AND a.maxx>=? AND a.miny<=? AND a.maxy>=? AND p.kind=?
           ORDER BY p.id""",
        (x, x, y, y, kind),
    )


def _find_entrance(connection, row, geometry):
    for x, y in connection.execute(
        """SELECT e.longitude,e.latitude FROM address_building_entrances a
           JOIN address_entrance_points e ON e.id=a.entrance WHERE a.building=?
           ORDER BY e.priority,e.id""",
        (row,),
    ):
        point = Point(x, y)
        if geometry.boundary.covers(point):
            return point
    return None


def _root(parent, row):
    while parent[row] != row:
        parent[row] = parent[parent[row]]
        row = parent[row]
    return row


def _merge_street_segments(connection):
    rows = connection.execute(
        """SELECT g.name,g.context,p.id,p.wkb,p.names
           FROM address_street_groups g CROSS JOIN search_places p ON p.id=g.place_id
           ORDER BY g.name,g.context,g.place_id"""
    )
    for _, group in groupby(rows, key=itemgetter(0, 1)):
        segments = []
        total_geometry_bytes = 0
        for _, _, row, geom, names in islice(group, _MAX_STREET_GROUP_SEGMENTS + 1):
            total_geometry_bytes += len(geom)
            if (
                len(segments) >= _MAX_STREET_GROUP_SEGMENTS
                or total_geometry_bytes > _MAX_STREET_GROUP_GEOMETRY_BYTES
            ):
                # Keep all original slots for unusually large same-name groups.
                # This bounds decoded WKB and vertex grouping memory.
                segments.clear()
                break
            segments.append((row, geom, names))
        if len(segments) < 2:
            continue
        # Equal street names may occur on disconnected ways even in one
        # locality. Only join same-context lines that share a mapped vertex.
        vertex_owner = {}
        parent = {}
        lines = {}

        for row, raw, _ in segments:
            geometry = from_wkb(raw)
            parts = (
                list(geometry.geoms)
                if geometry.geom_type == "MultiLineString"
                else [geometry]
            )
            lines[row] = parts
            parent[row] = row
            for part in parts:
                for vertex in part.coords:
                    first = _root(parent, vertex_owner.setdefault(vertex, row))
                    current = _root(parent, row)
                    if current != first:
                        parent[max(first, current)] = min(first, current)
        components = defaultdict(list)
        for row, _, names in segments:
            components[_root(parent, row)].append((row, names))
        for row, members in components.items():
            if len(members) == 1:
                continue
            geometry = line_merge(
                MultiLineString(
                    [part for member, _ in members for part in lines[member]]
                )
            )
            marker, _ = _geometry_anchor(geometry, "Street")
            names = list(
                dict.fromkeys(
                    value for _, raw_names in members for value in json.loads(raw_names)
                )
            )
            connection.execute(
                """UPDATE search_places SET wkb=?, minx=?, miny=?, maxx=?, maxy=?,
                   longitude=?,latitude=?,names=? WHERE id=?""",
                (
                    to_wkb(geometry),
                    *geometry.bounds,
                    marker.x,
                    marker.y,
                    json.dumps(names, ensure_ascii=False),
                    row,
                ),
            )
            connection.executemany(
                """INSERT OR IGNORE INTO address_own_tokens
                   SELECT ?,token FROM address_own_tokens WHERE place_id=?""",
                ((row, member) for member, _ in members if member != row),
            )
            connection.executemany(
                "DELETE FROM search_places WHERE id=?",
                ((member,) for member, _ in members if member != row),
            )


def finalize_index(connection):
    @lru_cache(maxsize=64)
    def area_geometry(_id, wkb):
        return from_wkb(wkb)

    def containing_localities(row, x, y):
        point = Point(x, y)
        localities = []
        for area_id, names, wkb, _, _, _ in _containing_areas(
            connection, x, y, "Settlement"
        ):
            area = area_geometry(area_id, wkb)
            if area_id != row and area.covers(point):
                localities.append((area.area, area_id, json.loads(names)))
        return [(area_id, names) for _, area_id, names in sorted(localities)]

    # Merge explicit names before context enrichment and token generation.
    label_nodes = connection.execute(
        """SELECT p.id,p.kind,p.names,p.longitude,p.latitude,p.house_number,
                  d.address_key,d.locality
           FROM address_details d CROSS JOIN search_places p ON p.id=d.id
           WHERE p.kind IN ('Settlement','House') AND d.dimension=0 ORDER BY p.id"""
    )
    for row, kind, raw_names, x, y, number, key, locality in label_nodes:
        names = json.loads(raw_names)
        match = None
        if kind == "Settlement":
            localities = containing_localities(row, x, y)
            if localities and set(names).intersection(localities[0][1]):
                match = localities[0]
        else:
            point = Point(x, y)
            number_tokens = search_tokens(number)
            match = next(
                (
                    (area_id, json.loads(area_names))
                    for area_id, area_names, wkb, other_number, other_key, other_locality in _containing_areas(
                        connection, x, y, "House"
                    )
                    if key == other_key
                    and number_tokens == search_tokens(other_number)
                    and (
                        not locality or not other_locality or locality == other_locality
                    )
                    and area_geometry(area_id, wkb).covers(point)
                ),
                None,
            )
        if match is not None:
            area_id, area_names = match
            merged = list(dict.fromkeys([*area_names, *names]))
            connection.execute(
                "UPDATE search_places SET names=? WHERE id=?",
                (json.dumps(merged, ensure_ascii=False), area_id),
            )
            connection.execute("DELETE FROM search_places WHERE id=?", (row,))

    for kind in ("Settlement", "Street", "House"):
        for (
            row,
            names,
            x,
            y,
            locality,
            district,
            dimension,
            key,
        ) in connection.execute(
            """SELECT p.id,p.names,p.longitude,p.latitude,d.locality,d.district,
                      d.dimension,d.address_key
               FROM search_places p JOIN address_details d ON d.id=p.id WHERE p.kind=?""",
            (kind,),
        ):
            names = json.loads(names)
            localities = [aliases for _, aliases in containing_localities(row, x, y)]
            if kind == "Settlement":
                localities = [
                    aliases
                    for aliases in localities
                    if not set(names).intersection(aliases)
                ]
            aliases = next(
                (variants for variants in localities if locality in variants),
                [] if locality or not localities else localities[0],
            )
            locality = locality or next(iter(aliases), "")
            locality_keys = sorted(
                {" ".join(search_tokens(value)) for value in [locality, *aliases]}
            )
            if kind == "Street" and locality:
                connection.executemany(
                    "INSERT OR IGNORE INTO address_street_aliases VALUES(?,?,?)",
                    (
                        (
                            " ".join(search_tokens(name)),
                            context_key,
                            json.dumps(names, ensure_ascii=False),
                        )
                        for name in names
                        for context_key in locality_keys
                    ),
                )
            if kind == "House":
                if locality:
                    variants = connection.execute(
                        """SELECT names FROM address_street_aliases
                           WHERE alias=? AND locality=? LIMIT 2""",
                        (key, " ".join(search_tokens(locality))),
                    ).fetchall()
                    if len(variants) == 1:
                        names.extend(json.loads(variants[0][0]))
                if dimension == 2:
                    wkb = connection.execute(
                        "SELECT wkb FROM search_places WHERE id=?", (row,)
                    ).fetchone()[0]
                    entrance = _find_entrance(connection, row, area_geometry(row, wkb))
                    if entrance is not None:
                        connection.execute(
                            "UPDATE search_places SET longitude=?,latitude=?,anchor='Вход' WHERE id=?",
                            (entrance.x, entrance.y, row),
                        )
            context = ", ".join(
                dict.fromkeys(value for value in (locality, district) if value)
            )
            if kind == "Street":
                connection.execute(
                    "INSERT INTO address_street_groups VALUES(?,?,?)",
                    (key, context, row),
                )
            if kind != "House":
                # The reserved signature records actual names/aliases before adding context.
                signatures = {
                    " ".join(
                        sorted(
                            set(search_tokens(name)),
                            key=lambda token: token.encode("utf-16-be"),
                        )
                    )
                    for name in names
                }
                connection.executemany(
                    "INSERT INTO address_own_tokens VALUES(?,?)",
                    (
                        (row, _OWN_NAME_TOKEN_PREFIX + signature)
                        for signature in sorted(signatures)
                        if signature
                    ),
                )
            names = list(dict.fromkeys([*names, *aliases, locality, district]))
            names = [value for value in names if value]
            connection.execute(
                "UPDATE search_places SET context=?,names=? WHERE id=?",
                (context, json.dumps(names, ensure_ascii=False), row),
            )
    _merge_street_segments(connection)
    for row, names, number in connection.execute(
        "SELECT id,names,house_number FROM search_places"
    ):
        number_tokens = search_tokens(number)
        tokens = {
            token for value in json.loads(names) for token in search_tokens(value)
        }
        tokens.update(number_tokens)
        if len(number_tokens) == 1 and number_tokens[0][0].isdecimal():
            # Exact house probes use this role marker before ambiguous street tokens.
            tokens.add(_HOUSE_NUMBER_TOKEN_PREFIX + number_tokens[0])
        connection.executemany(
            "INSERT INTO search_tokens VALUES(?,?)",
            ((token, row) for token in sorted(tokens)),
        )
    connection.execute(
        """INSERT INTO search_tokens
           SELECT own.token,own.place_id FROM address_own_tokens own
           CROSS JOIN search_places p ON p.id=own.place_id"""
    )
    connection.execute("INSERT INTO search_metadata VALUES('own_name_tokens','1')")
    connection.execute("INSERT INTO search_metadata VALUES('house_number_tokens','1')")
    connection.execute(
        "CREATE INDEX search_tokens_by_place ON search_tokens(place_id,token)"
    )
    connection.execute(
        "INSERT INTO search_metadata VALUES('version',?)", (str(VERSION),)
    )


class AddressImport(osmium.SimpleHandler):
    """Import nodes, street lines and assembled OSM polygons, independently of terrain."""

    def __init__(self, connection, extent=None):
        super().__init__()
        self.connection = connection
        self.extent = extent
        self.factory = osmium.geom.WKBFactory()
        self.geometry_errors = 0

    def apply_bounded_xml(self, root):
        # API extracts assembled with relation/full can have out-of-order IDs.
        # The bounded terrain parser already holds this tree; order its entities
        # for libosmium's area assembler after the terrain import has finished.
        order = {"node": 1, "way": 2, "relation": 3}
        root[:] = sorted(
            root,
            key=lambda element: (
                order.get(element.tag, 0),
                abs(int(element.get("id", "0"))),
            ),
        )
        self.apply_buffer(tostring(root), "osm", locations=True)

    def node(self, node, tags=None):
        tags = dict(node.tags) if tags is None else tags
        if node.location.valid() and (
            _classification(tags, 0) or tags.get("entrance") in _ENTRANCE_PRIORITY
        ):
            self._stage(
                Point(node.location.lon, node.location.lat), tags, f"node/{node.id}"
            )

    def way(self, way, tags=None):
        tags = dict(way.tags) if tags is None else tags
        if _classification(tags, 1):
            # A closed addressed or settlement way has one identity. Its area
            # callback will retain the outline and correctly typed result.
            if way.is_closed() and _classification(tags, 2):
                return
            self._convert(self.factory.create_linestring, way, tags, f"way/{way.id}")

    def area(self, area, tags=None):
        tags = dict(area.tags) if tags is None else tags
        if _classification(tags, 2):
            source = "way" if area.from_way() else "relation"
            self._convert(
                self.factory.create_multipolygon,
                area,
                tags,
                f"{source}/{area.orig_id()}",
                (node.ref for ring in area.outer_rings() for node in ring),
            )

    def _convert(self, create_wkb, entity, tags, source_id, boundary_node_ids=()):
        try:
            geometry = from_wkb(bytes.fromhex(create_wkb(entity)))
        except (RuntimeError, ValueError):
            self.geometry_errors += 1
            return
        self._stage(geometry, tags, source_id, boundary_node_ids)

    def _stage(self, geometry, tags, source_id, boundary_node_ids=()):
        if self.extent is not None:
            if not geometry.is_valid:
                geometry = make_valid(geometry)
            geometry = geometry.intersection(self.extent)
        stage_place(self.connection, geometry, tags, source_id, boundary_node_ids)
