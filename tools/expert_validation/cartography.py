"""Offline comparison maps for local WGS84 routes and the project's SQLite map package."""

import math
import sqlite3
from collections.abc import Iterator, Mapping, Sequence
from contextlib import closing
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path
from typing import TypedDict

import numpy as np
import shapely
from PIL import Image, ImageDraw, ImageFont
from shapely.affinity import affine_transform
from shapely.geometry import LineString, Point, Polygon, box
from shapely.geometry.base import BaseGeometry

type Coordinate = tuple[float, float]
type Routes = Mapping[str, Sequence[Sequence[float]]]
type Bounds = tuple[float, float, float, float]

WIDTH, HEIGHT = 1200, 750
PAPER = "#faf8f2"
INK = "#202d38"
# Order is back to front. Related categories deliberately share a legend swatch.
TERRAIN = {
    "Field": ("Поле", "#ede3b8"),
    "Forest": ("Лес", "#bdd4ab"),
    "DenseForest": ("Густой лес", "#a5c495"),
    "OpenCanopyForest": ("Редколесье", "#d1dfb9"),
    "Clearing": ("Просека", "#f2ecc9"),
    "Marsh": ("Болото", "#98c4ba"),
    "Settlement": ("Населённый пункт", "#e5d0c4"),
    "Building": ("Здание", "#beaa9f"),
    "Lake": ("Озеро", "#a0cfe6"),
    "River": ("Река", "#68a8c8"),
    "Road": ("Дорога", "#b5a383"),
    "Railway": ("Железная дорога", "#898897"),
    "RailwayBridge": ("Ж/д мост", "#7d7b8c"),
    "RailwayTunnel": ("Ж/д тоннель", "#777786"),
    "OverheadGasPipeline": ("Газопровод", "#af8e9e"),
    "BridgeCandidate": ("Мост-кандидат", "#977c62"),
    "ApprovedCrossing": ("Согласованный переход", "#597e80"),
    "GasPipelineCrossingCandidate": ("Переход газопровода (кандидат)", "#a27d8e"),
    "PedestrianUnderpassCandidate": ("Подземный переход (кандидат)", "#93877c"),
}
ROUTE_COLORS = (
    "#193f8b",
    "#c44222",
    "#007968",
    "#8e3882",
    "#775413",
    "#00728f",
    "#6639bc",
    "#a9254f",
    "#43552a",
    "#6c4274",
    "#76503b",
    "#2271b2",
)


class MapSummary(TypedDict):
    bounds: Bounds
    metresPerPixel: float
    featureCounts: dict[str, int]


class FeatureEvidence(TypedDict):
    featureId: int
    sourceId: str
    kind: str
    distanceMetres: float


class Divergence(TypedDict):
    point: Coordinate
    nearestPoint: Coordinate
    gapMetres: float
    direction: str


def _coordinate(value: Sequence[float]) -> Coordinate:
    lon, lat = value
    if not (-180 <= lon <= 180 and -90 < lat < 90):
        raise ValueError(f"Expected a local WGS84 longitude and latitude, got {value}")
    return lon, lat


def _positive(value: float, parameter: str) -> None:
    if not math.isfinite(value) or value <= 0:
        raise ValueError(f"{parameter} must be finite and positive")


@dataclass(frozen=True)
class _Plane:
    """Local east/north tangent axes in metres at the centre of a route group."""

    lon: float
    lat: float
    east_per_degree: float
    north_per_degree: float

    @classmethod
    def at(cls, center: Coordinate) -> "_Plane":
        lon, lat = _coordinate(center)
        phi = math.radians(lat)
        # WGS84 radii of curvature at the origin.
        eccentricity_sq = 6.6943799901413165e-3
        factor = 1 - eccentricity_sq * math.sin(phi) ** 2
        east = math.radians(6378137 * math.cos(phi) / math.sqrt(factor))
        north = math.radians(6378137 * (1 - eccentricity_sq) / factor**1.5)
        return cls(lon, lat, east, north)

    def en(self, point: Sequence[float]) -> Coordinate:
        lon, lat = _coordinate(point)
        return (lon - self.lon) * self.east_per_degree, (
            lat - self.lat
        ) * self.north_per_degree

    def wgs84(self, east: float, north: float) -> Coordinate:
        return (
            self.lon + east / self.east_per_degree,
            self.lat + north / self.north_per_degree,
        )

    def rectangle(self, half_width: float, half_height: float) -> Bounds:
        return (
            *self.wgs84(-half_width, -half_height),
            *self.wgs84(half_width, half_height),
        )


