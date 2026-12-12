"""Online preparation only. Fetch published CHMv2, never a model. Raw files stay in work/."""

import argparse
import hashlib
import json
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np
import rasterio
from analysis import ATTRIBUTION
from pyproj import Transformer
from rasterio.windows import Window
from shapely.geometry import Point, box, mapping, shape
from shapely.ops import transform, unary_union

BASE = "https://dataforgood-fb-data.s3.amazonaws.com/"
PREFIX = "forests/v2/global/dinov3_global_chm_v2_ml3/"
BOUNDARY = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/ne_10m_admin_0_countries.geojson"


def fetch(url, target):
    if not target.exists():
        partial = target.with_name(target.name + ".part")
        try:
            with (
                urllib.request.urlopen(url, timeout=180) as response,
                partial.open("wb") as dst,
            ):
                while chunk := response.read(1024 * 1024):
                    dst.write(chunk)
            partial.replace(target)
        except BaseException:
            partial.unlink(missing_ok=True)
            raise
    return target


def listing(prefix, delimiter=None):
    token = None
    result = []
    folders = []
    ns = {"s": "http://s3.amazonaws.com/doc/2006-03-01/"}
    while True:
        params = {"list-type": "2", "prefix": prefix}
        if delimiter:
            params["delimiter"] = delimiter
        if token:
            params["continuation-token"] = token
        with urllib.request.urlopen(
            BASE + "?" + urllib.parse.urlencode(params), timeout=180
        ) as response:
            root = ET.fromstring(response.read())
        for obj in root.findall("s:Contents", ns):
            result.append(
                {
                    "key": obj.findtext("s:Key", namespaces=ns),
                    "bytes": int(obj.findtext("s:Size", namespaces=ns)),
                    "last_modified_not_observation": obj.findtext(
                        "s:LastModified", namespaces=ns
                    ),
                }
            )
        folders.extend(
            f.findtext("s:Prefix", namespaces=ns)
            for f in root.findall("s:CommonPrefixes", ns)
        )
        token = root.findtext("s:NextContinuationToken", namespaces=ns)
        if not token:
            return result, folders


