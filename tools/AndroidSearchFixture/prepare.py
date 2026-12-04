"""Generate only synthetic data using the pinned production importer, never network."""

import argparse
import hashlib
import json
import sqlite3
import subprocess
from pathlib import Path

APP_SHA = "a6072d6e9e7e43b3c2d53463195e53643eb3ec49"
APP_ID = "by.cablerouteplanner.fixture.search79"
QUERY = "Fixtureville Birch Street 8A"
SOURCE_ID = "way/20"


def prepare(app: Path, output: Path) -> dict:
    actual = subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=app, text=True
    ).strip()
    if actual != APP_SHA:
        raise ValueError(f"App source must be {APP_SHA}, got {actual}")
    # A separate clean checkout pins both production importer and application.
    subprocess.run(["git", "diff", "--exit-code", APP_SHA], cwd=app, check=True)
    if subprocess.check_output(
        ["git", "status", "--porcelain", "--untracked-files=all"], cwd=app, text=True
    ):
        raise ValueError(
            "Pinned app checkout must have no tracked or untracked source edits"
        )
    source = Path(__file__).with_name("fixture.osm").resolve()
    output.mkdir(parents=True, exist_ok=True)
    if list(output.iterdir()):
        raise ValueError("Fixture output must be empty; never mix with another package")
    subprocess.run(
        [
            "uv",
            "run",
            "--locked",
            "--project",
            str(app / "tools/GeodataPreparation"),
            "python",
            str(app / "tools/GeodataPreparation/prepare.py"),
            "--osm",
            str(source),
            "--expected-sha256",
            hashlib.sha256(source.read_bytes()).hexdigest(),
            "--bounds",
            "1",
            "1",
            "1.02",
            "1.02",
            "--output",
            str(output),
        ],
        check=True,
    )
    database = output / "geodata.sqlite"
    with sqlite3.connect(database) as connection:
        if connection.execute("PRAGMA integrity_check").fetchone() != ("ok",):
            raise ValueError("Fixture SQLite integrity failure")
        metadata = dict(connection.execute("SELECT key,value FROM search_metadata"))
        indexes = [
            row[1] for row in connection.execute("PRAGMA index_list(search_tokens)")
        ]
        row = connection.execute(
            "SELECT kind,house_number,minx,miny,maxx,maxy FROM search_places WHERE source_id=?",
            (SOURCE_ID,),
        ).fetchone()
        if (
            row is None
            or row[:2] != ("House", "8A")
            or "search_tokens_by_place" not in indexes
        ):
            raise ValueError("Missing actual mapped house/index")
    contract = {
        "appSourceSha": APP_SHA,
        "appId": APP_ID,
        "query": QUERY,
        "sourceId": SOURCE_ID,
        "databaseSha256": hashlib.sha256(database.read_bytes()).hexdigest(),
        "databaseBytes": database.stat().st_size,
        "searchMetadata": metadata,
        "searchIndexes": indexes,
        "resultBounds": list(row[2:]),
        "waypoints": [[1.004, 1.003], [1.004, 1.007]],
        "synthetic": True,
    }
    (output / "fixture-test.json").write_text(
        json.dumps(contract, indent=2) + "\n", encoding="utf-8"
    )
    return contract


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(prepare(args.app.resolve(), args.output.resolve()), indent=2))


if __name__ == "__main__":
    main()
