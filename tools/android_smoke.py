"""Install the published APK and verify real Android Activity startup/restart via adb.
Run against an already-booted emulator/device. Artifacts include logcat and screenshots.
The test checks the Activity, rather than treating compilation or a surviving service as success.
"""

import argparse
import hashlib
import json
import re
import subprocess
import time
from pathlib import Path

PACKAGE = "by.cablerouteplanner.app"
# Country startup includes DEM extraction, SHA-256 and full SQLite integrity_check.
FULL_MAP_SETTLE_SECONDS = 600


def file_digest(path):
    with path.open("rb") as stream:
        checksum = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            checksum.update(block)
        return checksum.hexdigest()


def startup_timings(logs: str) -> list[dict]:
    pattern = r"CRP_(STARTUP|GEODATA_VALIDATION) stage=([\w-]+)(?: source=(\S+))? elapsedMs=([\d.]+)"
    return [
        dict(
            category=match[1].lower(),
            stage=match[2],
            source=match[3],
            elapsed_ms=float(match[4]),
        )
        for match in re.finditer(pattern, logs)
    ]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", type=Path)
    parser.add_argument("--apk-dir", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--package", default=PACKAGE)
    parser.add_argument("--launches", type=int, default=3)
    parser.add_argument("--settle-seconds", type=int, default=10)
    parser.add_argument("--wait-map-ready", action="store_true")
    parser.add_argument(
        "--full-map",
        action="store_true",
        help="Use the full-country validation budget; requires --wait-map-ready.",
    )
    args = parser.parse_args()
    if args.full_map and not args.wait_map_ready:
        parser.error("--full-map requires --wait-map-ready")
    settle_seconds = FULL_MAP_SETTLE_SECONDS if args.full_map else args.settle_seconds
    args.output.mkdir(parents=True, exist_ok=True)
    apk = args.apk
    if apk is None:
        candidates = list(args.apk_dir.rglob("*-Signed.apk")) if args.apk_dir else []
        if len(candidates) != 1:
            parser.error(
                "Provide --apk, or --apk-dir containing exactly one Signed.apk"
            )
        apk = candidates[0]
    if not apk.is_file():
        parser.error("APK does not exist")

    def adb(
        *command, check=True, binary=False, timeout=90, failure_prefix="adb-failure"
    ):
        result = subprocess.run(
            [args.adb, *command],
            capture_output=True,
            text=not binary,
            timeout=timeout,
        )
        if check and result.returncode:
            (args.output / f"{failure_prefix}.stdout").write_bytes(
                result.stdout if binary else result.stdout.encode("utf-8")
            )
            (args.output / f"{failure_prefix}.stderr").write_bytes(
                result.stderr if binary else result.stderr.encode("utf-8")
            )
            raise subprocess.CalledProcessError(
                result.returncode,
                result.args,
                output=result.stdout,
                stderr=result.stderr,
            )
        return result.stdout

    report = dict(
        package=args.package,
        sha256=file_digest(apk),
        apk_bytes=apk.stat().st_size,
        install_seconds=None,
        launches=[],
        success=False,
    )
    try:
        adb("wait-for-device")
        report["android_release"] = adb(
            "shell", "getprop", "ro.build.version.release"
        ).strip()
        report["abi"] = adb("shell", "getprop", "ro.product.cpu.abi").strip()
        install_started = time.perf_counter()
        adb("install", "-r", str(apk), timeout=600)
        report["install_seconds"] = time.perf_counter() - install_started
        resolved = adb(
            "shell",
            "cmd",
            "package",
            "resolve-activity",
            "--brief",
            "-a",
            "android.intent.action.MAIN",
            "-c",
            "android.intent.category.LAUNCHER",
            args.package,
        )
        component = next(
            (
                line.strip()
                for line in resolved.splitlines()
                if line.strip().startswith(args.package + "/")
            ),
            None,
        )
        if not component:
            raise RuntimeError("Launcher Activity was not resolved: " + resolved)
        report["activity"] = component
        for index in range(args.launches):
            adb("shell", "am", "force-stop", args.package)
            adb("logcat", "-c")
            launch_started = time.perf_counter()
            start = adb("shell", "am", "start", "-W", "-n", component, timeout=180)
            activity_start_seconds = time.perf_counter() - launch_started
            if "Error:" in start or "Exception" in start:
                raise RuntimeError("Activity start failed: " + start)
            # Keep observing after am start: AppCompat failures can occur just after it returns.
            map_ready = None
            map_ready_seconds = None
            observation_seconds = (
                settle_seconds if args.wait_map_ready or index == 0 else 15
            )
            for _ in range(observation_seconds):
                time.sleep(1)
                pid = adb("shell", "pidof", args.package, check=False).strip()
                if not pid:
                    raise RuntimeError("Application died after launching Activity")
                if args.wait_map_ready:
                    current_logs = adb("logcat", "-d", f"--pid={pid}", "-v", "brief")
                    map_ready = next(
                        (
                            line
                            for line in current_logs.splitlines()
                            if "CRP_OFFLINE_MAP_READY" in line
                        ),
                        None,
                    )
                    if map_ready:
                        map_ready_seconds = time.perf_counter() - launch_started
                        time.sleep(
                            2
                        )  # Allow the next map frame to be presented before capture.
                        break
            if args.wait_map_ready and not map_ready:
                raise RuntimeError(
                    "Activity survived but offline map did not become ready"
                )
            activities = adb("shell", "dumpsys", "activity", "activities")
            resumed = [
                line.strip()
                for line in activities.splitlines()
                if re.search(
                    r"(mResumedActivity|topResumedActivity|ResumedActivity:)", line
                )
            ]
            if not any(args.package in line for line in resumed):
                raise RuntimeError(
                    "Application Activity is not resumed: " + "\n".join(resumed)
                )
            logs = adb("logcat", "-d", f"--pid={pid}", "-v", "threadtime")
            (args.output / f"launch-{index + 1}.logcat.txt").write_text(logs)
            # The crash buffer avoids false positives from unrelated system services.
            crashes = adb("logcat", "-b", "crash", "-d")
            if args.package in crashes:
                raise RuntimeError("Application crash buffer is not empty: " + crashes)
            # This later screenshot is separate evidence from the feature marker.
            # Its capture interval is not the timestamp of the first rendered frame.
            screenshot_started = time.perf_counter() - launch_started
            (args.output / f"launch-{index + 1}.png").write_bytes(
                adb("exec-out", "screencap", "-p", binary=True)
            )
            screenshot_finished = time.perf_counter() - launch_started
            report["launches"].append(
                dict(
                    attempt=index + 1,
                    pid=pid,
                    resumed=resumed,
                    map_ready=map_ready,
                    activity_start_seconds=activity_start_seconds,
                    map_ready_seconds=map_ready_seconds,
                    startup_timings=startup_timings(logs),
                    screenshot=f"launch-{index + 1}.png",
                    screenshot_capture_start_seconds=screenshot_started,
                    screenshot_capture_end_seconds=screenshot_finished,
                )
            )
        report["success"] = True
    except Exception as error:
        report["error"] = str(error)
        if isinstance(error, subprocess.CalledProcessError):
            report["adb_failure"] = dict(command=error.cmd, returncode=error.returncode)
        try:
            (args.output / "failure.png").write_bytes(
                adb(
                    "exec-out",
                    "screencap",
                    "-p",
                    binary=True,
                    failure_prefix="capture-failure",
                )
            )
        except (OSError, subprocess.SubprocessError) as capture_error:
            report["capture_error"] = str(capture_error)
        raise
    finally:
        try:
            (args.output / "last.logcat.txt").write_text(
                adb("logcat", "-d", "-v", "threadtime", check=False)
            )
        finally:
            (args.output / "report.json").write_text(
                json.dumps(report, indent=2) + "\n"
            )
            print(json.dumps(report), flush=True)


if __name__ == "__main__":
    main()
