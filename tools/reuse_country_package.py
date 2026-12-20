"""Reuse successful forest preparation only when inputs and its recipe still match."""

import argparse
import json
import os
import subprocess
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = ".github/workflows/offline-packages.yml"
PREPARE = "Add measured forest density from every Belarus CHMv2 source tile"
INPUTS = (
    "tools/GeodataPreparation",
    "research/chmv2",
    ".github/actions/country-data",
    ".github/actions/country-elevation",
    "samples/real-geodata-fixtures/minsk/licenses",
)


def recipe(workflow):
    job = workflow["jobs"]["geodata"]
    steps = []
    for step in job["steps"]:
        if (
            step.get("uses", "").startswith(
                ("actions/checkout@", "actions/upload-artifact@")
            )
            or step.get("name") == "Make room for national canopy preparation"
            or step.get("id") in ("reuse-uv", "reuse-country-data")
        ):
            continue
        steps.append({k: v for k, v in step.items() if k != "if"})
    return {
        "steps": steps,
        "runs-on": job["runs-on"],
        "env": (workflow.get("env"), job.get("env")),
        "defaults": (workflow.get("defaults"), job.get("defaults")),
        "container": job.get("container"),
    }


def validate_source(run, jobs, root=ROOT):
    if run["path"] != WORKFLOW or run["event"] != "workflow_dispatch":
        raise ValueError("Source must be a manual full Belarus workflow run")
    prepared = next((j for j in jobs["jobs"] if j["name"] == "geodata"), None)
    if (
        not prepared
        or prepared["conclusion"] != "success"
        or not any(
            s["name"] == PREPARE and s["conclusion"] == "success"
            for s in prepared.get("steps", [])
        )
    ):
        raise ValueError(
            "Source did not successfully prepare the national forest layer"
        )
    sha = run["head_sha"]
    ancestor = subprocess.run(
        ["git", "merge-base", "--is-ancestor", sha, "HEAD"], cwd=root
    )
    if ancestor.returncode:
        raise ValueError("Country source commit must be an ancestor of this build")
    changed = subprocess.run(
        ["git", "diff", "--quiet", sha, "HEAD", "--", *INPUTS], cwd=root
    )
    if changed.returncode:
        raise ValueError("Country preparation inputs changed; prepare the data again")
    old = subprocess.check_output(
        ["git", "show", f"{sha}:{WORKFLOW}"], cwd=root, text=True, encoding="utf-8"
    )
    current = (root / WORKFLOW).read_text(encoding="utf-8")
    if recipe(yaml.safe_load(old)) != recipe(yaml.safe_load(current)):
        raise ValueError("Country preparation recipe changed; prepare the data again")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run_id", type=int)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    if args.run_id <= 0:
        parser.error("run_id must be positive")
    repo = os.environ["GITHUB_REPOSITORY"]

    def api(path):
        return json.loads(
            subprocess.check_output(["gh", "api", f"repos/{repo}/{path}"])
        )

    run = api(f"actions/runs/{args.run_id}")
    validate_source(run, api(f"actions/runs/{args.run_id}/jobs?per_page=100"))
    subprocess.run(
        [
            "gh",
            "run",
            "download",
            str(args.run_id),
            "--repo",
            repo,
            "--name",
            "belarus-offline-data",
            "--dir",
            str(args.destination),
        ],
        check=True,
    )
    manifest = json.loads(
        (args.destination / "manifest.json").read_text(encoding="utf-8")
    )
    if (
        manifest.get("region_id") != "belarus"
        or manifest.get("canopy_grid_version") != 3
    ):
        raise ValueError("Retained artifact does not contain the national forest layer")
    print(
        f"Reused verified national preparation from run {args.run_id}, source {run['head_sha']}"
    )


if __name__ == "__main__":
    main()
