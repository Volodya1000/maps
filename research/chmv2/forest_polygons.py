"""Apply the measured canopy classes to the original OSM polygons and their spatial index."""

from rasterio.features import shapes
from shapely import STRtree, from_wkb, make_valid, set_precision, union_all
from shapely.geometry import shape


def polygons(geometry):
    if geometry.is_empty:
        return
    if geometry.geom_type == "Polygon":
        yield geometry
    elif hasattr(geometry, "geoms"):
        for child in geometry.geoms:
            yield from polygons(child)


def split_forests(db, classes, affine):
    """Intersect the measured classes with the original OSM outlines, including holes."""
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
