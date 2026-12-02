"""Screen-only acceptance of a specific, already signed, offline Android package."""

import csv
import io
import json
import math
import os
import re
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path

import cv2
import numpy as np

APP = "by.cablerouteplanner.demo.r46960642256a1"
PUBLIC_PARK = [
    ("53.906606", "27.567297"),
    ("53.906605", "27.567917"),
    ("53.906535", "27.568449"),
    ("53.906145", "27.568282"),
]
OUT = Path("evidence")
TEMP = Path(os.environ["RUNNER_TEMP"])
report = {
    "apk_sha256": "ad8c6ba24b9ab1ba52eaa9773754e8fbed29bfffe4b30173ee944f3aaf761bda",
    "public_place": "Yanka Kupala Park, Minsk",
    "coordinates": PUBLIC_PARK,
}


def adb(*args, binary=False, timeout=30):
    return subprocess.check_output(
        ["adb", *map(str, args)], timeout=timeout, text=not binary
    )


def shell(*args):
    return adb("shell", *args).strip()


def capture(name=None):
    data = adb("exec-out", "screencap", "-p", binary=True)
    if name:
        (OUT / (name + ".png")).write_bytes(data)
    image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
    if image is None:
        raise RuntimeError("Invalid screenshot")
    return image


def tap(x, y):
    shell("input", "tap", round(x), round(y))
    time.sleep(0.45)


def ocr(im, x=0, y=0, psm=6):
    scaled = cv2.resize(im, None, fx=2, fy=2, interpolation=cv2.INTER_CUBIC)
    data = cv2.imencode(".png", scaled)[1].tobytes()
    result = subprocess.run(
        ["tesseract", "stdin", "stdout", "-l", "rus+eng", "--psm", str(psm), "tsv"],
        input=data,
        capture_output=True,
        timeout=20,
        check=True,
    )
    words = []
    for r in csv.DictReader(io.StringIO(result.stdout.decode()), delimiter="\t"):
        if r["text"].strip():
            words.append(
                (
                    r["text"].lower(),
                    x + (int(r["left"]) + int(r["width"]) / 2) / 2,
                    y + (int(r["top"]) + int(r["height"]) / 2) / 2,
                )
            )
    return words


def ui_nodes():
    try:
        dump = shell("uiautomator", "dump", "/sdcard/window.xml")
        if "dumped" not in dump.lower():
            return []
        root = ET.fromstring(adb("exec-out", "cat", "/sdcard/window.xml", binary=True))
    except (subprocess.SubprocessError, ET.ParseError) as error:
        report.setdefault("accessibility_fallback", []).append(type(error).__name__)
        return []
    result = []
    for el in root.iter("node"):
        if el.get("package") != APP:
            continue
        bounds = re.findall(r"\d+", el.get("bounds", ""))
        if len(bounds) == 4:
            a, b, c, d = map(int, bounds)
            result.append(
                (
                    " ".join([el.get("text", ""), el.get("content-desc", "")]).lower(),
                    (a + c) / 2,
                    (b + d) / 2,
                )
            )
    return result


def locate(word, x0, y0, x1, y1):
    for text, x, y in ui_nodes():
        if word in text and x0 <= x < x1 and y0 <= y < y1:
            return x, y
    im = capture()
    words = ocr(im[y0:y1, x0:x1], x0, y0)
    for text, x, y in words:
        if word in text:
            return x, y
    raise RuntimeError(
        f"Cannot locate {word!r} in the control panel: {[s[0] for s in words]}"
    )