def _span(routes: Routes) -> Bounds:
    points = [_coordinate(point) for line in routes.values() for point in line]
    if not points:
        raise ValueError("Reference routes must contain coordinates")
    longitudes, latitudes = zip(*points, strict=True)
    if max(longitudes) - min(longitudes) >= 180:
        raise ValueError("A local map cannot span the antimeridian")
    return min(longitudes), min(latitudes), max(longitudes), max(latitudes)


def _rows(
    db: sqlite3.Connection, bounds: Bounds
) -> Iterator[tuple[int, str, str, bytes]]:
    west, south, east, north = bounds
    yield from db.execute(
        """SELECT f.id, f.source_id, f.kind, f.wkb
           FROM feature_index i CROSS JOIN features f ON f.id=i.id
           WHERE i.minx<=? AND i.maxx>=? AND i.miny<=? AND i.maxy>=?""",
        (east, west, north, south),
    )


def nearby_features(
    map_db: Path, point: Sequence[float], radius_metres: float = 100, limit: int = 8
) -> list[FeatureEvidence]:
    """Actual feature distances to a witness in local tangent-plane metres."""
    _positive(radius_metres, "radius_metres")
    if limit < 0:
        raise ValueError("limit must be nonnegative")
    plane = _Plane.at(_coordinate(point))
    affine = [
        plane.east_per_degree,
        0,
        0,
        plane.north_per_degree,
        -plane.lon * plane.east_per_degree,
        -plane.lat * plane.north_per_degree,
    ]
    evidence: list[FeatureEvidence] = []
    with closing(
        sqlite3.connect(Path(map_db).resolve().as_uri() + "?mode=ro", uri=True)
    ) as db:
        for row_id, source, kind, raw in _rows(
            db, plane.rectangle(radius_metres, radius_metres)
        ):
            geom = affine_transform(shapely.from_wkb(raw), affine)
            distance = geom.distance(Point(0, 0))
            if distance <= radius_metres:
                evidence.append(
                    FeatureEvidence(
                        featureId=row_id,
                        sourceId=source,
                        kind=kind,
                        distanceMetres=distance,
                    )
                )
    evidence.sort(key=lambda item: (item["distanceMetres"], item["featureId"]))
    return evidence[:limit]


