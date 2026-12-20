"""Require the measured national forest layer, independently of country coverage."""

import argparse
import json
import sqlite3
import struct
import zlib
from contextlib import closing
from pathlib import Path

INVENTORY = (
    Path(__file__).resolve().parents[1] / "research/chmv2/evidence/object-audit.json"
)


def check_preview(png):
    if not png or not png.startswith(b"\x89PNG\r\n\x1a\n"):
        raise ValueError("Invalid canopy preview PNG signature")
    offset, pixels, dimensions = 8, bytearray(), None
    while offset + 12 <= len(png):
        size = int.from_bytes(png[offset : offset + 4], "big")
        end = offset + 8 + size
        kind, data = png[offset + 4 : offset + 8], png[offset + 8 : end]
        if end + 4 > len(png) or zlib.crc32(kind + data) != int.from_bytes(
            png[end : end + 4], "big"
        ):
            raise ValueError("Invalid canopy preview PNG chunk")
        if kind == b"IHDR":
            if offset != 8 or size != 13:
                raise ValueError("Invalid canopy preview PNG header")
            width, height, bits, colour, compression, filtering, interlace = (
                struct.unpack(">IIBBBBB", data)
            )
            channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}.get(colour)
            if (
                not width
                or not height
                or not channels
                or bits not in (1, 2, 4, 8, 16)
                or compression
                or filtering
                or interlace
            ):
                raise ValueError("Unsupported canopy preview PNG format")
            dimensions = (height, 1 + (width * channels * bits + 7) // 8)
        elif kind == b"IDAT":
            pixels.extend(data)
        elif kind == b"IEND":
            if not dimensions or end + 4 != len(png):
                raise ValueError("Incomplete canopy preview PNG")
            image = zlib.decompress(pixels)
            height, stride = dimensions
            if len(image) != height * stride or any(
                image[y * stride] > 4 for y in range(height)
            ):
                raise ValueError("Invalid canopy preview PNG pixels")
            return
        offset = end + 4
    raise ValueError("Incomplete canopy preview PNG")


def check_canopy(database, manifest):
    if (
        manifest.get("region_id") != "belarus"
        or manifest.get("canopy_grid_version") != 3
        or manifest.get("canopy_previews") is not True
    ):
        raise ValueError(
            "Full Belarus measured canopy grid v3 and previews are required"
        )
    tiles = {
        item["tile"]
        for item in json.loads(INVENTORY.read_text(encoding="utf-8"))["results"]
    }
    if not any(
        source.get("name") == "Meta/WRI CHMv2"
        and source.get("source_tiles") == len(tiles)
        and source.get("license") == "CC BY 4.0"
        for source in manifest.get("sources", [])
    ):
        raise ValueError("National CHMv2 source inventory is missing from the manifest")
    with closing(
        sqlite3.connect(database.resolve().as_uri() + "?mode=ro", uri=True)
    ) as db:
        actual = {row[0] for row in db.execute("SELECT tile FROM canopy_sources")}
        if actual != tiles:
            raise ValueError(
                "Bundled CHMv2 source tiles differ from the national inventory"
            )
        blocks = 0
        try:
            for (payload,) in db.execute("SELECT payload FROM canopy_blocks"):
                if not payload or len(zlib.decompress(payload)) != 4 * 128 * 128:
                    raise ValueError("Invalid bundled CHMv2 measurement block")
                blocks += 1
            if not blocks:
                raise ValueError("Bundled CHMv2 measurement blocks are missing")
            for table in ("map_overview", "regional_previews"):
                count = 0
                for (png,) in db.execute(f"SELECT canopy_png FROM {table}"):
                    check_preview(png)
                    count += 1
                if not count:
                    raise ValueError(f"Bundled CHMv2 previews are missing: {table}")
        except zlib.error as error:
            raise ValueError("Invalid compression in bundled CHMv2 data") from error
    return {"grid_version": 3, "source_tiles": len(tiles), "blocks": blocks}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument(
        "--require-canopy", action=argparse.BooleanOptionalAction, default=True
    )
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    result = None
    if args.require_canopy:
        if not (args.package / "licenses/CHMv2.md").read_bytes():
            raise ValueError("Bundled CHMv2 attribution is empty")
        result = check_canopy(
            args.package / "geodata.sqlite",
            json.loads((args.package / "manifest.json").read_text(encoding="utf-8")),
        )
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps({"canopy": result}, indent=2) + "\n")