def camera(before, after):
    # Measure geographic features in the map only. Exclude controls and system chrome.
    h, w = before.shape[:2]
    roi = (slice(int(h * 0.24), int(h * 0.83)), slice(int(w * 0.10), int(w * 0.55)))
    detector = cv2.SIFT_create(nfeatures=1700)
    a, da = detector.detectAndCompute(before[roi], None)
    b, db = detector.detectAndCompute(after[roi], None)
    if da is None or db is None or min(len(a), len(b)) < 6:
        return {"inliers": 0}
    pairs = [
        p
        for p, q in cv2.BFMatcher().knnMatch(da, db, k=2)
        if p.distance < 0.76 * q.distance
    ]
    if len(pairs) < 6:
        return {"inliers": 0}
    src = np.float32([a[p.queryIdx].pt for p in pairs])
    dst = np.float32([b[p.trainIdx].pt for p in pairs])
    m, mask = cv2.estimateAffinePartial2D(
        src, dst, method=cv2.RANSAC, ransacReprojThreshold=3
    )
    if m is None:
        return {"inliers": 0}
    return {
        "inliers": int(mask.sum()),
        "scale": round(math.hypot(m[0, 0], m[1, 0]), 3),
        "dx": round(m[0, 2], 1),
        "dy": round(m[1, 2], 1),
    }


def recognize_points(im, left, below):
    # Bind evidence to complete latitude/longitude pairs in displayed waypoint rows,
    # excluding the two input fields. OCR accepts the application’s rounding to 6 digits.
    h, w = im.shape[:2]
    digits = [
        re.sub(r"[^0-9]", "", t)
        for t, _, _ in ocr(im[below : h - 15, left:w], left, below)
    ]
    raw = "".join(digits)
    tree = "".join(
        re.sub(r"[^0-9]", "", t) for t, x, y in ui_nodes() if x >= left and y > below
    )
    return [
        lat.replace(".", "") + lon.replace(".", "") in raw
        or lat.replace(".", "") + lon.replace(".", "") in tree
        for lat, lon in PUBLIC_PARK
    ]


def enter(pos, text):
    tap(*pos)
    shell("input", "keycombination", "113", "29")
    shell("input", "text", text)
    info = shell("dumpsys", "input_method")
    if re.search(r"(?:mInputShown|mIsInputViewShown)=true", info):
        shell("input", "keyevent", "4")
        time.sleep(0.4)