def divergence_zones(
    expert: Sequence[Sequence[float]],
    alternative: Sequence[Sequence[float]],
    *,
    threshold_metres: float = 100,
    spacing_metres: float = 25,
    separation_metres: float = 250,
    limit: int = 2,
) -> list[Divergence]:
    """Return separated peaks of sampled point-to-line distance in either direction."""
    _positive(spacing_metres, "spacing_metres")
    _positive(separation_metres, "separation_metres")
    if not math.isfinite(threshold_metres) or threshold_metres < 0 or limit < 0:
        raise ValueError("threshold_metres and limit must be finite and nonnegative")
    if len(expert) < 2 or len(alternative) < 2:
        raise ValueError("Both routes need at least two vertices")
    west, south, east, north = _span({"expert": expert, "alternative": alternative})
    plane = _Plane.at(((west + east) / 2, (south + north) / 2))
    routes = [
        LineString([plane.en(point) for point in route])
        for route in (expert, alternative)
    ]
    if any(route.length == 0 for route in routes):
        raise ValueError("Both routes must have positive length")
    peaks = []
    for source, other, direction in [
        (routes[0], routes[1], "expertToAlternative"),
        (routes[1], routes[0], "alternativeToExpert"),
    ]:
        samples = shapely.points(source.segmentize(spacing_metres).coords)
        vertices = np.asarray(other.coords)
        segments = shapely.linestrings(np.stack((vertices[:-1], vertices[1:]), axis=1))
        nearest = segments[shapely.STRtree(segments).nearest(samples)]
        connectors = shapely.shortest_line(samples, nearest)
        gaps = shapely.length(connectors)
        is_peak = (gaps >= np.r_[-np.inf, gaps[:-1]]) & (
            gaps >= np.r_[gaps[1:], -np.inf]
        )
        for index in np.flatnonzero(is_peak & (gaps >= threshold_metres) & (gaps > 0)):
            tip, foot = connectors[index].coords
            peaks.append((float(gaps[index]), direction, tip, foot))
    peaks.sort(key=lambda item: -item[0])
    result: list[Divergence] = []
    centers: list[Coordinate] = []
    for gap, direction, tip, foot in peaks:
        if len(result) == limit:
            break
        center = ((tip[0] + foot[0]) / 2, (tip[1] + foot[1]) / 2)
        if all(math.dist(center, prior) >= separation_metres for prior in centers):
            centers.append(center)
            result.append(
                Divergence(
                    point=plane.wgs84(*tip),
                    nearestPoint=plane.wgs84(*foot),
                    gapMetres=gap,
                    direction=direction,
                )
            )
    return result


def _parts(geom: BaseGeometry) -> Iterator[BaseGeometry]:
    if not geom.is_empty:
        if hasattr(geom, "geoms"):
            for part in geom.geoms:
                yield from _parts(part)
        else:
            yield geom


def _paint(image: Image.Image, geom: BaseGeometry, color: str) -> None:
    pen = ImageDraw.Draw(image)
    for part in _parts(geom):
        if isinstance(part, Polygon):
            outer = list(part.exterior.coords)
            if part.interiors:
                mask = Image.new("1", image.size)
                mask_pen = ImageDraw.Draw(mask)
                mask_pen.polygon(outer, fill=1)
                for hole in part.interiors:
                    mask_pen.polygon(list(hole.coords), fill=0)
                image.paste(color, mask=mask)
            else:
                pen.polygon(outer, fill=color)
        elif isinstance(part, LineString):
            pen.line(list(part.coords), fill=color, width=2)
        elif isinstance(part, Point):
            x, y = part.coords[0]
            pen.ellipse((x - 3, y - 3, x + 3, y + 3), fill=color)


def _pixel_transform(bounds: Bounds) -> list[float]:
    west, south, east, north = bounds
    sx, sy = WIDTH / (east - west), -HEIGHT / (north - south)
    return [sx, 0, 0, sy, -west * sx, -north * sy]


@lru_cache(maxsize=2)
def _basemap(
    path: Path, file_version: tuple[int, int], bounds: Bounds
) -> tuple[Image.Image, dict[str, int]]:
    # file_version invalidates the in-process cache if a local package is replaced.
    clip = box(*bounds)
    transform = _pixel_transform(bounds)
    by_kind: dict[str, list[BaseGeometry]] = {}
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
        for _, _, kind, raw in _rows(db, bounds):
            if kind not in TERRAIN:
                continue
            original = shapely.from_wkb(raw)
            if not original.intersects(clip):
                continue
            visible = shapely.clip_by_rect(original, *bounds)
            # GEOS's fast clip omits lines or points exactly on a frame edge.
            if visible.is_empty:
                visible = original.intersection(clip)
            px = affine_transform(visible, transform).simplify(
                0.4, preserve_topology=True
            )
            by_kind.setdefault(kind, []).append(px)
    image = Image.new("RGB", (WIDTH, HEIGHT), PAPER)
    for kind, (_, color) in TERRAIN.items():
        for geom in by_kind.get(kind, ()):
            _paint(image, geom, color)
    return image, {kind: len(visible) for kind, visible in by_kind.items()}


