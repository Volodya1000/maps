"""Run a fixed, wholly invented two-reference example through production Verify."""

import argparse
import hashlib
import json
import re
import sqlite3
import subprocess
import tempfile
import time
import uuid
import xml.etree.ElementTree as ET
from contextlib import closing
from datetime import UTC, datetime
from pathlib import Path

from shapely.geometry import LineString, box

from tools.expert_validation.geometry import compare_routes, length_metres
from tools.expert_validation.gpx import read_gpx
from tools.routing_contracts import routing_options

FIXTURE_ID = "invented-rectangle-v1"
A, B = (-0.002, 0.0), (0.002, 0.0)
ENDPOINTS = (A, B)
OBSTACLE = (-0.00055, -0.00047, 0.00055, 0.00065)
REFERENCES = {
    "north": (A, (-0.0009, 0.00105), (0.00085, 0.00105), B),
    "south": (A, (-0.00083, -0.00082), (0.0009, -0.00082), B),
}
REFERENCE_NAMES = {"north": "Северная линия", "south": "Южная линия"}
TIMEOUT_SECONDS = 120
RANKING = (
    "mean of both directed mean deviations, then Hausdorff metres, then Verify ordinal"
)
_ASSEMBLIES = ("Domain", "Application", "Infrastructure", "Persistence", "Verify")
_SDK_VERSION = re.compile(
    rb"\x01\x00(.)((?:[0-9]+\.){2}[0-9]+(?:[-.][\w.-]+)?\+([0-9a-f]{40}))\x00\x00",
    re.DOTALL,
)


