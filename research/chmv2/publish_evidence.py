"""Publish aggregate JSON/CSV and PNG only, excluding exact sample footprints."""

import argparse
import csv
import json
import shutil
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from analysis import ATTRIBUTION, Config, load_local
from storage import read_packed


def publish(prepared, results, evidence):
    evidence.mkdir(parents=True, exist_ok=True)
    provenance = json.loads((prepared / "provenance.json").read_text())
    public_index = {
        k: provenance[k]
        for k in (
            "index_bytes",
            "index_sha256",
            "index_crs",
            "index_features",
            "belarus_intersecting_tiles",
            "boundary_source",
            "boundary_sha256",
            "boundary_area_km2",
            "index_covered_fraction",
        )
    }
    public_index["attribution"] = ATTRIBUTION
    (evidence / "index-summary.json").write_text(
        json.dumps(public_index, indent=2) + "\n"
    )
    shutil.copyfile(prepared / "audit.json", evidence / "object-audit.json")
    shutil.copyfile(
        prepared.parent / "source-inspection.json", evidence / "source-inspection.json"
    )
    for name in (
        "statistics.json",
        "fidelity.json",
        "environment.json",
        "storage.csv",
        "storage-summary.ru.md",
    ):
        shutil.copyfile(results / name, evidence / name)
    stats = json.loads((results / "statistics.json").read_text())
    dates = {
        s["name"]: s
        for s in json.loads((evidence / "source-inspection.json").read_text())[
            "samples"
        ]
    }
    lines = [
        "# Реальные образцы: агрегаты",
        "",
        "Все доли — относительно объявленной валидности. Порог высоты 2 м. Целевой отбор по CHMv2.",
        "",
        "| Образец | Площадь км² | Дата acq_date | Кроны % | Валидный ноль % | Высота mean / p50 / p90, м | ≥1 / ≥3 / ≥5 м, % |",
        "|---|---:|---|---:|---:|---:|---:|",
    ]
    for s in stats:
        d = dates[s["name"]]
        h = s["height_m"]
        sensitivity = s["height_threshold_sensitivity"]
        lines.append(
            f"| {s['name']} | {d['native_area_m2'] / 1e6:.3f} | {', '.join(d['acquisition']['dates']) or 'неизвестно'} | {100 * sensitivity['2']:.2f} | {100 * s['valid_zero_fraction']:.2f} | {h['mean']:.2f} / {h['p50']:.0f} / {h['p90']:.0f} | "
            + " / ".join(f"{100 * sensitivity[t]:.2f}" for t in ("1", "3", "5"))
            + " |"
        )
    lines += [
        "",
        "## Физические окна на исходной сетке",
        "",
        "| Образец | Окно м | Размер в исходных пикселях y×x | Кроны mean / p10 / p90, % | SD высоты mean, м | Смешанность mean | Классы rare / medium / dense / unknown, % |",
        "|---|---:|---|---:|---:|---:|---:|",
    ]
    for s in stats:
        for window, w in s["windows"].items():
            c = w["coverage"]
            lines.append(
                f"| {s['name']} | {window} | {'×'.join(map(str, w['native_window_pixels_yx']))} | {100 * c['mean']:.2f} / {100 * c['p10']:.2f} / {100 * c['p90']:.2f} | {w['within_window_height_std_m']['mean']:.2f} | {w['mixedness_4f1mf']['mean']:.3f} | "
                + " / ".join(f"{100 * f:.2f}" for f in w["class_fractions"])
                + " |"
            )
    lines += [
        "",
        "## Двумерные промежутки ниже 2 м",
        "",
        "Компоненты с 8-связностью; касающиеся края или NoData исключены из распределений.",
        "",
        "| Образец | Замкнутые / цензурированные | Площадь p50 / p90, м² | Эквивалентный диаметр p50 / p90, м | Удвоенное max расстояние до крон p50 / p90, м |",
        "|---|---:|---:|---:|---:|",
    ]
    for s in stats:
        g = s["gaps"]
        values = []
        for key in ("area_m2", "equivalent_diameter_m", "twice_max_center_distance_m"):
            values.append(
                " / ".join(
                    f"{g[key][q]:.2f}" if g[key][q] is not None else "—"
                    for q in ("p50", "p90")
                )
            )
        lines.append(
            f"| {s['name']} | {g['enclosed_components']} / {g['censored_components']} | "
            + " | ".join(values)
            + " |"
        )
    lines += [
        "",
        "## Потеря исходной детализации: диапазоны по 12 образцам",
        "",
        "| Шаг м | IoU крон | F1 границ ±1 исходный пиксель | Recall компонентов ≤25 м² | Согласие классов |",
        "|---|---:|---:|---:|---:|",
    ]
    quality = json.loads((results / "fidelity.json").read_text())
    for step in (1, 2, 5, 10, 20):
        group = [r for r in quality if r["step_m"] == step]
        values = []
        for key in (
            "canopy_iou",
            "edge_f1_native_pixel_tolerance",
            "small_component_any_pixel_recall",
            "class_agreement_native",
        ):
            v = [r[key] for r in group if r[key] is not None]
            values.append(f"{min(v):.3f}–{max(v):.3f}")
        lines.append(f"| {step} | " + " | ".join(values) + " |")
    lines += ["", ATTRIBUTION, ""]
    (evidence / "measurement-tables.ru.md").write_text("\n".join(lines))
    for sample in provenance["samples"]:
        name = sample["name"]
        shutil.copyfile(results / (name + ".png"), evidence / (name + ".png"))
    # Same four representations for each sample, axes and coordinates removed.
    for kind in ("open", "sparse", "medium", "dense"):
        name = "central_" + kind
        h, v, _, _, _ = load_local(prepared / (name + ".tif"))
        fig, axes = plt.subplots(1, 4, figsize=(12, 3.5))
        arrays = [np.where(v, h >= Config().height_m, np.nan)]
        arrays += [
            read_packed(results / f"{name}_{s}m" / "binary_with_validity_raw.bin")
            for s in (1, 5, 20)
        ]
        for ax, a, title in zip(
            axes,
            arrays,
            ("Native ≥2 m", "Output 1 m", "Output 5 m", "Output 20 m"),
            strict=True,
        ):
            a = np.asarray(a, dtype=float)
            a[a >= 2] = np.nan
            ax.imshow(a, vmin=0, vmax=1, cmap="Greens", interpolation="nearest")
            ax.set_title(title)
            ax.axis("off")
        fig.suptitle(name.replace("_", " "))
        fig.text(
            0.5,
            0.01,
            "Meta & WRI 2026 CHMv2 · CC BY 4.0 · CHM imagery © 2016 Vantor · derived, no georeference",
            ha="center",
            fontsize=7,
        )
        fig.tight_layout(rect=(0, 0.05, 1, 0.95))
        fig.savefig(
            evidence / f"{name}_steps.png",
            dpi=160,
            metadata={"Description": ATTRIBUTION},
        )
        plt.close(fig)
    with (results / "storage.csv").open() as stream:
        rows = list(csv.DictReader(stream))
    manifest = {
        "attribution": ATTRIBUTION,
        "samples": len(stats),
        "storage_roundtrips": len(rows),
        "catalog_bytes": (results / "catalog.sqlite").stat().st_size,
        "published": "Aggregates and de-georeferenced PNG only. No raster, exact offsets, footprints, geographic catalog or vectors.",
    }
    (evidence / "measurement-manifest.json").write_text(
        json.dumps(manifest, indent=2) + "\n"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prepared", type=Path)
    parser.add_argument("results", type=Path)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    publish(args.prepared, args.results, args.evidence)


if __name__ == "__main__":
    main()
