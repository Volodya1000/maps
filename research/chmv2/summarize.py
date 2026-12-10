"""Summarize only measured real-data outputs; do not substitute synthetic inputs."""

import argparse
import csv
import json
from collections import defaultdict
from pathlib import Path

from analysis import ATTRIBUTION


def summarize(results, country_area_m2, baseline):
    with (results / "storage.csv").open() as stream:
        rows = list(csv.DictReader(stream))
    if not rows:
        raise ValueError("no measured storage rows")
    groups = defaultdict(list)
    for row in rows:
        groups[(int(row["step_m"]), row["format"])].append(row)
    apk = baseline["apk_bytes_from_smoke_log"]
    lines = [
        "# Измеренные размеры и условная оценка страны",
        "",
        "Оценка = min/max байт на м² среди целевых образцов × площадь × 1,10.",
        "10% — явный запас на индексы/упаковку; это сценарий, не доверительный интервал.",
        "Гипотетическая прибавка несжатого готового слоя к контрольному комплекту; размер APK не измерен.",
        "",
        "| Шаг, м | Формат | Образцы, байты min–max | чтение ms min–max | RSS MiB min–max | страна GiB min–max | прирост к контролю % |",
        "|---|---|---:|---:|---:|---:|---:|",
    ]
    for (step, kind), group in sorted(groups.items()):
        density = [int(r["bytes"]) / float(r["represented_area_m2"]) for r in group]
        lo, hi = (
            min(density) * country_area_m2 * 1.1,
            max(density) * country_area_m2 * 1.1,
        )
        sizes = [int(r["bytes"]) for r in group]
        times = [float(r["median_ms"]) for r in group]
        rss = [int(r["peak_rss_bytes"]) / 2**20 for r in group]
        lines.append(
            f"| {step} | {kind} | {min(sizes):,}–{max(sizes):,} | {min(times):.2f}–{max(times):.2f} | {min(rss):.1f}–{max(rss):.1f} | {lo / 2**30:.3f}–{hi / 2**30:.3f} | +{100 * lo / apk:.1f}–{100 * hi / apk:.1f}% |"
        )
    lines += ["", ATTRIBUTION, ""]
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path)
    parser.add_argument("--country-km2", type=float, default=207600)
    parser.add_argument(
        "--baseline",
        type=Path,
        default=Path(__file__).parent / "evidence/ci-baseline.json",
    )
    args = parser.parse_args()
    report = summarize(
        args.results, args.country_km2 * 1e6, json.loads(args.baseline.read_text())
    )
    (args.results / "storage-summary.ru.md").write_text(report)


if __name__ == "__main__":
    main()
