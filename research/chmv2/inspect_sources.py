"""Local, blockwise source and acquisition-metadata audit; publish aggregates only."""

import argparse
import hashlib
import json
from datetime import date
from pathlib import Path

import numpy as np
import rasterio
from analysis import ATTRIBUTION, Config, classify, load_local, local_metrics
from pyproj import Transformer
from shapely.geometry import box, shape
from shapely.ops import transform, unary_union


def acquisition_summary(features, footprint, project):
    dated, unknown, invalid = [], [], 0
    dates = []
    for feature in features:
        geometry = shape(feature["geometry"])
        if not geometry.is_valid:
            invalid += 1
            # Do not invent a corrected observation footprint.
            continue
        intersection = geometry.intersection(footprint)
        if intersection.is_empty:
            continue
        value = feature.get("properties", {}).get("acq_date")
        try:
            parsed = date.fromisoformat(value).isoformat()
            if parsed != value:
                raise ValueError("expected YYYY-MM-DD")
        except (TypeError, ValueError):
            unknown.append(intersection)
        else:
            dates.append(parsed)
            dated.append(intersection)
    area = transform(project, footprint).area
    coverage = transform(project, unary_union(dated)).area / area if dated else 0.0
    return {
        "dates": sorted(set(dates)),
        "dated_area_fraction": coverage,
        "undated_area_fraction": max(0.0, 1 - coverage),
        "unknown_date_intersections": len(unknown),
        "invalid_geometries_skipped": invalid,
    }


def inspect(root, output):
    provenance = json.loads((root / "provenance.json").read_text())
    project = Transformer.from_crs(4326, 6933, always_xy=True).transform
    result = {"attribution": ATTRIBUTION, "tiles": [], "samples": []}
    for tile in provenance["tiles"]:
        path = root / (tile["tile"] + ".tif")
        hist = np.zeros(256, dtype=np.int64)
        valid_count = 0
        with rasterio.open(path) as src:
            for _, window in src.block_windows(1):
                h = src.read(1, window=window)
                v = src.read_masks(1, window=window) > 0
                valid_count += int(v.sum())
                hist += np.bincount(h[v], minlength=256)
            result["tiles"].append(
                {
                    **{
                        k: tile[k]
                        for k in (
                            "region",
                            "tile",
                            "bytes",
                            "sha256",
                            "shape",
                            "crs",
                            "dtype",
                            "nodata",
                            "compression",
                            "blocks",
                        )
                    },
                    "projected_step_m": abs(src.transform.a),
                    "mask_flags": [
                        [f.name for f in flags] for flags in src.mask_flag_enums
                    ],
                    "image_structure": src.tags(ns="IMAGE_STRUCTURE"),
                    "overviews": src.overviews(1),
                    "valid_pixels_declared": valid_count,
                    "valid_fraction_declared": valid_count / (src.width * src.height),
                    "height_histogram_declared_valid_0_to_255": hist.tolist(),
                }
            )
        metadata_path = root / (tile["tile"] + ".geojson")
        document = json.loads(metadata_path.read_text())
        features = document["features"]
        schema = sorted({k for f in features for k in f["properties"]})
        result["tiles"][-1]["acquisition_metadata"] = {
            "bytes": metadata_path.stat().st_size,
            "sha256": hashlib.sha256(metadata_path.read_bytes()).hexdigest(),
            "type": document["type"],
            "crs": document.get("crs", "GeoJSON WGS84"),
            "properties": schema,
            "feature_count": len(features),
            "geometry_types": sorted({f["geometry"]["type"] for f in features}),
        }
        for sample in provenance["samples"]:
            if sample["tile"] != tile["tile"]:
                continue
            sample_path = root / sample["file"]
            with rasterio.open(sample_path) as src:
                footprint = transform(
                    Transformer.from_crs(src.crs, 4326, always_xy=True).transform,
                    box(*src.bounds),
                )
            h, v, _, spacing, _ = load_local(sample_path)
            config = Config()
            fraction, vf, _, classes, _ = local_metrics(h, v, spacing, 20, config)
            threshold_classes = {}
            for medium, dense in ((0.2, 0.6), (0.3, 0.7), (0.4, 0.8)):
                c = classify(
                    fraction, vf, Config(medium_fraction=medium, dense_fraction=dense)
                )
                c[~v] = 3
                threshold_classes[f"{medium}/{dense}"] = (
                    np.bincount(c.ravel(), minlength=4) / c.size
                ).tolist()
            missing = {}
            for ratio in (0.1, 0.3):
                modified = v.copy()
                modified[:, : round(h.shape[1] * ratio)] = False
                f, valid_fraction, _, c, _ = local_metrics(
                    h, modified, spacing, 20, config
                )
                missing[str(ratio)] = {
                    "kind": "artificial left strip removed; sensitivity, not observed missing data",
                    "coverage_over_remaining_valid": float(
                        ((h >= 2) & modified).sum() / modified.sum()
                    ),
                    "wrong_coverage_if_missing_counted_open": float(
                        ((h >= 2) & modified).mean()
                    ),
                    "unknown_fraction_by_minimum_valid": {
                        str(t): float(((valid_fraction < t) | ~modified).mean())
                        for t in (0.5, 0.8, 0.95)
                    },
                }
            result["samples"].append(
                {
                    "name": sample["name"],
                    "sha256": sample["sha256"],
                    "native_height_payload_bytes": int(h.size),
                    "prepared_native_geotiff_bytes": sample_path.stat().st_size,
                    "prepared_native_external_mask_bytes": sample_path.with_suffix(
                        ".tif.msk"
                    )
                    .stat()
                    .st_size
                    if sample_path.with_suffix(".tif.msk").exists()
                    else 0,
                    "ground_spacing_yx_m": spacing,
                    "native_area_m2": float(h.size * np.prod(spacing)),
                    "acquisition": acquisition_summary(features, footprint, project),
                    "class_threshold_sensitivity_20m": threshold_classes,
                    "artificial_missing_sensitivity": missing,
                    "observed_unknown_fraction_20m": float((classes == 3).mean()),
                }
            )
        print(tile["region"], flush=True)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(
        json.dumps(result, indent=2, ensure_ascii=False, allow_nan=False) + "\n"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prepared", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    inspect(args.prepared, args.output)


if __name__ == "__main__":
    main()
