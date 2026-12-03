"""One normalization contract for source OSM way attributes in both importers.

Counts remain explicit: a total never supplies a directional split. Values and
conflicts are retained for inspection; no 1+1 or construction approval is inferred.
"""

import json
import re
import sqlite3
from collections.abc import Mapping
from typing import TypedDict

CONDITIONAL_TAG_KEYS = (
    "oneway:conditional",
    "lanes:conditional",
    "lanes:forward:conditional",
    "lanes:backward:conditional",
    "lanes:both_ways:conditional",
    "lanes:reversible:conditional",
    "reversible:conditional",
    "dual_carriageway:conditional",
)

TAG_KEYS = (
    "highway",
    "surface",
    "lanes",
    "lanes:forward",
    "lanes:backward",
    "lanes:both_ways",
    "oneway",
    "lanes:reversible",
    "reversible",
    "dual_carriageway",
) + CONDITIONAL_TAG_KEYS


class RoadAttributes(TypedDict):
    surface: str
    surface_value: str | None
    direction: str
    lanes_total: int | None
    lanes_forward: int | None
    lanes_backward: int | None
    lanes_centre: int | None
    conflicts: list[str]
    source_tags: dict[str, str]


def normalize(tags: Mapping[str, str]) -> RoadAttributes:
    conflicts: list[str] = [key for key in CONDITIONAL_TAG_KEYS if key in tags]
    value = tags.get("surface", "").strip().lower()
    surface = {
        "ground": "Dirt",
        "dirt": "Dirt",
        "earth": "Dirt",
        "sand": "Sand",
        "asphalt": "Asphalt",
    }.get(value, "Other")
    if value in ("", "unknown"):
        surface = "Unknown"
    elif any(separator in value for separator in (";", "|", "/")):
        surface = "Conflict"
        conflicts.append("surface")

    def count(key: str, minimum: int) -> int | None:
        if key not in tags:
            return None
        raw = tags[key].strip()
        if re.fullmatch(r"[0-9]{1,2}", raw) and int(raw) >= minimum:
            return int(raw)
        conflicts.append(key)
        return None

    total = count("lanes", 1)
    forward = count("lanes:forward", 0)
    backward = count("lanes:backward", 0)
    centre = count("lanes:both_ways", 0)
    direction = {
        "yes": "Forward",
        "1": "Forward",
        "true": "Forward",
        "-1": "Backward",
        "no": "Both",
        "0": "Both",
        "false": "Both",
        "reversible": "Reversible",
        "alternating": "Reversible",
    }.get(tags.get("oneway", "").strip().lower(), "Unknown")
    if "oneway" in tags and direction == "Unknown":
        direction = "Conflict"
        conflicts.append("oneway")
    known_sum = sum(value for value in (forward, backward, centre) if value is not None)
    complete_split = (
        forward is not None
        and backward is not None
        and ("lanes:both_ways" not in tags or centre is not None)
    )
    if total is not None and (
        known_sum > total or complete_split and known_sum != total
    ):
        conflicts.append("lanes:sum")
    if (
        (direction == "Forward" and backward)
        or (direction == "Backward" and forward)
        or direction in ("Forward", "Backward")
        and centre
    ):
        conflicts.append("lanes:oneway")
    if tags.get("lanes:reversible", "0") != "0" or tags.get("reversible", "no") != "no":
        conflicts.append("lanes:reversible")
    return dict(
        surface=surface,
        surface_value=value or None,
        direction=direction,
        lanes_total=total,
        lanes_forward=forward,
        lanes_backward=backward,
        lanes_centre=centre,
        conflicts=conflicts,
        source_tags={key: tags[key] for key in TAG_KEYS if key in tags},
    )


def create_table(connection: sqlite3.Connection) -> None:
    connection.executescript("""
        CREATE TABLE road_attributes(
            feature_id INTEGER PRIMARY KEY REFERENCES features(id),
            source_id TEXT NOT NULL,
            geometry_direction TEXT NOT NULL CHECK(geometry_direction='osm-way'),
            surface TEXT NOT NULL, surface_value TEXT,
            direction TEXT NOT NULL,
            lanes_total INTEGER, lanes_forward INTEGER, lanes_backward INTEGER, lanes_centre INTEGER,
            conflicts TEXT NOT NULL, source_tags TEXT NOT NULL);
        CREATE INDEX road_attributes_source ON road_attributes(source_id);
    """)


def store(
    connection: sqlite3.Connection,
    feature_id: int,
    kind: str,
    source_id: str,
    tags: Mapping[str, str],
) -> None:
    if kind not in ("Road", "BridgeCandidate") or not source_id.startswith("way/"):
        return
    data = normalize(tags)
    connection.execute(
        "INSERT INTO road_attributes VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
        (
            feature_id,
            source_id,
            "osm-way",
            data["surface"],
            data["surface_value"],
            data["direction"],
            data["lanes_total"],
            data["lanes_forward"],
            data["lanes_backward"],
            data["lanes_centre"],
            json.dumps(data["conflicts"], sort_keys=True),
            json.dumps(data["source_tags"], sort_keys=True, ensure_ascii=False),
        ),
    )
