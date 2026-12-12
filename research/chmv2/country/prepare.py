"""Build a national forest package from the verified Belarus OSM data and CHMv2 inventory."""

import argparse
import gzip
import hashlib
import json
import shutil
import sqlite3
import subprocess
import tempfile
import time
import urllib.request
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

from .blocks import run
from .grid import process
from .previews import prepare_previews

RESEARCH = Path(__file__).resolve().parents[1]
BASE = "https://dataforgood-fb-data.s3.amazonaws.com/forests/v2/global/dinov3_global_chm_v2_ml3/chm/"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def prepare_source(args):
    item, database, products, library = args
    tile = item["tile"]
    if (products / (tile + ".bin")).exists():
        return
    with tempfile.TemporaryDirectory(dir=products) as tmp:
        local = Path(tmp) / (tile + ".tif")
        for attempt in range(3):
            try:
                request = urllib.request.Request(
                    BASE + tile + ".tif", headers={"If-Match": item["etag"]}
                )
                with (
                    urllib.request.urlopen(request, timeout=180) as remote,
                    local.open("wb") as target,
                ):
                    if (
                        remote.status != 200
                        or remote.headers.get("ETag") != item["etag"]
                    ):
                        raise ValueError(f"CHMv2 identity differs for {tile}")
                    shutil.copyfileobj(remote, target, 1024 * 1024)
                if local.stat().st_size != item["bytes"]:
                    raise ValueError(f"Incomplete source {tile}")
                break
            except (OSError, ValueError):
                if attempt == 2:
                    raise
                time.sleep(2**attempt)
        process(local, database, products, library)


def prepare(package, work, destination, workers):
    manifest = json.loads((package / "manifest.json").read_text())
    if manifest["region_id"] != "belarus" or "canopy_grid_version" in manifest:
        raise ValueError("Expected an unmodified Belarus country package")
    if destination.exists():
        raise FileExistsError(destination)
    work.mkdir(parents=True, exist_ok=True)
    destination.parent.mkdir(parents=True, exist_ok=True)
    inventory_path = RESEARCH / "evidence/object-audit.json"
    inventory = json.loads(inventory_path.read_text())["results"]
    recipe = hashlib.sha256()
    for source in [
        inventory_path,
        *(
            Path(__file__).parent / name
            for name in ("prepare.py", "grid.py", "counts.cpp", "blocks.py")
        ),
    ]:
        recipe.update(source.read_bytes())
    products = work / (manifest["database_sha256"] + "-" + recipe.hexdigest())
    products.mkdir(exist_ok=True)
    with (
        tempfile.TemporaryDirectory(dir=work) as scratch,
        tempfile.TemporaryDirectory(dir=destination.parent) as staging,
    ):
        database = Path(scratch) / "geodata.sqlite"
        with (
            gzip.open(package / "geodata.sqlite.gz", "rb") as src,
            database.open("wb") as dst,
        ):
            shutil.copyfileobj(src, dst, 1024 * 1024)
        if digest(database) != manifest["database_sha256"]:
            raise ValueError("Base database checksum differs")
        library = Path(scratch) / "counts.so"
        subprocess.run(
            [
                "c++",
                "-std=c++17",
                "-O3",
                "-shared",
                "-fPIC",
                str(Path(__file__).with_name("counts.cpp")),
                "-o",
                str(library),
            ],
            check=True,
        )
        with ProcessPoolExecutor(workers) as pool:
            for _ in pool.map(
                prepare_source, ((i, database, products, library) for i in inventory)
            ):
                pass
        run([products / (item["tile"] + ".bin") for item in inventory], database)
        with sqlite3.connect(database) as connection:
            if connection.execute("select count(*) from canopy_sources").fetchone()[
                0
            ] != len(inventory):
                raise ValueError("Incomplete national forest inventory")
            prepare_previews(connection, manifest["bounds"])
        output = Path(staging) / "package"
        output.mkdir()
        shutil.copytree(package / "licenses", output / "licenses")
        shutil.copyfile(package / "NOTICE.txt", output / "NOTICE.txt")
        write_package(output, database, manifest, len(inventory))
        output.rename(destination)


def write_package(package, result, manifest, source_count):
    manifest.update(
        canopy_grid_version=3,
        canopy_previews=True,
        route_examples=json.loads(
            Path(__file__).with_name("examples.json").read_text()
        ),
        database_sha256=digest(result),
        attribution=manifest["attribution"] + " · Meta/WRI CHMv2 (CC BY 4.0)",
        status="Беларусь · офлайн-карта с измерениями крон CHMv2",
    )
    manifest["sources"].append(
        {
            "name": "Meta/WRI CHMv2",
            "license": "CC BY 4.0",
            "url": "https://registry.opendata.aws/dataforgood-fb-forestsv2/",
            "source_tiles": source_count,
        }
    )
    output = package / "geodata.sqlite.gz"
    with (
        result.open("rb") as src,
        gzip.open(output.with_suffix(".tmp"), "wb", compresslevel=1) as dst,
    ):
        shutil.copyfileobj(src, dst, 1024 * 1024)
    output.with_suffix(".tmp").replace(output)
    (package / "licenses").mkdir(exist_ok=True)
    shutil.copyfile(RESEARCH / "ATTRIBUTION.md", package / "licenses/CHMv2.md")
    (package / "manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n"
    )
    print(
        "Country source tiles:",
        source_count,
        "database bytes:",
        result.stat().st_size,
        flush=True,
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("work", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--workers", type=int, default=3)
    options = parser.parse_args()
    prepare(options.package, options.work, options.destination, options.workers)
