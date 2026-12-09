"""Export only mapped operating subway stations from the checksum-locked OSM PBF."""

import argparse
import hashlib
import json
from pathlib import Path

import osmium


def is_metro_station(tags):
    return (
        tags.get("railway") == "station"
        and (tags.get("station") == "subway" or tags.get("subway") == "yes")
        and tags.get("disused", "no") == "no"
        and tags.get("abandoned", "no") == "no"
        and tags.get("construction", "no") == "no"
        and bool(tags.get("name:ru", tags.get("name", "")).strip())
    )


def export(pbf, output):
    lock = json.loads(Path(__file__).with_name("belarus.lock.json").read_text())
    with pbf.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    if actual != lock["source"]["sha256"]:
        raise ValueError("Metro source PBF checksum mismatch")
    stations = []

    processor = osmium.FileProcessor(str(pbf), entities=osmium.osm.NODE).with_filter(
        osmium.filter.TagFilter(("railway", "station"))
    )
    for node in processor:
        tags = dict(node.tags)
        if node.location.valid() and is_metro_station(tags):
            stations.append(
                {
                    "osm_id": node.id,
                    "name": tags.get("name:ru", tags.get("name", "")).strip(),
                    "longitude": node.location.lon,
                    "latitude": node.location.lat,
                    "tags": {
                        key: value
                        for key, value in sorted(tags.items())
                        if key in ("railway", "station", "subway")
                    },
                }
            )
    result = {
        "source": lock["source"],
        "attribution": "© OpenStreetMap contributors · ODbL 1.0",
        "stations": sorted(stations, key=lambda station: station["osm_id"]),
    }
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    print(f"Exported {len(stations)} subway station nodes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pbf", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    export(args.pbf, args.output)