def main():
    OUT.mkdir(exist_ok=True)
    shell("wm", "size", "1200x1600")
    shell("wm", "density", "160")
    shell("settings", "put", "system", "accelerometer_rotation", "0")
    shell("settings", "put", "system", "user_rotation", "1")
    shell("settings", "put", "secure", "show_ime_with_hard_keyboard", "0")
    shell("cmd", "connectivity", "airplane-mode", "enable")
    shell("svc", "wifi", "disable")
    shell("svc", "data", "disable")
    assert shell("settings", "get", "global", "airplane_mode_on") == "1"
    report["airplane_mode"] = True
    report["device"] = {
        p: shell("getprop", p)
        for p in ["ro.kernel.qemu", "ro.build.version.release", "ro.product.cpu.abi"]
    }
    subprocess.run(
        [
            "python3",
            "tools/android_smoke.py",
            "--apk",
            str(TEMP / "accepted.apk"),
            "--package",
            APP,
            "--output",
            str(TEMP / "startup"),
            "--launches",
            "1",
            "--full-map",
            "--wait-map-ready",
        ],
        timeout=1000,
        check=True,
    )
    startup = json.loads((TEMP / "startup/report.json").read_text())
    assert startup["success"] and startup["sha256"] == report["apk_sha256"]
    assert "region=belarus" in json.dumps(startup["launches"][0]["map_ready"])
    report["startup"] = startup["launches"][0]
    time.sleep(2)
    before = capture("01-offline")
    h, w = before.shape[:2]
    report["screen"] = [w, h]
    left = w - 365
    # The toolbar buttons are adjacent grey rounded rectangles; select the left one.
    nodes = ui_nodes()
    plus = next(((x, y) for t, x, y in nodes if t.strip() == "+" and x < w / 2), None)
    if plus is None:
        im = before[: int(h * 0.25), : min(w // 2, 420)]
        channel = im.astype(np.int16)
        mask = (
            (channel.max(axis=2) - channel.min(axis=2) < 6)
            & (channel.mean(axis=2) > 174)
            & (channel.mean(axis=2) < 218)
        ).astype(np.uint8) * 255
        contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        boxes = sorted(
            (x, y, cw, ch)
            for x, y, cw, ch in map(cv2.boundingRect, contours)
            if 29 <= cw <= 64 and 28 <= ch <= 55
        )
        pair = next(
            (
                (a, b)
                for a in boxes
                for b in boxes
                if 30 < b[0] - a[0] < 75
                and abs(b[1] - a[1]) < 4
                and abs(b[3] - a[3]) < 3
            ),
            None,
        )
        if not pair:
            raise RuntimeError(f"Zoom buttons not located: {boxes}")
        x, y, cw, ch = pair[0]
        plus = (x + cw / 2, y + ch / 2)
    tap(*plus)
    time.sleep(2)
    zoomed = capture("02-button")
    zoom = camera(before, zoomed)
    report["zoom_button"] = zoom
    cx, cy = int((w - 350) * 0.50), int(h * 0.51)
    shell("input", "swipe", cx - 60, cy, cx + 60, cy + 30, 550)
    time.sleep(2)
    dragged = capture("03-pan")
    pan = camera(zoomed, dragged)
    report["one_pointer_pan"] = pan
    adb("push", str(TEMP / "gesture.jar"), "/data/local/tmp/map-ui-gesture.jar")
    try:
        pinch_log = shell(
            "uiautomator",
            "runtest",
            "map-ui-gesture.jar",
            "-c",
            "demo.Pinch#testPinch",
            "-e",
            "x",
            cx,
            "-e",
            "y",
            cy,
            "-e",
            "app",
            APP,
        )
    except subprocess.SubprocessError as error:
        pinch_log = f"Gesture driver unavailable: {error}"
    (OUT / "pinch-driver.txt").write_text(pinch_log)
    time.sleep(2)
    enlarged = capture("04-pinch")
    pinch = camera(dragged, enlarged)
    report["two_pointer_pinch"] = {
        **pinch,
        "sent": "OK (1 test)" in pinch_log,
        "confirmed": "OK (1 test)" in pinch_log
        and pinch["inliers"] >= 6
        and pinch.get("scale", 0) > 1.22,
    }
    tap(*locate("ввести", left, int(h * 0.09), w, h - 50))
    time.sleep(0.55)
    (OUT / "05-editor.png").write_bytes(adb("exec-out", "screencap", "-p", binary=True))
    lat = locate("широт", left, int(h * 0.12), w, h - 50)
    lon = locate("долгот", left, int(lat[1]) + 6, w, h - 50)
    add = locate("добавить", left, int(lon[1]) + 6, w, h - 50)
    for latitude, longitude in PUBLIC_PARK:
        enter(lat, latitude)
        enter(lon, longitude)
        tap(*add)
        time.sleep(1.2)
    points = capture("06-four-points")
    matched = recognize_points(points, left, round(add[1] + 18))
    report["displayed_coordinate_pairs"] = matched
    assert all(matched), (
        "Four public park coordinates could not all be verified in the point list"
    )
    assert zoom["inliers"] >= 6 and zoom.get("scale", 0) > 1.18, (
        f"Zoom inconclusive: {zoom}"
    )
    assert pan["inliers"] >= 8 and 0.88 < pan["scale"] < 1.12 and pan["dx"] > 40, (
        f"Pan inconclusive: {pan}"
    )
    assert APP in shell("dumpsys", "activity", "activities") and shell("pidof", APP)
    assert APP not in adb("logcat", "-b", "crash", "-d")
    report["success"] = True


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        report["error"] = str(error)
        capture("last-screen")
        raise
    finally:
        (OUT / "gui.json").write_text(json.dumps(report, indent=2) + "\n")
        print(json.dumps(report), flush=True)
