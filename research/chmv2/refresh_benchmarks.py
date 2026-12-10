"""Repeat sequential fresh-executable read measurements on already built local files."""

import argparse
import csv
import json
import subprocess
import sys
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path)
    args = parser.parse_args()
    path = args.results / "storage.csv"
    with path.open() as stream:
        rows = list(csv.DictReader(stream))
    for i, row in enumerate(rows):
        artifact = args.results / f"{row['sample']}_{row['step_m']}m" / row["format"]
        bench = json.loads(
            subprocess.check_output(
                [
                    sys.executable,
                    str(Path(__file__).with_name("benchmark.py")),
                    str(artifact),
                ]
            )
        )
        row.update(bench)
        if i % 55 == 0:
            print(row["sample"], flush=True)
    temporary = path.with_suffix(".csv.part")
    with temporary.open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)
    temporary.replace(path)
    env_path = args.results / "environment.json"
    env = json.loads(env_path.read_text())
    env["measurement"] = (
        "Sequential fresh executable: Linux /proc/self/status VmHWM after 8 full reads, includes interpreter/imports; first read and median of 7 warm repeats; OS cache uncontrolled; no phone/Win7. ru_maxrss rejected because it retains parent high-water mark across exec."
    )
    env_path.write_text(json.dumps(env, indent=2) + "\n")


if __name__ == "__main__":
    main()
