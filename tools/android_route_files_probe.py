"""Exercise shipping JSON import/export through Android's native document picker.

Run after android_smoke.py. The small input is generated for this probe only;
no personal route collection is bundled into the APK.
"""

import argparse
import json
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

from android_map_controls_probe import adb, bounds, find, tap, tree, wait_for


def capture(output: Path, name: str) -> None:
    root = tree(output)
    if root is None:
        raise ValueError(f"Missing accessibility tree at {name}")
    (output / f"{name}.xml").write_bytes(ET.tostring(root, encoding="utf-8"))
    with (output / f"{name}.png").open("wb") as screenshot:
        subprocess.run(
            ["adb", "exec-out", "screencap", "-p"],
            stdout=screenshot,
            check=True,
            timeout=30,
        )


def tap_any(output: Path, names: tuple[str, ...]) -> None:
    for _ in range(20):
        root = tree(output)
        if root is not None:
            for name in names:
                node = find(root, name)
                if node is not None:
                    left, top, right, bottom = bounds(node)
                    adb(
                        "shell",
                        "input",
                        "tap",
                        str((left + right) // 2),
                        str((top + bottom) // 2),
                    )
                    time.sleep(1)
                    return
        time.sleep(1)
    raise ValueError(f"Document-picker action unavailable: {names}")


def choose_download(output: Path, name: str, *, screenshot: str | None = None) -> None:
    root = tree(output)
    if root is None:
        raise ValueError("Document picker did not open")
    if find(root, name) is None:
        tap_any(output, ("Show roots", "Открыть панель навигации"))
        tap_any(output, ("Downloads", "Загрузки"))
    if screenshot:
        wait_for(output, name)
        capture(output, screenshot)
    tap(output, name)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(args.apk) as package:
        forbidden = [
            name
            for name in package.namelist()
            if name.endswith("saved-routes.json") or "/examples/routes/" in name
        ]
        if forbidden:
            raise ValueError(f"APK contains preinstalled route documents: {forbidden}")
    sample = args.output / "route-files-probe.json"
    # This pair is exercised against the bundled Minsk package by OverheadFallbackTests.
    entry = {
        "id": str(uuid.uuid4()),
        "name": "Минск Дрозды",
        "addedUtc": "2026-12-22T00:00:00Z",
        "points": [
            {"id": str(uuid.uuid4()), "lat": 53.946718, "lon": 27.502435},
            {"id": str(uuid.uuid4()), "lat": 53.946688, "lon": 27.502921},
        ],
        "options": {
            "cellSizeMetres": 25,
            "maxNodes": 100000,
            "reserveFraction": 0.1,
            "maxRouteLengthMetres": 1000000,
            "allowExperimentalPedestrianUnderpasses": True,
        },
        "description": "Native file picker roundtrip",
        "origin": None,
        "resultVersion": None,
        "result": None,
    }
    sample.write_text(
        json.dumps({"format": "CableRoutePlanner", "version": 1, "routes": [entry]}),
        encoding="utf-8",
    )
    adb("push", str(sample), "/sdcard/Download/route-files-probe.json")
    adb("shell", "wm", "size", "393x852")
    adb("shell", "wm", "density", "160")
    try:
        adb("shell", "am", "force-stop", args.package)
        adb("shell", "monkey", "-p", args.package, "1")
        tap(args.output, "Сохранённые")
        wait_for(
            args.output,
            "Постройте маршрут на карте и нажмите «Сохранить маршрут» на вкладке «Маршрут».",
        )
        capture(args.output, "android-empty-library")
        tap(args.output, "Импорт…")
        choose_download(args.output, sample.name, screenshot="android-import-picker")
        wait_for(args.output, "Минск Дрозды")
        wait_for(args.output, sample.name + " · 1")
        capture(args.output, "android-imported-collection")
        tap(args.output, "Построить")
        wait_for(args.output, "Сохранить маршрут")
        tap(args.output, "Экспорт…")
        wait_for(args.output, "С готовым расчётом")
        capture(args.output, "android-export")
        tap(args.output, "Сохранить файл…")
        capture(args.output, "android-export-picker")
        tap_any(args.output, ("SAVE", "Save", "СОХРАНИТЬ", "Сохранить"))
        tap_any(args.output, ("Импорт…",))
        choose_download(args.output, "Минск_Дрозды.json")
        wait_for(args.output, "Минск_Дрозды.json · 1")
        wait_for(args.output, "Открыть результат")
        capture(args.output, "android-result-roundtrip")
        tap(args.output, "Открыть результат")
        wait_for(args.output, "Сохранить маршрут")
        capture(args.output, "android-opened-result")
        (args.output / "result.json").write_text(
            json.dumps(
                {
                    "passed": True,
                    "platform": "Android emulator",
                    "fingerprint": adb(
                        "shell", "getprop", "ro.build.fingerprint"
                    ).strip(),
                },
                indent=2,
            )
            + "\n",
            encoding="utf-8",
        )
    finally:
        adb("shell", "wm", "size", "reset")
        adb("shell", "wm", "density", "reset")


if __name__ == "__main__":
    main()
