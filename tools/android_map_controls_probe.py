"""Capture the four map-button states in the shipping APK on an isolated emulator.

Uses Android accessibility nodes and real taps, not a desktop window or a layout
mock. Fails if the requested controls cannot be found. Run after android_smoke.py.
"""

import argparse
import hashlib
import json
import re
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path

MODE = "Добавлять точки касанием карты"
GPS = "Показать моё местоположение"
NORTH = "Вернуть карту к северу"
LOCATION_SETTING = "Показывать моё местоположение"


def adb(*arguments: str) -> str:
    return subprocess.check_output(["adb", *arguments], text=True, timeout=30)


def tree(output: Path) -> ET.Element | None:
    # A density change or cold Activity launch can temporarily have no root.
    # Remove the old dump so retries can never mistake stale geometry for ready UI.
    adb("shell", "rm", "-f", "/sdcard/map-controls.xml")
    adb("shell", "uiautomator", "dump", "/sdcard/map-controls.xml")
    result = subprocess.run(
        ["adb", "shell", "cat", "/sdcard/map-controls.xml"],
        capture_output=True,
        text=True,
        timeout=30,
        check=False,
    )
    if result.returncode != 0:
        (output / "accessibility-not-ready.txt").write_text(
            result.stderr, encoding="utf-8"
        )
        return None
    document = result.stdout
    (output / "last-accessibility.xml").write_text(document, encoding="utf-8")
    return ET.fromstring(document)


def find(root: ET.Element, name: str) -> ET.Element | None:
    return next(
        (
            node
            for node in root.iter("node")
            if name in (node.get("text"), node.get("content-desc"))
        ),
        None,
    )


def wait_for(output: Path, name: str) -> ET.Element:
    for _ in range(20):
        root = tree(output)
        if root is not None:
            node = find(root, name)
            if node is not None:
                return node
        time.sleep(1)
    raise ValueError(f"Android accessibility control unavailable: {name}")


def bounds(node: ET.Element) -> tuple[int, int, int, int]:
    values = [int(value) for value in re.findall(r"\d+", node.attrib["bounds"])]
    if len(values) != 4:
        raise ValueError(f"Invalid Android node bounds: {node.attrib}")
    return values[0], values[1], values[2], values[3]


def tap(output: Path, name: str) -> None:
    left, top, right, bottom = bounds(wait_for(output, name))
    adb("shell", "input", "tap", str((left + right) // 2), str((top + bottom) // 2))
    time.sleep(1)


def enable_location(output: Path) -> None:
    node = wait_for(output, LOCATION_SETTING)
    if node.get("checked") != "true":
        left, _, _, bottom = bounds(node)
        # Fluent 11.3 places the 40x20 track below the header with 6 dp padding.
        # The overall control centre can be transparent header space.
        adb("shell", "input", "tap", str(left + 20), str(bottom - 16))
    for _ in range(20):
        root = tree(output)
        if root is not None:
            (output / "gps-setting.xml").write_bytes(
                ET.tostring(root, encoding="utf-8")
            )
            setting = find(root, LOCATION_SETTING)
            if setting is not None and setting.get("checked") == "true":
                return
        time.sleep(1)
    raise ValueError(
        "GPS setting did not become checked after tapping the switch track"
    )


def capture(output: Path, name: str, gps_visible: bool, points_active: bool) -> None:
    root = tree(output)
    if root is None:
        raise ValueError("Android accessibility tree disappeared during capture")
    compass = find(root, NORTH)
    mode = find(root, MODE)
    gps = find(root, GPS)
    if compass is None or mode is None or (gps is not None) != gps_visible:
        raise ValueError(f"Incorrect button visibility for {name}")
    if mode.get("checked") != str(points_active).lower():
        raise ValueError(f"Incorrect point mode for {name}: {mode.attrib}")
    compass_bounds = bounds(compass)
    mode_bounds = bounds(mode)
    preceding = bounds(gps) if gps is not None else compass_bounds
    if mode_bounds[0] != compass_bounds[0] or mode_bounds[1] != preceding[3] + 8:
        raise ValueError(
            f"Column did not reflow: {compass_bounds}, {preceding}, {mode_bounds}"
        )
    (output / f"{name}.xml").write_bytes(ET.tostring(root, encoding="utf-8"))
    with (output / f"{name}.png").open("wb") as screenshot:
        subprocess.run(
            ["adb", "exec-out", "screencap", "-p"],
            stdout=screenshot,
            check=True,
            timeout=30,
        )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    try:
        adb("shell", "wm", "size", "393x852")
        adb("shell", "wm", "density", "160")
        for permission in ("ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION"):
            adb(
                "shell", "pm", "grant", args.package, "android.permission." + permission
            )
        adb("shell", "cmd", "location", "set-location-enabled", "true")
        adb("shell", "am", "force-stop", args.package)
        adb("shell", "input", "keyevent", "82")
        adb(
            "shell",
            "monkey",
            "-p",
            args.package,
            "-c",
            "android.intent.category.LAUNCHER",
            "1",
        )
        wait_for(args.output, MODE)
        capture(args.output, "gps-hidden-points-active", False, True)
        tap(args.output, MODE)
        capture(args.output, "gps-hidden-points-inactive", False, False)
        tap(args.output, "Настройки")
        enable_location(args.output)
        tap(args.output, "Карта")
        for _ in range(20):
            adb("emu", "geo", "fix", "27.505", "53.945", "213", "8")
            time.sleep(1)
            root = tree(args.output)
            if root is not None and find(root, GPS) is not None:
                break
        wait_for(args.output, GPS)
        capture(args.output, "gps-visible-points-inactive", True, False)
        tap(args.output, MODE)
        capture(args.output, "gps-visible-points-active", True, True)
        adb("shell", "cmd", "location", "set-location-enabled", "false")
        time.sleep(2)
        capture(args.output, "gps-disabled-reflow", False, True)
        metadata = {
            "platform": "Android emulator",
            "fingerprint": adb("shell", "getprop", "ro.build.fingerprint").strip(),
            "revision": args.revision,
            "apk_sha256": hashlib.sha256(args.apk.read_bytes()).hexdigest(),
            "size": "393x852",
            "density_dpi": 160,
            "screenshots": sorted(path.name for path in args.output.glob("*.png")),
        }
        (args.output / "capture.json").write_text(
            json.dumps(metadata, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
        )
    finally:
        adb("shell", "wm", "size", "reset")
        adb("shell", "wm", "density", "reset")


if __name__ == "__main__":
    main()
