"""Read GPX tracks, track segments and routes without modifying the source."""

from dataclasses import dataclass
from pathlib import Path
from typing import Literal
from xml.etree import ElementTree


@dataclass(frozen=True, slots=True)
class GpxPart:
    """IDs and indices are local to source_path. All indices start at one."""

    id: str
    source_id: str
    source_path: Path
    kind: Literal["trkseg", "rte", "trk"]
    source_index: int
    segment_index: int | None
    name: str | None
    points: tuple[tuple[float, float], ...]


def _read_points(
    parent: ElementTree.Element, tag: str, part_id: str
) -> tuple[tuple[float, float], ...]:
    points: list[tuple[float, float]] = []
    for index, point in enumerate(parent.iterfind(tag), start=1):
        try:
            lon = float(point.attrib["lon"])
            lat = float(point.attrib["lat"])
        except (KeyError, ValueError):
            raise ValueError(f"{part_id}, point {index}: invalid lon/lat") from None
        if not (-180 <= lon <= 180 and -90 <= lat <= 90):
            raise ValueError(f"{part_id}, point {index}: invalid lon/lat")
        points.append((lon, lat))
    return tuple(points)


def read_gpx(path: Path) -> tuple[GpxPart, ...]:
    """Keep document order, source names, duplicate vertices and empty geometries.

    A route is one part. Each explicit track segment is one part. A track with
    no segments yields a single empty track record so it remains in an inventory.
    Standalone waypoints and vendor extensions are outside the line geometry.
    """
    try:
        root = ElementTree.parse(path).getroot()
    except ElementTree.ParseError:
        raise ValueError("Invalid GPX XML") from None
    prefix = root.tag.removesuffix("gpx")
    if root.tag != f"{prefix}gpx" or prefix not in {
        "",
        "{http://www.topografix.com/GPX/1/0}",
        "{http://www.topografix.com/GPX/1/1}",
    }:
        raise ValueError("Expected a supported GPX root")

    parts: list[GpxPart] = []
    route_index = track_index = 0
    for element in root:
        name = element.findtext(f"{prefix}name")
        if element.tag == f"{prefix}rte":
            route_index += 1
            source_id = f"rte-{route_index}"
            points = _read_points(element, f"{prefix}rtept", source_id)
            parts.append(
                GpxPart(
                    source_id, source_id, path, "rte", route_index, None, name, points
                )
            )
        elif element.tag == f"{prefix}trk":
            track_index += 1
            source_id = f"trk-{track_index}"
            segments = element.findall(f"{prefix}trkseg")
            if not segments:
                parts.append(
                    GpxPart(
                        source_id, source_id, path, "trk", track_index, None, name, ()
                    )
                )
            for index, segment in enumerate(segments, start=1):
                part_id = f"{source_id}-seg-{index}"
                points = _read_points(segment, f"{prefix}trkpt", part_id)
                parts.append(
                    GpxPart(
                        part_id,
                        source_id,
                        path,
                        "trkseg",
                        track_index,
                        index,
                        name,
                        points,
                    )
                )
    return tuple(parts)