def _stroke(
    pen: ImageDraw.ImageDraw,
    coords: Sequence[Coordinate],
    color: str,
    width: int,
    style: int,
) -> None:
    if style == 0:
        pen.line(coords, fill=color, width=width, joint="curve")
        return
    on = (11, 6, 18, 4)[(style - 1) % 4]
    cycle = on + (9, 9, 13, 6)[(style - 1) % 4]
    phase = (style * 3) % cycle
    for (x, y), (u, v) in zip(coords, coords[1:], strict=False):
        length = math.hypot(u - x, v - y)
        covered = 0.0
        while covered < length:
            painted = phase < on
            span = min(length - covered, (on if painted else cycle) - phase)
            if painted:
                a, b = covered / length, (covered + span) / length
                pen.line(
                    (
                        x + (u - x) * a,
                        y + (v - y) * a,
                        x + (u - x) * b,
                        y + (v - y) * b,
                    ),
                    fill=color,
                    width=width,
                )
            covered += span
            phase = (phase + span) % cycle


@lru_cache(maxsize=8)
def _font(size: int) -> ImageFont.FreeTypeFont:
    for font in (
        "DejaVuSans.ttf",
        "arial.ttf",
        "Arial.ttf",
        "LiberationSans-Regular.ttf",
    ):
        try:
            return ImageFont.truetype(font, size)
        except OSError:
            continue
    raise RuntimeError(
        "Install DejaVu Sans, Liberation Sans or Arial for Cyrillic map labels"
    )


def _wrap(value: str, font: ImageFont.FreeTypeFont, width: int) -> list[str]:
    lines: list[str] = []
    line = ""
    for word in value.split():
        if line and font.getlength(line + " " + word) > width:
            lines.append(line)
            line = ""
        for char in (" " if line else "") + word:
            if line and font.getlength(line + char) > width:
                lines.append(line)
                line = ""
            line += char
    return [*lines, line]


def _map_furniture(image: Image.Image, scale: float) -> None:
    pen = ImageDraw.Draw(image)
    max_metres = 170 * scale
    base = 10 ** math.floor(math.log10(max_metres))
    distance = max(factor * base for factor in (1, 2, 5) if factor * base <= max_metres)
    pixels = round(distance / scale)
    x, y = 30, HEIGHT - 23
    label = f"{distance / 1000:g} км" if distance >= 1000 else f"{distance:g} м"
    pen.rounded_rectangle(
        (x - 12, y - 35, x + max(pixels, 80) + 12, y + 11), radius=5, fill="white"
    )
    pen.text((x, y - 33), label, font=_font(18), fill=INK)
    pen.line((x, y - 6, x, y, x + pixels, y, x + pixels, y - 6), width=3, fill=INK)
    x, y = WIDTH - 28, 23
    pen.ellipse((x - 17, y - 17, x + 17, y + 32), fill="white")
    pen.text((x, y - 14), "С", font=_font(16), fill=INK, anchor="mt")
    pen.polygon(((x, y + 2), (x - 5, y + 20), (x, y + 16), (x + 5, y + 20)), fill=INK)