def prepare(root):
    root.mkdir(parents=True, exist_ok=True)
    objects, folders = listing(PREFIX, "/")
    (root / "top_listing.json").write_text(
        json.dumps({"objects": objects, "folders": folders}, indent=2)
    )
    index_path = fetch(BASE + PREFIX + "tiles.geojson", root / "tiles.geojson")
    index = json.loads(index_path.read_text())
    index_crs = index.get("crs", {}).get("properties", {}).get("name", "EPSG:4326")
    if index_crs not in ("EPSG:4326", "urn:ogc:def:crs:OGC:1.3:CRS84"):
        to_wgs84 = Transformer.from_crs(index_crs, 4326, always_xy=True).transform
        index["features"] = [
            dict(f, geometry=mapping(transform(to_wgs84, shape(f["geometry"]))))
            for f in index["features"]
        ]
    country_path = fetch(BOUNDARY, root / "countries.geojson")
    countries = json.loads(country_path.read_text())
    boundary = shape(
        next(
            f["geometry"]
            for f in countries["features"]
            if f["properties"]["ADM0_A3"] == "BLR"
        )
    )
    features = [
        f for f in index["features"] if shape(f["geometry"]).intersects(boundary)
    ]
    project = Transformer.from_crs(4326, 6933, always_xy=True).transform
    area = transform(project, boundary).area
    covered = transform(
        project,
        unary_union([shape(f["geometry"]) for f in features]).intersection(boundary),
    ).area
    evidence = {
        "attribution": ATTRIBUTION,
        "index_bytes": index_path.stat().st_size,
        "index_sha256": hashlib.sha256(index_path.read_bytes()).hexdigest(),
        "index_crs": index.get("crs"),
        "index_features": len(index["features"]),
        "belarus_intersecting_tiles": len(features),
        "boundary_source": BOUNDARY,
        "boundary_sha256": hashlib.sha256(country_path.read_bytes()).hexdigest(),
        "boundary_area_km2": area / 1e6,
        "index_covered_fraction": covered / area,
        "top_level": {"objects": objects, "folders": folders},
        "tiles": [],
        "samples": [],
    }
    # Three broad regions, no routes or user locations; IDs and offsets only in ignored work.
    for region, lon, lat in (
        ("central", 27.5, 54.0),
        ("southwest", 25.5, 52.5),
        ("north", 29.0, 55.0),
    ):
        feature = next(
            f for f in features if shape(f["geometry"]).covers(Point(lon, lat))
        )
        tile = feature["properties"]["tile"]
        path = fetch(BASE + PREFIX + f"chm/{tile}.tif", root / f"{tile}.tif")
        fetch(BASE + PREFIX + f"metadata/{tile}.geojson", root / f"{tile}.geojson")
        print(f"downloaded {region}: {tile}, {path.stat().st_size} bytes", flush=True)
        with rasterio.open(path) as src:
            evidence["tiles"].append(
                {
                    "region": region,
                    "tile": tile,
                    "bytes": path.stat().st_size,
                    "sha256": hashlib.file_digest(
                        path.open("rb"), "sha256"
                    ).hexdigest(),
                    "shape": [src.height, src.width],
                    "crs": str(src.crs),
                    "dtype": src.dtypes,
                    "nodata": src.nodata,
                    "transform": list(src.transform),
                    "tags": src.tags(),
                    "compression": str(src.compression),
                    "blocks": src.block_shapes,
                    "index_properties": feature["properties"],
                }
            )
            candidates = []
            side = 1200
            for row in np.linspace(1500, src.height - side - 1500, 9).astype(int):
                for col in np.linspace(1500, src.width - side - 1500, 9).astype(int):
                    x, y = src.xy(row + side // 2, col + side // 2)
                    ll = Transformer.from_crs(src.crs, 4326, always_xy=True).transform(
                        x, y
                    )
                    if not boundary.contains(Point(*ll)):
                        continue
                    window = Window(int(col), int(row), side, side)
                    window_footprint = transform(
                        Transformer.from_crs(src.crs, 4326, always_xy=True).transform,
                        box(*src.window_bounds(window)),
                    )
                    if not boundary.covers(window_footprint):
                        continue
                    h = src.read(1, window=window, masked=True)
                    valid = ~np.ma.getmaskarray(h)
                    if valid.mean() < 0.95:
                        continue
                    cover = float(((h.data >= 2) & valid).sum() / valid.sum())
                    candidates.append((cover, window))
            for kind, target in (
                ("open", 0.02),
                ("sparse", 0.2),
                ("medium", 0.55),
                ("dense", 0.9),
            ):
                chosen = min(candidates, key=lambda c: abs(c[0] - target))
                candidates.remove(chosen)
                cover, window = chosen
                name = f"{region}_{kind}"
                sample = root / f"{name}.tif"
                profile = src.profile.copy()
                profile.update(
                    width=side,
                    height=side,
                    transform=src.window_transform(window),
                    driver="GTiff",
                    compress="deflate",
                )
                with rasterio.open(sample, "w", **profile) as dst:
                    dst.write(src.read(1, window=window), 1)
                    dst.write_mask(src.read_masks(1, window=window))
                    dst.update_tags(ATTRIBUTION=ATTRIBUTION)
                evidence["samples"].append(
                    {
                        "name": name,
                        "file": sample.name,
                        "target_coverage": target,
                        "observed_coverage": cover,
                        "tile": tile,
                        "window": list(window.flatten()),
                        "sha256": hashlib.file_digest(
                            sample.open("rb"), "sha256"
                        ).hexdigest(),
                    }
                )
    (root / "provenance.json").write_text(
        json.dumps(evidence, indent=2, ensure_ascii=False)
    )
    return evidence


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    prepare(args.output)


if __name__ == "__main__":
    main()
