"""Capture a real two-finger circle in the shipping Android Activity.

Frames are diagnostic evidence, not an automated pixel-equivalence claim.
The headless camera regression test checks synchronous whole-map invalidation.
Use only an isolated emulator: display size/density are changed for reproducibility.
"""

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path


def run(*command, **kwargs):
    print("+ " + " ".join(map(str, command)), flush=True)
    return subprocess.run(list(map(str, command)), check=True, timeout=180, **kwargs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--base-apk-directory", type=Path)
    parser.add_argument("--original-apk-directory", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    sdk = Path(os.environ["ANDROID_HOME"])
    tools = sdk / "build-tools/34.0.0"
    java = Path(os.environ["JAVA_HOME"]) / "bin"
    android = sdk / "platforms/android-34/android.jar"
    fixture = Path("tools/AndroidRotationProbe")
    build = Path("artifacts/rotation-probe-build")
    build.mkdir(exist_ok=True)
    run(
        java / "javac",
        "-classpath",
        android,
        "-d",
        build,
        fixture / "RotationProbe.java",
    )
    run(tools / "d8", "--lib", android, "--output", build, *build.rglob("*.class"))
    apk = build / "probe.apk"
    run(
        tools / "aapt",
        "package",
        "-f",
        "-M",
        fixture / "AndroidManifest.xml",
        "-I",
        android,
        "-F",
        apk,
    )
    run("zip", "-q", apk.resolve(), "classes.dex", cwd=build)
    key = build / "probe.keystore"
    run(
        java / "keytool",
        "-genkeypair",
        "-noprompt",
        "-keystore",
        key,
        "-alias",
        "probe",
        "-storepass",
        "android",
        "-keypass",
        "android",
        "-keyalg",
        "RSA",
        "-keysize",
        "2048",
        "-validity",
        "365",
        "-dname",
        "CN=Rotation Test",
    )
    run(tools / "apksigner", "sign", "--ks", key, "--ks-pass", "pass:android", apk)
    run("adb", "install", "--no-incremental", "-r", "-g", apk)
    run("adb", "shell", "wm", "size", "480x800")
    run("adb", "shell", "wm", "density", "160")
    run("adb", "shell", "settings", "put", "system", "screen_off_timeout", "600000")
    variants = []
    if args.original_apk_directory:
        candidates = list(args.original_apk_directory.glob("*-Signed.apk"))
        if len(candidates) != 1:
            raise ValueError("Expected one original Signed APK")
        variants.append(
            ("original", "by.cablerouteplanner.rotationoriginal", candidates[0])
        )
    if args.base_apk_directory:
        candidates = list(args.base_apk_directory.glob("*-Signed.apk"))
        if len(candidates) != 1:
            raise ValueError("Expected one base Signed APK")
        variants.append(("main", "by.cablerouteplanner.rotationbase", candidates[0]))
    variants.append(("fixed", args.package, args.apk))
    for name, package, candidate in variants:
        destination = args.output / name
        run(
            sys.executable,
            "tools/android_smoke.py",
            "--apk",
            candidate,
            "--package",
            package,
            "--output",
            destination,
            "--launches",
            "1",
            "--settle-seconds",
            "90",
            "--wait-map-ready",
        )
        # Clear notifications/launcher focus and restore the tested Activity.
        run("adb", "shell", "input", "keyevent", "82")
        run(
            "adb",
            "shell",
            "monkey",
            "-p",
            package,
            "-c",
            "android.intent.category.LAUNCHER",
            "1",
            stdout=subprocess.DEVNULL,
        )
        time.sleep(3)
        remote = "/sdcard/rotation-probe-" + name
        result = run(
            "adb",
            "shell",
            "am",
            "instrument",
            "-w",
            "-e",
            "out",
            remote,
            "by.maps.rotationprobe/by.maps.rotationprobe.RotationProbe",
            capture_output=True,
            text=True,
        )
        (destination / "motion-events.txt").write_text(result.stdout + result.stderr)
        if "result=60 two-pointer moves completed" not in result.stdout:
            raise ValueError("Two-pointer injection failed: " + result.stdout)
        run("adb", "pull", remote + "/.", destination / "frames")
        frames = list((destination / "frames").glob("*.png"))
        if len(frames) != 22:
            raise ValueError(f"Expected 22 captured frames, got {len(frames)}")
        run("adb", "shell", "am", "force-stop", package)
    # Do not publish the generated test signing key or probe binaries as evidence.
    shutil.rmtree(build)


if __name__ == "__main__":
    main()
