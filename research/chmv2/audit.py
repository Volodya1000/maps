"""Online source audit. Run after prepare; HEAD every indexed Belarus tile.

This verifies object existence/bytes, not every pixel's valid mask. Dates from
Last-Modified are explicitly excluded from observation metadata.
"""

import argparse
import concurrent.futures
import json
import urllib.request
from pathlib import Path

from analysis import ATTRIBUTION
from prepare import BASE, PREFIX, listing
from pyproj import Transformer
from shapely.geometry import mapping, shape
from shapely.ops import transform


def head_tile(feature):
    tile = str(feature["properties"]["tile"])
    request = urllib.request.Request(BASE + PREFIX + f"chm/{tile}.tif", method="HEAD")
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            return {
                "tile": tile,
                "status": response.status,
                "bytes": int(response.headers["Content-Length"]),
                "etag": response.headers.get("ETag"),
                "last_modified_not_observation": response.headers.get("Last-Modified"),
            }
    except (OSError, ValueError) as error:
        return {"tile": tile, "error": type(error).__name__, "detail": str(error)}


def audit(root):
    index = json.loads((root / "tiles.geojson").read_text())
    index_crs = index.get("crs", {}).get("properties", {}).get("name", "EPSG:4326")
    if index_crs not in ("EPSG:4326", "urn:ogc:def:crs:OGC:1.3:CRS84"):
        to_wgs84 = Transformer.from_crs(index_crs, 4326, always_xy=True).transform
        index["features"] = [
            dict(f, geometry=mapping(transform(to_wgs84, shape(f["geometry"]))))
            for f in index["features"]
        ]
    countries = json.loads((root / "countries.geojson").read_text())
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
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        results = list(pool.map(head_tile, features))
    top = json.loads((root / "top_listing.json").read_text())
    sidecar_listing = {}
    for folder in top["folders"]:
        if folder.rstrip("/").endswith("chm"):
            continue
        # Inventory only actual published prefixes, no assumed metadata path/date.
        objects, subfolders = listing(folder, "/")
        sidecar_listing[folder] = {
            "count": len(objects),
            "first_10": objects[:10],
            "subfolders": subfolders,
        }
    result = {
        "attribution": ATTRIBUTION,
        "indexed_tiles": len(features),
        "head_ok": sum(r.get("status") == 200 for r in results),
        "whole_intersecting_cogs_bytes": sum(r.get("bytes", 0) for r in results),
        "results": results,
        "published_sidecar_inventory": sidecar_listing,
        "pixel_coverage_claim": "Not verified countrywide: HEAD and index do not prove valid pixels",
        "observation_dates": "Inspect actual acquisition fields/rasters from inventory; never use object modification time",
    }
    (root / "audit.json").write_text(json.dumps(result, indent=2, ensure_ascii=False))
    print(json.dumps({k: v for k, v in result.items() if k != "results"}, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prepared", type=Path)
    args = parser.parse_args()
    audit(args.prepared)


if __name__ == "__main__":
    main()
