"""Local-only CHMv2 canopy statistics. No network or application dependencies.

Derived artifacts: Meta and WRI (2026), CHMv2, CC BY 4.0.
Source imagery for CHM © 2016 Vantor. See ATTRIBUTION.md.
"""

import argparse
import json
from dataclasses import asdict, dataclass
from pathlib import Path

import numpy as np
import rasterio
from pyproj import Geod, Transformer
from scipy import ndimage

ATTRIBUTION = (
    "Meta and World Resources Institute (WRI), 2026, CHMv2; CC BY 4.0; "
    "source imagery for CHM © 2016 Vantor. Derived analysis; registry accessed 2026-12-10. "
    "https://registry.opendata.aws/dataforgood-fb-forestsv2/"
)


@dataclass(frozen=True)
class Config:
    height_m: float = 2.0
    medium_fraction: float = 0.3
    dense_fraction: float = 0.7
    minimum_valid: float = 0.8

    def __post_init__(self):
        if not (np.isfinite(self.height_m) and self.height_m > 0):
            raise ValueError("height_m")
        if not 0 < self.medium_fraction < self.dense_fraction <= 1:
            raise ValueError("coverage thresholds")
        if not 0 < self.minimum_valid <= 1:
            raise ValueError("minimum_valid")


def load_local(path):
    path = Path(path)
    if not path.is_file():
        raise FileNotFoundError(path)
    with rasterio.open(path) as src:
        if src.count != 1 or not src.crs:
            raise ValueError("single-band georeferenced height raster required")
        height = src.read(1).astype(np.float32)
        valid = (src.read_masks(1) > 0) & np.isfinite(height) & (height >= 0)
        height[~valid] = 0
        profile = src.profile.copy()
        to_geo = Transformer.from_crs(src.crs, 4326, always_xy=True)
        x, y = src.xy(src.height // 2, src.width // 2)
        a = to_geo.transform(x, y)
        b = to_geo.transform(x + src.transform.a, y + src.transform.d)
        c = to_geo.transform(x + src.transform.b, y + src.transform.e)
        geod = Geod(ellps="WGS84")
        spacing = (abs(geod.inv(*a, *c)[2]), abs(geod.inv(*a, *b)[2]))
        metadata = {
            "shape": list(height.shape),
            "crs": src.crs.to_string(),
            "projected_pixel": [src.transform.a, src.transform.e],
            "ground_spacing_yx_m_at_center": spacing,
            "dtype": src.dtypes[0],
            "nodata": src.nodata,
            "tags": src.tags(),
            "compression": str(src.compression),
            "blocks": src.block_shapes,
            "scales": src.scales,
            "offsets": src.offsets,
        }
        if src.scales != (1.0,) or src.offsets != (0.0,):
            raise ValueError("non-default height units: apply scale/offset explicitly")
    return height, valid, profile, spacing, metadata


def local_metrics(height, valid, spacing, window_m, config):
    """Sliding physical window, evaluated at every native pixel; outside is missing."""
    size = tuple(max(1, round(window_m / s)) for s in spacing)
    vf = ndimage.uniform_filter(valid.astype(float), size=size, mode="constant")
    canopy = valid & (height >= config.height_m)
    covered = ndimage.uniform_filter(canopy.astype(float), size=size, mode="constant")
    fraction = np.divide(covered, vf, out=np.zeros_like(vf), where=vf > 0)
    mean = ndimage.uniform_filter(
        np.where(valid, height, 0).astype(float), size=size, mode="constant"
    )
    square = ndimage.uniform_filter(
        np.where(valid, height**2, 0).astype(float), size=size, mode="constant"
    )
    mean = np.divide(mean, vf, out=np.zeros_like(vf), where=vf > 0)
    square = np.divide(square, vf, out=np.zeros_like(vf), where=vf > 0)
    std = np.sqrt(np.maximum(0, square - mean**2))
    classes = classify(fraction, vf, config)
    classes[~valid] = 3
    return fraction, vf, std, classes, size


def classify(fraction, valid_fraction, config):
    classes = np.zeros(np.shape(fraction), dtype=np.uint8)
    classes[np.asarray(fraction) >= config.medium_fraction] = 1
    classes[np.asarray(fraction) >= config.dense_fraction] = 2
    unknown = (
        ~np.isfinite(fraction)
        | ~np.isfinite(valid_fraction)
        | (np.asarray(valid_fraction) < config.minimum_valid)
    )
    classes[unknown] = 3
    return classes


def distribution(values):
    values = np.asarray(values)
    if values.size == 0:
        return {
            "n": 0,
            "mean": None,
            "p10": None,
            "p50": None,
            "p90": None,
            "p99": None,
        }
    q = np.percentile(values, [10, 50, 90, 99]).tolist()
    return dict(
        zip(
            ("n", "mean", "p10", "p50", "p90", "p99"),
            [int(values.size), float(np.mean(values)), *q],
            strict=True,
        )
    )


def gaps(height, valid, spacing, config):
    """2D openings, not stem spacing; exclude components censored by edge/NoData."""
    open_mask = valid & (height < config.height_m)
    labels, n = ndimage.label(open_mask, structure=np.ones((3, 3)))
    edge = np.zeros(valid.shape, dtype=bool)
    edge[[0, -1], :] = True
    edge[:, [0, -1]] = True
    censored = edge | ndimage.binary_dilation(~valid, structure=np.ones((3, 3)))
    exclude = np.unique(labels[censored])
    counts = np.bincount(labels.ravel(), minlength=n + 1)
    kept = np.setdiff1d(np.arange(1, n + 1), exclude)
    area = counts[kept] * np.prod(spacing)
    distance = ndimage.distance_transform_edt(open_mask, sampling=spacing)
    radii = ndimage.maximum(distance, labels, index=kept) if kept.size else np.array([])
    return {
        "open_fraction_of_valid": float(open_mask.sum() / valid.sum())
        if valid.any()
        else None,
        "enclosed_components": len(kept),
        "censored_components": n - len(kept),
        "area_m2": distribution(area),
        "equivalent_diameter_m": distribution(2 * np.sqrt(area / np.pi)),
        "twice_max_center_distance_m": distribution(2 * radii),
    }


def analyze(height, valid, spacing, config):
    result = {
        "config": asdict(config),
        "pixels": height.size,
        "valid_fraction": float(valid.mean()),
        "valid_zero_fraction": float(((height == 0) & valid).sum() / valid.sum())
        if valid.any()
        else None,
        "height_m": distribution(height[valid]),
        "canopy_height_m": distribution(height[valid & (height >= config.height_m)]),
        "gaps": gaps(height, valid, spacing, config),
        "windows": {},
    }
    for window in (5, 10, 20, 50):
        fraction, vf, std, classes, size = local_metrics(
            height, valid, spacing, window, config
        )
        known = classes != 3
        result["windows"][str(window)] = {
            "native_window_pixels_yx": size,
            "known_fraction": float(known.mean()),
            "coverage": distribution(fraction[known]),
            "within_window_height_std_m": distribution(std[known]),
            "mixedness_4f1mf": distribution((4 * fraction * (1 - fraction))[known]),
            "class_fractions": np.bincount(classes.ravel(), minlength=4)
            .__truediv__(classes.size)
            .tolist(),
        }
    result["height_threshold_sensitivity"] = {
        str(t): float(((height >= t) & valid).sum() / valid.sum())
        if valid.any()
        else None
        for t in (1, 2, 3, 5)
    }
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--config", type=Path, default=Path(__file__).with_name("config.json")
    )
    args = parser.parse_args()
    config = Config(**json.loads(args.config.read_text()))
    height, valid, _, spacing, meta = load_local(args.input)
    result = analyze(height, valid, spacing, config)
    result.update(metadata=meta, attribution=ATTRIBUTION)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(
        json.dumps(result, ensure_ascii=False, indent=2, allow_nan=False) + "\n"
    )


if __name__ == "__main__":
    main()
