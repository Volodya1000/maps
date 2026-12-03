"""Prepare bounded, georeferenced fallback images and a spatial label index."""

import io
import math

import numpy as np
from PIL import Image, ImageChops, ImageDraw
from shapely import from_wkb

RADIUS = 6378137
REGIONAL_PIXELS = 512
REGIONAL_RESOLUTION = 2 * math.pi * RADIUS / (256 * 2**11)
BACKGROUND = (244, 242, 233)
# Paint in the same back-to-front order as the desktop basemap.
COLORS = {
    "Forest": (188, 214, 176),
    "Field": (231, 224, 179),
    "Marsh": (141, 179, 168),
    "Lake": (151, 196, 218),
    "River": (151, 196, 218),
    "Road": (195, 182, 155),
    "Railway": (100, 100, 100),
    "RailwayTunnel": (100, 100, 100),
    "RailwayBridge": (100, 100, 100),
}


def project(lon, lat):
    return RADIUS * math.radians(lon), RADIUS * math.asinh(math.tan(math.radians(lat)))


def unproject(x, y):
    return math.degrees(x / RADIUS), math.degrees(math.atan(math.sinh(y / RADIUS)))


def render(db, lod, bounds, width, height):
    west, south, east, north = bounds
    left, bottom = project(west, south)
    right, top = project(east, north)
    image = Image.new("RGB", (width, height), BACKGROUND)
    pen = ImageDraw.Draw(image)

    def pixels(coords):
        lon, lat = np.radians(np.asarray(coords)[:, :2]).T
        x = (RADIUS * lon - left) * (width / (right - left))
        y = (top - RADIUS * np.arcsinh(np.tan(lat))) * (height / (top - bottom))
        return np.column_stack((x, y)).ravel().tolist()

    def paint(geometry, color):
        if geometry.is_empty:
            return
        if geometry.geom_type == "Polygon":
            outline = pixels(geometry.exterior.coords)
            if not geometry.interiors:
                pen.polygon(outline, fill=color)
                return
            mask = Image.new("1", image.size)
            mask_pen = ImageDraw.Draw(mask)
            mask_pen.polygon(outline, fill=1)
            for ring in geometry.interiors:
                mask_pen.polygon(pixels(ring.coords), fill=0)
            image.paste(color, mask=mask)
        elif geometry.geom_type == "LineString":
            pen.line(pixels(geometry.coords), fill=color)
        elif hasattr(geometry, "geoms"):
            for part in geometry.geoms:
                paint(part, color)

    for kind, wkb in db.execute(
        f"""SELECT f.kind,f.wkb FROM display_index_{lod} i CROSS JOIN display_features f
           ON f.id=i.id WHERE i.minx<=? AND i.maxx>=? AND i.miny<=? AND i.maxy>=?
           AND f.lod=? AND f.kind IN ('Forest','Field','Marsh','Lake','River','Road',
           'Railway','RailwayBridge','RailwayTunnel')
           ORDER BY CASE WHEN f.kind IN ('Forest','Field','Marsh') THEN 0
           WHEN f.kind IN ('Lake','River') THEN 1 WHEN f.kind='Road' THEN 2 ELSE 3 END,f.id""",
        (east, west, north, south, lod),
    ):
        paint(from_wkb(wkb), COLORS[kind])
    return image


def png(image):
    output = io.BytesIO()
    image.save(output, format="PNG")
    return output.getvalue()


def prepare_map_preview(db, bounds):
    db.executescript("""
        BEGIN;
        DROP TABLE IF EXISTS settlement_index;
        DROP TABLE IF EXISTS map_overview;
        DROP TABLE IF EXISTS regional_previews;
        DROP TABLE IF EXISTS display_index_0;
        DROP TABLE IF EXISTS display_index_1;
        CREATE VIRTUAL TABLE settlement_index USING rtree(id,minx,maxx,miny,maxy);
        INSERT INTO settlement_index SELECT -f.id,i.minx,i.maxx,i.miny,i.maxy
            FROM features f JOIN feature_index i ON i.id=f.id
            WHERE f.kind='Settlement' AND trim(f.name)<>'';
        INSERT INTO settlement_index SELECT f.id,i.minx,i.maxx,i.miny,i.maxy
            FROM display_features f JOIN display_index i ON i.id=f.id
            WHERE f.kind='Settlement' AND trim(f.name)<>'';
        CREATE TABLE map_overview(png BLOB NOT NULL);
        CREATE TABLE regional_previews(west REAL,south REAL,east REAL,north REAL,png BLOB NOT NULL);
        """)
    # Most display rows belong to local detail. A coarse viewport can span the
    # entire country, so select its spatial index before touching any WKB.
    for lod in (0, 1):
        db.execute(
            f"CREATE VIRTUAL TABLE display_index_{lod} USING rtree(id,minx,maxx,miny,maxy)"
        )
        db.execute(
            f"""INSERT INTO display_index_{lod} SELECT f.id,i.minx,i.maxx,i.miny,i.maxy
            FROM display_features f JOIN display_index i ON i.id=f.id WHERE f.lod=?""",
            (lod,),
        )
    left, bottom = project(bounds[0], bounds[1])
    right, top = project(bounds[2], bounds[3])
    scale = max(right - left, top - bottom) / 1536
    overview = render(
        db,
        0,
        bounds,
        max(1, round((right - left) / scale)),
        max(1, round((top - bottom) / scale)),
    )
    db.execute("INSERT INTO map_overview VALUES(?)", (png(overview),))
    span = REGIONAL_PIXELS * REGIONAL_RESOLUTION
    blank = Image.new("RGB", (REGIONAL_PIXELS, REGIONAL_PIXELS), BACKGROUND)
    for row in range(math.floor(bottom / span), math.ceil(top / span)):
        for col in range(math.floor(left / span), math.ceil(right / span)):
            region = (
                *unproject(col * span, row * span),
                *unproject((col + 1) * span, (row + 1) * span),
            )
            image = render(db, 1, region, REGIONAL_PIXELS, REGIONAL_PIXELS)
            if ImageChops.difference(blank, image).getbbox():
                db.execute(
                    "INSERT INTO regional_previews VALUES(?,?,?,?,?)",
                    (*region, png(image)),
                )
