"""Compare clean full-map installations in alternating independent processes."""

import argparse
import hashlib
import json
import platform
import re
import shutil
import statistics
import subprocess
import tempfile
from pathlib import Path

BASELINE_SHA = "3054886e8fb38840b1eb116ca99a73fb6d5c8029"


def digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def stages(log: str, *, baseline: bool) -> dict:
    result = {
        name: float(value)
        for name, value in re.findall(
            r"stage=([\w-]+)(?: source=\S+)? elapsedMs=([\d.]+)", log
        )
    }
    if baseline:
        progress = re.findall(r"CRP_STARTUP_PROGRESS elapsedMs=([\d.]+) (.*)", log)
        start = next(
            float(t) for t, text in progress if text.startswith("Распаковка карты")
        )
        end = next(float(t) for t, text in progress if text == "Проверка пакета карты…")
        result["extract-write"] = end - start
    else:
        if "stream-sha256" not in result or "sha256" in result:
            raise ValueError(
                "Optimized first install must hash while extracting, without checksum read-back"
            )
    if (
        not baseline
        and "stage=sqlite-integrity source=build-verified elapsedMs=0" not in log
    ):
        raise ValueError(
            "Optimized full-map benchmark requires the exact build-verified database"
        )
    return result


def summarize(runs: list[dict]) -> dict:
    return {
        name: {
            metric: dict(
                median=statistics.median(values),
                minimum=min(values),
                maximum=max(values),
            )
            for metric in (
                "preparationMs",
                "repositoryMs",
                "totalMs",
                "peakWorkingSetBytes",
                "demMs",
                "dataTotalMs",
            )
            for values in [
                [
                    run[metric]
                    for run in runs
                    if run["version"] == name and run.get(metric) is not None
                ]
            ]
            if values
        }
        for name in ("before", "after")
    }


def benchmark(
    assets: Path, before: Path, after: Path, output: Path, repeats: int
) -> dict:
    output.mkdir(parents=True, exist_ok=False)
    metadata = json.loads((assets / "manifest.json").read_text(encoding="utf-8"))
    report = dict(
        baseline_sha=BASELINE_SHA,
        os=platform.platform(),
        cpu=platform.processor(),
        methodology="Alternating processes; unique empty installation directory per run; OS file cache not dropped. UI/rendering excluded.",
        database_sha256=metadata["database_sha256"],
        binaries={
            name: dict(
                verify_sha256=digest(dll),
                persistence_sha256=digest(
                    dll.parent / "CableRoutePlanner.Persistence.dll"
                ),
            )
            for name, dll in (("before", before), ("after", after))
        },
        runs=[],
    )
    for index in range(repeats):
        for name, dll in (("before", before), ("after", after)):
            with tempfile.TemporaryDirectory(
                prefix=f"{name}-{index}-", dir=output
            ) as scratch:
                result_file = output / f"{name}-{index}.json"
                command = [
                    "dotnet",
                    str(dll.resolve()),
                    "--benchmark-startup",
                    str(assets.resolve()),
                    scratch,
                    str(result_file.resolve()),
                ]
                completed = subprocess.run(
                    command,
                    text=True,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT,
                    check=True,
                    timeout=900,
                )
                (output / f"{name}-{index}.log").write_text(
                    completed.stdout, encoding="utf-8"
                )
                result = json.loads(result_file.read_text(encoding="utf-8"))
                if (
                    result["region"] != "belarus"
                    or result["databaseBytes"] < 2_500_000_000
                ):
                    raise ValueError(
                        "Benchmark requires the real full Belarus database"
                    )
                result.update(
                    version=name,
                    iteration=index,
                    command=command.copy(),
                    stages=stages(completed.stdout, baseline=name == "before"),
                )
                report["runs"].append(result)
                print(
                    f"{name} {index + 1}/{repeats}: {result['totalMs']:.2f} ms",
                    flush=True,
                )
                # Verify the #86 fast path in a second independent process before cleanup.
                repeat_file = output / f"{name}-{index}-repeat.json"
                command[-1] = str(repeat_file.resolve())
                repeated = subprocess.run(
                    command,
                    text=True,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT,
                    check=True,
                    timeout=900,
                )
                (output / f"{name}-{index}-repeat.log").write_text(
                    repeated.stdout, encoding="utf-8"
                )
                if (
                    "cache=hit" not in repeated.stdout
                    or "stage=sha256" in repeated.stdout
                    or "stage=sqlite-integrity" in repeated.stdout
                ):
                    raise ValueError("Repeat launch did not preserve #86 cache reuse")
                result["repeat"] = json.loads(repeat_file.read_text(encoding="utf-8"))
                (output / "results.json").write_text(
                    json.dumps(report, indent=2) + "\n", encoding="utf-8"
                )
    report["summary"] = summarize(report["runs"])
    (output / "results.json").write_text(
        json.dumps(report, indent=2) + "\n", encoding="utf-8"
    )
    print("CRP_FIRST_INSTALL_BENCHMARK " + json.dumps(report), flush=True)
    return report


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assets", type=Path)
    parser.add_argument("before", type=Path)
    parser.add_argument("after", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--repeats", type=int, default=5)
    args = parser.parse_args()
    if args.repeats < 5:
        parser.error(
            "At least five independent first installations per version are required"
        )
    if shutil.which("dotnet") is None:
        parser.error("dotnet must be available")
    benchmark(args.assets, args.before, args.after, args.output, args.repeats)


if __name__ == "__main__":
    main()
