"""Run real local samples through native analysis, storage benchmarks and figures."""

import argparse
import csv
import json
import os
import platform
import subprocess
import sys
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
import rasterio
from affine import Affine
from analysis import ATTRIBUTION, Config, analyze, classify, load_local, local_metrics
from matplotlib.colors import ListedColormap
from pyproj import Transformer
from rasterio.warp import Resampling, reproject, transform_bounds
from scipy import ndimage
from storage import read_any, write_packed, write_tiles, write_vector


def project_grid(
    array, source_profile, target_profile, method=Resampling.nearest, nodata=None
):
    result = np.zeros(
        (target_profile["height"], target_profile["width"]), dtype=array.dtype
    )
    reproject(
        array,
        result,
        src_transform=source_profile["transform"],
        src_crs=source_profile["crs"],
        dst_transform=target_profile["transform"],
        dst_crs=target_profile["crs"],
        resampling=method,
        src_nodata=nodata,
        dst_nodata=nodata,
    )
    return result


def output_profile(profile, step):
    x, y = profile["transform"] * (profile["width"] / 2, profile["height"] / 2)
    lon, lat = Transformer.from_crs(profile["crs"], 4326, always_xy=True).transform(
        x, y
    )
    crs = f"EPSG:{32600 + int((lon + 180) // 6) + 1 if lat >= 0 else 32700 + int((lon + 180) // 6) + 1}"
    bounds = rasterio.transform.array_bounds(
        profile["height"], profile["width"], profile["transform"]
    )
    left, bottom, right, top = transform_bounds(profile["crs"], crs, *bounds)
    # Crop to complete output cells; boundary rounding is reported in area denominator.
    return {
        "driver": "GTiff",
        "count": 1,
        "dtype": "uint8",
        "nodata": 255,
        "crs": crs,
        "transform": Affine(step, 0, left, 0, -step, top),
        "width": int((right - left) // step),
        "height": int((top - bottom) // step),
    }


def fidelity(reference, restored, valid, spacing):
    a, b = reference & valid, restored & valid
    intersection, union = (a & b).sum(), (a | b).sum()
    edge_a = (a ^ ndimage.binary_erosion(a)) & valid
    edge_b = (b ^ ndimage.binary_erosion(b)) & valid
    precision = (edge_b & ndimage.binary_dilation(edge_a)).sum() / max(1, edge_b.sum())
    recall = (edge_a & ndimage.binary_dilation(edge_b)).sum() / max(1, edge_a.sum())
    labels, n = ndimage.label(a)
    counts = np.bincount(labels.ravel(), minlength=n + 1)
    small = np.flatnonzero((counts * np.prod(spacing) <= 25) & (np.arange(n + 1) != 0))
    detected = np.unique(labels[b])
    return {
        "canopy_iou": float(intersection / union) if union else 1.0,
        "edge_f1_native_pixel_tolerance": (
            float(2 * precision * recall / (precision + recall))
            if precision + recall
            else (0.0 if edge_a.any() or edge_b.any() else None)
        ),
        "small_native_components_le25m2": len(small),
        "small_component_any_pixel_recall": float(np.isin(small, detected).mean())
        if small.size
        else None,
    }


def run_sample(path, out, config):
    height, valid, profile, spacing, metadata = load_local(path)
    stats = analyze(height, valid, spacing, config)
    fraction, vf, _, native_classes, _ = local_metrics(
        height, valid, spacing, 20, config
    )
    canopy = (height >= config.height_m) & valid
    stats.update(name=path.stem, metadata=metadata, attribution=ATTRIBUTION)
    rows, scales = [], []
    native_area = height.size * np.prod(spacing)
    for step in (1, 2, 5, 10, 20):
        target = output_profile(profile, step)
        if np.any(height[valid] > 254) or np.any(
            height[valid] != np.floor(height[valid])
        ):
            raise ValueError("storage experiment requires integer-metre heights 0..254")
        source_height = np.where(valid, height, 255).astype(np.uint8)
        h = project_grid(source_height, profile, target, nodata=255)
        v = project_grid(valid.astype(np.float32), profile, target, Resampling.average)
        f = project_grid(
            (fraction * valid).astype(np.float32), profile, target, Resampling.average
        )
        f = np.divide(f, v, out=np.zeros_like(f), where=v > 0)
        window_valid = project_grid(
            vf.astype(np.float32), profile, target, Resampling.average
        )
        classes = classify(f, np.minimum(window_valid, v), config)
        binary_f = project_grid(
            canopy.astype(np.float32), profile, target, Resampling.average
        )
        binary_f = np.divide(binary_f, v, out=np.zeros_like(binary_f), where=v > 0)
        binary = ((binary_f >= 0.5) & (v >= config.minimum_valid)).astype(np.uint8)
        masks = binary | ((v < config.minimum_valid).astype(np.uint8) << 1)
        h[v < config.minimum_valid] = 255
        output = out / f"{path.stem}_{step}m"
        output.mkdir(parents=True, exist_ok=True)
        paths = []
        for compression in (None, "deflate"):
            dest = output / f"height_{compression or 'raw'}.tif"
            with rasterio.open(
                dest,
                "w",
                **target,
                compress=compression,
                tiled=True,
                blockxsize=256,
                blockysize=256,
            ) as dst:
                dst.write(h, 1)
                dst.update_tags(ATTRIBUTION=ATTRIBUTION)
            paths.append((dest, "height", h))
        for label, array, bits in (
            ("binary_canopy", binary, 1),
            ("binary_with_validity", masks, 2),
            ("classes2", classes, 2),
        ):
            for compressed in (False, True):
                dest = output / f"{label}_{'zlib' if compressed else 'raw'}.bin"
                write_packed(dest, array, compressed, bits)
                paths.append((dest, label, array))
        for sparse in (False, True):
            dest = output / f"{'sparse' if sparse else 'tiled'}.sqlite"
            if dest.exists():
                dest.unlink()
            write_tiles(dest, classes, sparse)
            paths.append((dest, "classes2", classes))
        dest = output / "vector.gz"
        write_vector(dest, classes)
        paths.append((dest, "classes2", classes))
        for dest, semantic, expected in paths:
            np.testing.assert_array_equal(read_any(dest), expected)
            result = subprocess.run(
                [
                    sys.executable,
                    str(Path(__file__).with_name("benchmark.py")),
                    str(dest),
                ],
                check=True,
                capture_output=True,
                text=True,
            )
            bench = json.loads(result.stdout)
            rows.append(
                {
                    "sample": path.stem,
                    "step_m": step,
                    "format": dest.name,
                    "semantics": semantic,
                    "bytes": dest.stat().st_size,
                    "pixels": expected.size,
                    "raw_information_bytes": (
                        expected.size * (1 if semantic == "binary_canopy" else 2) + 7
                    )
                    // 8
                    if semantic != "height"
                    else expected.size,
                    # Use the same native footprint for every format and step.
                    # UTM bounding rectangles include rotated exterior corners.
                    "represented_area_m2": native_area,
                    "output_rectangle_area_m2": expected.size * step**2,
                    "output_valid_fraction": float((v >= config.minimum_valid).mean()),
                    "attribution": ATTRIBUTION,
                    **bench,
                }
            )
        restored = project_grid(binary, target, profile).astype(bool)
        restored_classes = project_grid(classes, target, profile)
        quality = fidelity(canopy, restored, valid, spacing)
        quality.update(
            step_m=step,
            sample=path.stem,
            native_area_m2=native_area,
            attribution=ATTRIBUTION,
            class_agreement_native=float(
                (restored_classes[valid] == native_classes[valid]).mean()
            ),
        )
        scales.append(quality)
    # De-georeferenced comparative figures, no routes, axes, coordinates or basemap.
    fig, axes = plt.subplots(1, 3, figsize=(10, 3.6))
    axes[0].imshow(
        np.where(valid, height, np.nan),
        vmin=0,
        vmax=35,
        cmap="viridis",
        interpolation="nearest",
    )
    axes[0].set_title("Native CHMv2, 0–35 m")
    axes[1].imshow(
        np.where(valid, canopy, np.nan),
        vmin=0,
        vmax=1,
        cmap="Greens",
        interpolation="nearest",
    )
    axes[1].set_title(f"Height ≥ {config.height_m:g} m")
    axes[2].imshow(
        native_classes,
        vmin=0,
        vmax=3,
        cmap=ListedColormap(["#e7d7aa", "#9fbd72", "#235c36", "#888888"]),
        interpolation="nearest",
    )
    axes[2].set_title("20 m window, native grid")
    for ax in axes:
        ax.axis("off")
    fig.suptitle(path.stem.replace("_", " "))
    fig.text(
        0.5,
        0.01,
        "Meta & WRI 2026 CHMv2 · CC BY 4.0 · CHM imagery © 2016 Vantor · derived, no georeference",
        ha="center",
        fontsize=7,
    )
    fig.tight_layout(rect=(0, 0.05, 1, 0.95))
    fig.savefig(
        out / f"{path.stem}.png", dpi=160, metadata={"Description": ATTRIBUTION}
    )
    plt.close(fig)
    return stats, rows, scales


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("inputs", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--config", type=Path, default=Path(__file__).with_name("config.json")
    )
    args = parser.parse_args()
    config = Config(**json.loads(args.config.read_text()))
    args.output.mkdir(parents=True, exist_ok=True)
    provenance = json.loads((args.inputs / "provenance.json").read_text())
    stats, rows, scales = [], [], []
    for sample in provenance["samples"]:
        print(sample["name"], flush=True)
        s, r, q = run_sample(args.inputs / sample["file"], args.output, config)
        stats.append(s)
        rows.extend(r)
        scales.extend(q)
    environment = {
        "platform": platform.platform(),
        "python": sys.version,
        "cpu": platform.processor(),
        "cpu_count": os.cpu_count(),
        "rasterio_gdal": rasterio.__gdal_version__,
        "measurement": "fresh executable Linux VmHWM includes imports; 7 warm full reads; OS page cache uncontrolled; no phone/Win7",
    }
    for name, data in (
        ("statistics.json", stats),
        ("fidelity.json", scales),
        ("environment.json", environment),
    ):
        (args.output / name).write_text(
            json.dumps(data, indent=2, ensure_ascii=False, allow_nan=False) + "\n"
        )
    with (args.output / "storage.csv").open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


if __name__ == "__main__":
    main()
