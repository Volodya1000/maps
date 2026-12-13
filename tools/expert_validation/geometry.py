"""Compare WGS84 polylines in their supplied traversal direction.

Lengths sum inverse ellipsoidal geodesics between successive original vertices.
Deviations use straight segments in a common local azimuthal equidistant
projection. This is a regional planar approximation. Inspect max_radius_m to
judge the extent of the projection, especially for long-distance comparisons.

Directed mean, median, p95 and corridor fractions give each equal-length
interval one midpoint vote. Reported maxima also include original vertices.
Each planar directed maximum can underestimate the continuous maximum by at
most half the reported interval length. Fréchet is discrete on uniformly
spaced *interval endpoints*, preserving the direction of travel. Sampling
coarsens automatically up to the reported step when the vertex budget binds.
"""

import math
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Final, TypedDict

import numpy as np
import shapely
from numpy.typing import NDArray
from pyproj import Geod, Proj

type LonLat = tuple[float, float]
type Coordinates = NDArray[np.float64]


class DirectionalMetrics(TypedDict):
    mean_m: float
    median_m: float
    p95_m: float
    max_m: float
    overlap_fraction: dict[str, float]


class SampleSpacing(TypedDict):
    intervals: int
    actual_step_m: float


class Sampling(TypedDict):
    requested_step_m: float
    max_samples: int
    expert: SampleSpacing
    automatic: SampleSpacing


class Projection(TypedDict):
    name: str
    centre_longitude: float
    centre_latitude: float
    max_radius_m: float


class Comparison(TypedDict):
    expert_length_m: float
    automatic_length_m: float
    absolute_length_difference_m: float
    relative_length_difference: float | None
    expert_to_automatic: DirectionalMetrics
    automatic_to_expert: DirectionalMetrics
    hausdorff_m: float
    frechet_m: float
    sampling: Sampling
    projection: Projection


_GEODESIC: Final = Geod(ellps="WGS84")
# Discrete Fréchet visits a grid with up to this many vertices on each side.
_MAX_FRECHET_VERTICES: Final = 2048
_CORRIDOR_RADII_M: Final = (10, 25, 50)


def _coordinates(points: Sequence[LonLat]) -> Coordinates:
    if len(points) == 0:
        return np.empty((0, 2), dtype=np.float64)
    array = np.asarray(points, dtype=np.float64)
    if array.ndim != 2 or array.shape[1] != 2:
        raise ValueError("Expected coordinate pairs in longitude, latitude order")
    if not (np.isfinite(array).all() and (np.abs(array) <= [180, 90]).all()):
        raise ValueError("Coordinates must be finite WGS84 longitude/latitude pairs")
    return array


def _length(coords: Coordinates) -> float:
    return float(_GEODESIC.line_length(coords[:, 0], coords[:, 1]))


def length_metres(points: Sequence[LonLat]) -> float:
    """Sum original WGS84 segment lengths in metres. Empty and single points have length zero."""
    return _length(_coordinates(points))


def _local_projection(coords: Coordinates) -> tuple[Proj, Projection]:
    # The midpoint of the shortest covering longitude arc also works across
    # the antimeridian and is independent of order or repeat vertex density.
    longitudes = np.sort(coords[:, 0] % 360)
    gaps = np.diff(longitudes, append=longitudes[0] + 360)
    gap_index = int(np.argmax(gaps))
    centre_lon = (longitudes[gap_index] + gaps[gap_index] / 2) % 360 - 180
    centre_lat = (coords[:, 1].min() + coords[:, 1].max()) / 2
    projection = Proj(
        proj="aeqd", ellps="WGS84", lon_0=centre_lon, lat_0=centre_lat, units="m"
    )
    return projection, {
        "name": "WGS84 azimuthal equidistant",
        "centre_longitude": float(centre_lon),
        "centre_latitude": float(centre_lat),
        "max_radius_m": 0.0,
    }


@dataclass
class _ProjectedRoute:
    vertices: Coordinates
    boundaries: Coordinates
    midpoints: Coordinates
    spacing: SampleSpacing