def render_map(
    map_db: Path,
    layers: Routes,
    reference_routes: Routes,
    destination: Path,
    *,
    title: str = "Сопоставление маршрутов",
    zoom: tuple[Sequence[float], float] | None = None,
    attribution: str = "Объекты локального пакета",
) -> MapSummary:
    """Create one PNG. Use the same ordered references across panels for matching extent and styles.

    For a zoom, radius_metres is the half-height. Ground scale is local to the map centre.
    Attribution comes from the caller's map manifest. Only observed classes enter the legend.
    """
    west, south, east, north = _span(reference_routes)
    if zoom is None:
        plane = _Plane.at(((west + east) / 2, (south + north) / 2))
        scale = (
            max(
                (east - west) * plane.east_per_degree / WIDTH,
                (north - south) * plane.north_per_degree / HEIGHT,
                30 / HEIGHT,
            )
            * 1.13
        )
    else:
        center, radius = zoom
        _positive(radius, "zoom radius")
        plane = _Plane.at(_coordinate(center))
        scale = 2 * radius / HEIGHT
    bounds = plane.rectangle(WIDTH * scale / 2, HEIGHT * scale / 2)
    path = Path(map_db).resolve()
    destination = Path(destination)
    if destination.suffix.lower() != ".png" or destination.resolve() == path:
        raise ValueError("The output must be a PNG separate from the input database")
    stat = path.stat()
    basemap, counts = _basemap(path, (stat.st_size, stat.st_mtime_ns), bounds)
    frame = basemap.copy()
    pen = ImageDraw.Draw(frame)
    clip = box(*bounds)
    transform = _pixel_transform(bounds)
    if not layers.keys() <= reference_routes.keys():
        raise ValueError("Every visible route must have a matching reference label")
    indices = {label: i for i, label in enumerate(reference_routes) if label in layers}
    for label, style in indices.items():
        points = [_coordinate(point) for point in layers[label]]
        if len(points) < 2:
            raise ValueError(f"Route {label!r} requires at least two vertices")
        route = LineString(points)
        visible = affine_transform(route.intersection(clip), transform)
        color = ROUTE_COLORS[style % len(ROUTE_COLORS)]
        for line in _parts(visible):
            if isinstance(line, LineString):
                coords = list(line.coords)
                _stroke(pen, coords, color, 6 if style == 0 else 5, style)
    _map_furniture(frame, scale)

    head, body, small = _font(29), _font(21), _font(17)
    title_lines = _wrap(title, head, WIDTH - 48)
    header = 24 + 39 * len(title_lines)
    rows = [
        (line, style, index)
        for label, style in indices.items()
        for index, line in enumerate(_wrap(label, body, WIDTH - 110))
    ]
    terrain_labels = [kind for kind in TERRAIN if kind in counts]
    chips, x, row = [], 24, 0
    for kind in terrain_labels:
        label, color = TERRAIN[kind]
        width = 37 + math.ceil(small.getlength(label))
        if x + width > WIDTH - 20:
            x, row = 24, row + 1
        chips.append((x, row, label, color))
        x += width
    source_lines = _wrap(attribution, small, WIDTH - 48)
    route_y = header + HEIGHT + 12
    terrain_y = route_y + len(rows) * 30 + (9 if rows else 0)
    source_y = terrain_y + ((row + 1) * 27 if chips else 0) + 8
    sheet = Image.new("RGB", (WIDTH, source_y + 24 * len(source_lines) + 14), "white")
    sheet.paste(frame, (0, header))
    pen = ImageDraw.Draw(sheet)
    for index, line in enumerate(title_lines):
        pen.text((24, 12 + 39 * index), line, fill=INK, font=head)
    for index, (label, style, line_index) in enumerate(rows):
        y = route_y + 30 * index
        if line_index == 0:
            _stroke(
                pen,
                [(24, y + 14), (79, y + 14)],
                ROUTE_COLORS[style % len(ROUTE_COLORS)],
                5,
                style,
            )
        pen.text((94, y), label, fill=INK, font=body)
    for x, row, label, color in chips:
        y = terrain_y + row * 27
        pen.rectangle((x, y + 5, x + 14, y + 17), fill=color)
        pen.text((x + 20, y), label, font=small, fill=INK)
    for index, line in enumerate(source_lines):
        pen.text((24, source_y + index * 24), line, font=small, fill=INK)
    destination.parent.mkdir(parents=True, exist_ok=True)
    sheet.save(destination, format="PNG")
    return MapSummary(bounds=bounds, metresPerPixel=scale, featureCounts=dict(counts))