def _save(path: Path, data: dict) -> None:
    path.write_text(
        json.dumps(data, ensure_ascii=False, allow_nan=False, indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )


def _digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def create_fixture(directory: Path) -> None:
    """Create a fresh SQLite package, two invented tracks, and one two-point request."""
    package = directory / "package"
    package.mkdir(parents=True)
    database = package / "geodata.sqlite"
    west, south, east, north = OBSTACLE
    with closing(sqlite3.connect(database)) as connection:
        connection.executescript("""
            CREATE TABLE features(id INTEGER PRIMARY KEY,kind TEXT,wkb BLOB,
                                  name TEXT,approval_id TEXT,source_id TEXT);
            CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
        """)
        connection.execute(
            "INSERT INTO features VALUES(1,'Building',?,'Rectangle',NULL,'synthetic/building/1')",
            (box(*OBSTACLE).wkb,),
        )
        connection.execute(
            "INSERT INTO feature_index VALUES(1,?,?,?,?)", (west, east, south, north)
        )
        connection.commit()
    _save(
        package / "manifest.json",
        {
            "schema_version": 1,
            "region_id": FIXTURE_ID,
            "coordinate_system": "EPSG:4326",
            "bounds": [-0.02, -0.02, 0.02, 0.02],
            "database_sha256": _digest(database),
            "attribution": "Invented geometry",
            "status": "Synthetic test fixture",
            "sources": [],
            "feature_counts": {"Building": 1},
        },
    )
    root = ET.Element(
        "gpx",
        {
            "version": "1.1",
            "creator": "maps synthetic demonstration",
            "xmlns": "http://www.topografix.com/GPX/1/1",
        },
    )
    for key, points in REFERENCES.items():
        track = ET.SubElement(root, "trk")
        ET.SubElement(track, "name").text = REFERENCE_NAMES[key]
        segment = ET.SubElement(track, "trkseg")
        for lon, lat in points:
            ET.SubElement(segment, "trkpt", {"lon": str(lon), "lat": str(lat)})
    ET.indent(root)
    ET.ElementTree(root).write(
        directory / "references.gpx", encoding="utf-8", xml_declaration=True
    )
    _save(
        directory / "scenario.json",
        {
            "points": [{"Longitude": lon, "Latitude": lat} for lon, lat in ENDPOINTS],
            "routingOptions": routing_options("current"),
        },
    )


def _provenance(verify: Path, directory: Path) -> dict:
    if verify.name != "CableRoutePlanner.Verify.dll":
        raise ValueError("Expected the production Verify DLL.")
    assemblies = {}
    revisions = set()
    for name in _ASSEMBLIES:
        path = verify.with_name(f"CableRoutePlanner.{name}.dll")
        binary = path.read_bytes()
        # SDK informational version blob includes a serialized semver+Git SHA.
        markers = {
            m[3].decode("ascii")
            for m in _SDK_VERSION.finditer(binary)
            if m[1][0] == len(m[2])
        }
        if len(markers) != 1:
            raise ValueError(f"{path.name} lacks an unambiguous SDK revision.")
        revisions.update(markers)
        assemblies[path.name] = hashlib.sha256(binary).hexdigest()
    if len(revisions) != 1:
        raise ValueError("The production assemblies identify different revisions.")
    checkout = Path(__file__).resolve().parents[2]
    checkout_sha = subprocess.check_output(
        ["git", "-C", str(checkout), "rev-parse", "HEAD"],
        text=True,
        stderr=subprocess.DEVNULL,
    ).strip()
    return {
        "binaryCommit": revisions.pop(),
        "checkoutSha": checkout_sha,
        "assemblies": assemblies,
        "verifyDllSha256": assemblies[verify.name],
        "databaseSha256": _digest(directory / "package" / "geodata.sqlite"),
        "manifestSha256": _digest(directory / "package" / "manifest.json"),
        "scenarioSha256": _digest(directory / "scenario.json"),
        "referencesSha256": _digest(directory / "references.gpx"),
        "benchmarkSha256": _digest(Path(__file__)),
    }


def _production_search(verify: Path, directory: Path) -> dict:
    result = directory / "result.json"
    started = time.monotonic()
    try:
        process = subprocess.run(
            [
                "dotnet",
                str(verify),
                "--crossing",
                str(directory / "package"),
                str(directory / "scenario.json"),
                str(result),
            ],
            cwd=directory,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=TIMEOUT_SECONDS,
            check=False,
        )
        elapsed = round(1000 * (time.monotonic() - started))
        if process.returncode != 0:
            status, error = (
                "error",
                {"reason": "process_failure", "returnCode": process.returncode},
            )
        else:
            try:
                raw = json.loads(result.read_text(encoding="utf-8"))
                status, alternatives = raw["status"], raw["alternatives"]
                if status in ("success", "conceptual_only"):
                    if not alternatives or raw["error"] is not None:
                        raise ValueError("Empty or contradictory success")
                elif (
                    status
                    not in ("invalid_input", "no_route", "resource_limit", "error")
                    or alternatives
                    or not isinstance(raw["error"], dict)
                ):
                    raise ValueError("Unexpected Verify result")
                if not isinstance(alternatives, list):
                    raise ValueError("Invalid alternatives")
                for ordinal, route in enumerate(alternatives, 1):
                    route["ordinal"] = ordinal
                    route["points"] = [
                        (p["Longitude"], p["Latitude"]) for p in route.pop("geometry")
                    ]
                    if len(route["points"]) < 2:
                        raise ValueError("Missing Verify geometry")
                    route["endpointMatch"] = (
                        route["points"][0],
                        route["points"][-1],
                    ) == ENDPOINTS
                    route["intersectsObstacle"] = bool(
                        LineString(route["points"]).intersects(box(*OBSTACLE))
                    )
                return raw | {"id": "A-to-B", "wallMilliseconds": elapsed}
            except (OSError, KeyError, TypeError, ValueError, AttributeError):
                status, error = "error", {"reason": "invalid_verify_result"}
    except subprocess.TimeoutExpired:
        elapsed = round(1000 * (time.monotonic() - started))
        status, error = "timeout", {"reason": "process_timeout"}
    result.unlink(missing_ok=True)
    return {
        "id": "A-to-B",
        "status": status,
        "error": error,
        "alternatives": [],
        "wallMilliseconds": elapsed,
        "elapsedMilliseconds": None,
        "peakWorkingSetBytes": None,
    }


def _rank(comparison: dict) -> tuple[float, float, int]:
    metrics = comparison["metrics"]
    return (
        (
            metrics["expert_to_automatic"]["mean_m"]
            + metrics["automatic_to_expert"]["mean_m"]
        )
        / 2,
        metrics["hausdorff_m"],
        comparison["ordinal"],
    )


def run(verify_dll: Path, output: Path) -> Path:
    """Publish one self-contained run. The only search input is the fixed invented A/B pair."""
    verify = verify_dll.resolve(strict=True)
    output = output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    run_id = f"synthetic-{uuid.uuid4().hex}"
    destination = output / run_id
    with tempfile.TemporaryDirectory(dir=output, prefix=".pending-") as staging:
        directory = Path(staging)
        create_fixture(directory)
        provenance = _provenance(verify, directory)
        search = _production_search(verify, directory)
        references = []
        parts = read_gpx(directory / "references.gpx")
        for key, part in zip(REFERENCES, parts, strict=True):
            if part.kind != "trkseg" or part.name != REFERENCE_NAMES[key]:
                raise ValueError("Unexpected fixed GPX inventory.")
            points = part.points
            comparisons = [
                {
                    "ordinal": route["ordinal"],
                    "metrics": compare_routes(points, route["points"]),
                }
                for route in search["alternatives"]
            ]
            references.append(
                {
                    "id": key,
                    "name": REFERENCE_NAMES[key],
                    "points": points,
                    "sourceElementId": part.id,
                    "lengthMetres": length_metres(points),
                    "comparisons": comparisons,
                    "bestAlternativeOrdinal": min(comparisons, key=_rank)["ordinal"]
                    if comparisons
                    else None,
                }
            )
        for index, route in enumerate(search["alternatives"]):
            closest = min(
                references,
                key=lambda ref: (_rank(ref["comparisons"][index]), ref["id"]),
            )
            route["closestReferenceId"] = closest["id"]
        _save(
            directory / "report.json",
            {
                "schema": "maps.synthetic-expert-validation.v1",
                "fixtureId": FIXTURE_ID,
                "runId": run_id,
                "finishedUtc": datetime.now(UTC).isoformat(),
                "provenance": provenance,
                "endpoints": ENDPOINTS,
                "routingOptions": routing_options("current"),
                "timeoutSeconds": TIMEOUT_SECONDS,
                "ranking": RANKING,
                "search": search,
                "references": references,
            },
        )
        directory.rename(destination)
    return destination


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--verify-dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    directory = run(args.verify_dll, args.output)
    search = json.loads((directory / "report.json").read_text(encoding="utf-8"))[
        "search"
    ]
    print(f"{directory.name} {search['status']}")
    return (
        0
        if search["status"] in ("success", "conceptual_only")
        and all(
            route["endpointMatch"] and not route["intersectsObstacle"]
            for route in search["alternatives"]
        )
        else 1
    )


if __name__ == "__main__":
    raise SystemExit(main())
