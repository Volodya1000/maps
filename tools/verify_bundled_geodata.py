"""Bind a full SQLite integrity check to the exact database embedded by a build."""

import argparse
import gzip
import hashlib
import json
import sqlite3
import tempfile
from contextlib import closing
from pathlib import Path


def check_database(database: Path, expected: str) -> dict:
    with database.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    if actual.lower() != expected.lower():
        raise ValueError(f"Database SHA-256 {actual} differs from manifest {expected}")
    with closing(
        sqlite3.connect(database.resolve().as_uri() + "?mode=ro", uri=True)
    ) as connection:
        if connection.execute("PRAGMA integrity_check").fetchall() != [("ok",)]:
            raise ValueError("Database failed full SQLite integrity_check")
    return dict(
        database_sha256=actual,
        database_bytes=database.stat().st_size,
        sqlite_version=sqlite3.sqlite_version,
        integrity_check="ok",
    )


def verify_package(source: Path) -> dict:
    metadata = json.loads((source / "manifest.json").read_text(encoding="utf-8"))
    chunks = sorted(
        path
        for path in source.iterdir()
        if path.name.startswith("geodata.")
        and path.name.endswith(".gz")
        and path.name != "geodata.sqlite.gz"
    )
    files = chunks or [
        source
        / (
            "geodata.sqlite.gz"
            if (source / "geodata.sqlite.gz").exists()
            else "geodata.sqlite"
        )
    ]
    with tempfile.TemporaryDirectory(prefix="bundled-integrity-") as scratch:
        database = Path(scratch) / "geodata.sqlite"
        with database.open("wb") as output:
            for path in files:
                opener = gzip.open if path.suffix == ".gz" else Path.open
                with opener(path, "rb") as stream:
                    while block := stream.read(1024 * 1024):
                        output.write(block)
        return check_database(database, metadata["database_sha256"])


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    # Publish only after both checks succeed. The caller must stop on failure.
    report = verify_package(args.source)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report))


if __name__ == "__main__":
    main()