def _project_and_sample(
    coords: Coordinates, projection: Proj, sample_step_m: float, max_samples: int
) -> _ProjectedRoute:
    x, y = projection(coords[:, 0].tolist(), coords[:, 1].tolist(), errcheck=True)
    vertices = np.column_stack((x, y))
    steps = np.hypot(*np.diff(vertices, axis=0).T)
    cumulative = np.concatenate(([0.0], np.cumsum(steps)))
    # Compression affects interpolation only. Original GPX vertices are unmodified.
    keep = np.concatenate(([True], np.diff(cumulative) > 0))
    vertices, cumulative = vertices[keep], cumulative[keep]
    length = float(cumulative[-1])
    if length == 0:
        return _ProjectedRoute(
            vertices, vertices, vertices, {"intervals": 0, "actual_step_m": 0.0}
        )
    intervals = math.ceil(min(length / sample_step_m, max_samples - 1))
    boundaries = np.linspace(0, length, intervals + 1)
    midpoints = (boundaries[:-1] + boundaries[1:]) / 2

    def interpolate(offsets: Coordinates) -> Coordinates:
        return np.column_stack(
            [np.interp(offsets, cumulative, axis) for axis in vertices.T]
        )

    return _ProjectedRoute(
        vertices,
        interpolate(boundaries),
        interpolate(midpoints),
        {"intervals": intervals, "actual_step_m": length / intervals},
    )


def _directional_metrics(
    source: _ProjectedRoute, target: _ProjectedRoute
) -> DirectionalMetrics:
    vertices = target.vertices
    if len(vertices) == 1:
        targets = shapely.points(vertices)
    else:
        targets = shapely.linestrings(np.stack((vertices[:-1], vertices[1:]), axis=1))
    # A segment index keeps midpoint-to-original-polyline distances practical
    # even if the GPS recording is much denser than the requested sampling.
    tree = shapely.STRtree(targets)

    def distances_to_target(coords: Coordinates) -> Coordinates:
        _, distances = tree.query_nearest(
            shapely.points(coords), return_distance=True, all_matches=False
        )
        return distances

    distances = distances_to_target(source.midpoints)
    median, p95 = np.percentile(distances, [50, 95])
    return {
        "mean_m": float(distances.mean()),
        "median_m": float(median),
        "p95_m": float(p95),
        "max_m": float(
            max(distances.max(), distances_to_target(source.vertices).max())
        ),
        "overlap_fraction": {
            str(radius): float(np.mean(distances <= radius))
            for radius in _CORRIDOR_RADII_M
        },
    }


def _sampled_line(route: _ProjectedRoute) -> shapely.Geometry:
    if len(route.boundaries) == 1:
        return shapely.Point(route.boundaries[0])
    return shapely.LineString(route.boundaries)


def compare_routes(
    expert: Sequence[LonLat],
    automatic: Sequence[LonLat],
    *,
    sample_step_m: float = 10.0,
    max_samples: int = 1024,
) -> Comparison:
    """Return plain JSON values. Overlap and relative length difference are fractions.

    relative_length_difference divides the absolute length difference by the
    expert length. A zero-length expert yields None. For a singleton location,
    its one distance supplies all directed summaries and corridor fractions.
    """
    if not (math.isfinite(sample_step_m) and sample_step_m > 0):
        raise ValueError(
            f"sample_step_m must be finite and positive, got {sample_step_m}"
        )
    if not (isinstance(max_samples, int) and 2 <= max_samples <= _MAX_FRECHET_VERTICES):
        raise ValueError(
            f"max_samples must be an integer from 2 to {_MAX_FRECHET_VERTICES}, got {max_samples}"
        )
    expert_coords, automatic_coords = _coordinates(expert), _coordinates(automatic)
    if not (len(expert_coords) and len(automatic_coords)):
        raise ValueError(
            "Both expert and automatic routes must contain at least one coordinate"
        )
    projection, description = _local_projection(
        np.vstack((expert_coords, automatic_coords))
    )
    expert_route = _project_and_sample(
        expert_coords, projection, sample_step_m, max_samples
    )
    automatic_route = _project_and_sample(
        automatic_coords, projection, sample_step_m, max_samples
    )
    description["max_radius_m"] = float(
        max(np.hypot(*r.vertices.T).max() for r in (expert_route, automatic_route))
    )
    expert_length, automatic_length = _length(expert_coords), _length(automatic_coords)
    difference = abs(automatic_length - expert_length)
    outward = _directional_metrics(expert_route, automatic_route)
    inward = _directional_metrics(automatic_route, expert_route)
    return {
        "expert_length_m": expert_length,
        "automatic_length_m": automatic_length,
        "absolute_length_difference_m": difference,
        "relative_length_difference": difference / expert_length
        if expert_length
        else None,
        "expert_to_automatic": outward,
        "automatic_to_expert": inward,
        "hausdorff_m": max(outward["max_m"], inward["max_m"]),
        "frechet_m": float(
            shapely.frechet_distance(
                _sampled_line(expert_route), _sampled_line(automatic_route)
            )
        ),
        "sampling": {
            "requested_step_m": sample_step_m,
            "max_samples": max_samples,
            "expert": expert_route.spacing,
            "automatic": automatic_route.spacing,
        },
        "projection": description,
    }
