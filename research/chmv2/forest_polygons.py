"""Apply the measured canopy classes to the original OSM polygons and their spatial index."""

import numpy as np
from contourpy import contour_generator
from rasterio.features import shapes
from shapely import STRtree, from_wkb, make_valid, set_precision, union_all
from shapely.affinity import affine_transform
from shapely.geometry import Polygon, shape


def polygons(geometry):
    if geometry.is_empty:
        return
    if geometry.geom_type == "Polygon":
        yield geometry
    elif hasattr(geometry, "geoms"):
        for child in geometry.geoms:
            yield from polygons(child)


def display_dense_mask(classes, affine):
    """Trace the class transition between cell centres, rounding its corners for display."""
    dense = np.pad((classes == 2).astype(float), 1, mode="edge")
    contours = contour_generator(z=dense, fill_type="OuterOffset")
    points, offsets = contours.filled(0.5, 1.5)
    patches = []
    for vertices, boundaries in zip(points, offsets, strict=True):
        rings = []
        for start, stop in zip(boundaries[:-1], boundaries[1:], strict=True):
            ring = vertices[start:stop] - 0.5  # padded cell centres to grid corners
            a, b = ring[:-1], ring[1:]
            # One corner-cutting pass stays within the adjacent sample cells.
            rounded = np.stack((0.75 * a + 0.25 * b, 0.25 * a + 0.75 * b), axis=1)
            rings.append(rounded.reshape(-1, 2))
        poly = make_valid(Polygon(rings[0], rings[1:]))
        patches.append(
            affine_transform(
                poly, [affine.a, affine.b, affine.d, affine.e, affine.c, affine.f]
            )
        )
    return STRtree(patches)


def add_display(db, kind, geometry, name, source_id, leaf_type=None, outline=None):
    area = union_all(list(polygons(geometry)))
    if area.is_empty:
        return
    record = db.execute(
        "INSERT INTO forest_display(kind,wkb,name,source_id,leaf_type,outline_wkb) VALUES(?,?,?,?,?,?)",
        (kind, area.wkb, name, source_id, leaf_type, outline),
    )
    west, south, east, north = area.bounds
    db.execute(
        "INSERT INTO forest_display_index VALUES(?,?,?,?,?)",
        (record.lastrowid, west, east, south, north),
    )


def split_forests(db, classes, affine):
    """Intersect the measured classes with the original OSM outlines, including holes."""
    db.execute("""CREATE TABLE forest_display(id INTEGER PRIMARY KEY, kind TEXT NOT NULL,
        wkb BLOB NOT NULL, name TEXT NOT NULL, source_id TEXT NOT NULL, leaf_type INTEGER, outline_wkb BLOB)""")
    db.execute(
        "CREATE VIRTUAL TABLE forest_display_index USING rtree(id,minx,maxx,miny,maxy)"
    )
    display = display_dense_mask(classes, affine)
    masks = []
    kinds = []
    known = classes != 3
    for geojson, value in shapes(
        (classes == 2).astype("uint8"), mask=known, transform=affine
    ):
        for part in polygons(make_valid(shape(geojson))):
            masks.append(part)
            kinds.append("DenseForest" if value else "OpenCanopyForest")
    footprint = union_all(
        [
            make_valid(shape(geometry))
            for geometry, _ in shapes(
                known.astype("uint8"), mask=known, transform=affine
            )
        ]
    )
    index = STRtree(masks)
    forest_rows = db.execute("""SELECT f.id,f.wkb,f.name,f.source_id,a.leaf_type FROM features f
        LEFT JOIN forest_attributes a ON a.feature_id=f.id WHERE f.kind='Forest' ORDER BY f.id""").fetchall()
    # Assign new identities above even the last deleted original feature.
    next_id = db.execute("SELECT max(id)+1 FROM features").fetchone()[0]
    for fid, wkb, name, source_id, leaf_type in forest_rows:
        forest = from_wkb(wkb)
        # Keep the original OSM fill, outline and label. Paint measured colours inside it.
        add_display(
            db, "Forest", forest, name, source_id, leaf_type, forest.boundary.wkb
        )
        measured = forest.intersection(footprint)
        add_display(db, "OpenCanopyForest", measured, name, source_id)
        hits = display.query(measured, predicate="intersects")
        if len(hits):
            add_display(
                db,
                "DenseForest",
                measured.intersection(union_all(display.geometries[hits])),
                name,
                source_id,
            )
        clips = []
        for i in sorted(index.query(forest, predicate="intersects")):
            for part in polygons(forest.intersection(masks[i])):
                clips.append((kinds[i], part))
        if not clips:
            continue
        unknown = forest.difference(footprint)
        clips.extend(("Forest", part) for part in polygons(unknown))
        for table, column in (
            ("forest_attributes", "feature_id"),
            ("feature_index", "id"),
            ("features", "id"),
        ):
            db.execute(f"DELETE FROM {table} WHERE {column}=?", (fid,))
        # Sub-nanodegree intersection slivers can collapse under the planner's local projection.
        # Snap the same shared edges to sub-millimetre precision before serializing them.
        for kind, poly in (
            (kind, part)
            for kind, geometry in clips
            for part in polygons(set_precision(geometry, 1e-10))
        ):
            db.execute(
                "INSERT INTO features VALUES(?,?,?,?,NULL,?)",
                (next_id, kind, poly.wkb, name, source_id),
            )
            west, south, east, north = poly.bounds
            db.execute(
                "INSERT INTO feature_index VALUES(?,?,?,?,?)",
                (next_id, west, east, south, north),
            )
            if leaf_type is not None:
                db.execute(
                    "INSERT INTO forest_attributes VALUES(?,?)", (next_id, leaf_type)
                )
            next_id += 1
