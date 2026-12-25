"""Detail-only, spatially indexed OSM ways outside the routing feature set."""

import sqlite3

from shapely import Geometry, get_parts, to_wkb
from shapely.geometry import MultiLineString


def create_map_trails(connection: sqlite3.Connection) -> None:
    connection.execute(
        "CREATE VIRTUAL TABLE map_trails USING rtree(osm_way_id,minx,maxx,miny,maxy,+wkb)"
    )


def add_map_trail(
    connection: sqlite3.Connection, osm_way_id: int, geometry: Geometry
) -> None:
    # A clipped trail can touch the package at a point as well as cross it.
    if geometry.geom_type == "GeometryCollection":
        geometry = MultiLineString(
            [part for part in get_parts(geometry) if part.geom_type == "LineString"]
        )
    if geometry.is_empty or geometry.length == 0:
        return
    west, south, east, north = geometry.bounds
    connection.execute(
        "INSERT INTO map_trails VALUES(?,?,?,?,?,?)",
        (osm_way_id, west, east, south, north, to_wkb(geometry)),
    )
