"""Radio-only diagnostic: fresh observations, fixed safe labels, no application."""

import ipaddress
import json
import os
import re
import subprocess
import tempfile
import time
from pathlib import Path

from tools.AndroidSearchFixture.radio import (
    RadioGate,
    _routes_offline,
    _section,
    _values,
    offline_reasons,
)
from tools.AndroidSearchFixture.run import command

QUERIES = {
    "airplane_or_mobile_setting": ("settings", "get", "global", "mobile_data"),
    "wifi_setting_not_disabled": ("settings", "get", "global", "wifi_on"),
    "wifi_not_disabled": ("dumpsys", "wifi"),
    "wifi_status_not_disabled": ("cmd", "wifi", "status"),
    "cellular_not_off_and_disconnected": ("dumpsys", "telephony.registry"),
    "active_or_unknown_android_network": ("dumpsys", "connectivity"),
    "routes4_not_offline": ("ip", "-4", "route", "show", "table", "all"),
    "routes6_not_offline": ("ip", "-6", "route", "show", "table", "all"),
}


def _current(report, query):
    samples = report.get("samples", [])
    if not samples:
        return None
    start = samples[-2]["seconds"] if len(samples) > 1 else float("-inf")
    end = samples[-1]["seconds"]
    matches = [
        r
        for r in report.get("commands", [])
        if r.get("command") == ["shell", *query]
        and start < r.get("startedSeconds", float("-inf")) <= end
    ]
    return matches[-1] if matches else None


def _code(record):
    code = (record or {}).get("returncode")
    return code if type(code) is int and -(2**31) <= code < 2**31 else None


def _wifi(record):
    if _code(record) != 0 or record.get("error"):
        return "unverified"
    states = set(
        re.findall(r"(?m)^[ \t]*Wi-Fi is ([^\r\n]+)$", record.get("output", ""))
    )
    if len(states) == 1 and next(iter(states)) in (
        "disabled",
        "disabling",
        "enabled",
        "enabling",
    ):
        return next(iter(states))
    return "unrecognized"


def _route_category(text):
    for line in text.splitlines():
        if _routes_offline(line):
            continue
        parts = line.split()
        if parts[0] in ("unreachable", "throw", "prohibit", "blackhole"):
            return "unsupported_route_type"
        destination = (
            parts[1]
            if parts[0] in ("local", "broadcast") and len(parts) > 1
            else parts[0]
        )
        try:
            if not ipaddress.ip_network(destination, strict=False).is_loopback:
                return "non_loopback_destination"
        except ValueError:
            return "unrecognized_destination_or_header"
        if "dev" not in parts or parts.index("dev") + 1 == len(parts):
            return "missing_interface_evidence"
        if parts[parts.index("dev") + 1] != "lo":
            return "non_loopback_interface"
        return "unrecognized_loopback_form"
    return "unverified"


def _state_category(reason, text):
    if reason == "cellular_not_off_and_disconnected":
        current = _section(text, "last known state:", "local logs:")
        if current is None:
            return "unrecognized_current_state_section"
        data = _values(current, r"^[ \t]*mDataConnectionState=(-?\d+)[ \t]*$")
        radio = _values(current, r"^[ \t]*mRadioPowerState=(-?\d+)[ \t]*$")
        if not data or not radio:
            return "missing_operational_field"
        if any(v != "0" for v in data):
            return "mobile_data_not_disconnected"
        return "mobile_radio_not_off" if radio != ["0"] else "unrecognized_slot_layout"
    if reason == "active_or_unknown_android_network":
        if re.search(r"(?m)^[ \t]*Active default network: [0-9]+[ \t]*$", text):
            return "default_network_present"
        networks = _section(text, "Current Networks:", "Status for known UIDs:")
        if networks is None:
            return "unrecognized_network_section"
        return (
            "current_network_present"
            if networks.strip()
            else "unrecognized_default_state"
        )
    return "operational_state_not_proven"


def _program(error):
    args = getattr(error, "cmd", None)
    path = (
        args[0]
        if isinstance(args, (list, tuple)) and args
        else getattr(error, "filename", None)
    )
    name = Path(path).name if isinstance(path, str) else None
    return name if name in ("adb", "sdkmanager", "avdmanager", "emulator") else None


def safe_summary(report: dict, accepted: bool) -> dict:
    """Construct every output field; never serialize source records or exceptions."""
    last = report.get("samples", [{}])[-1] if report.get("samples") else {}
    settings = last.get("settings", {})
    observed = {"settings": settings}
    for field, reason in {
        "wifi": "wifi_not_disabled",
        "wifi_status": "wifi_status_not_disabled",
        "phone": "cellular_not_off_and_disconnected",
        "connectivity": "active_or_unknown_android_network",
        "routes4": "routes4_not_offline",
        "routes6": "routes6_not_offline",
    }.items():
        record = _current(report, QUERIES[reason])
        observed[field] = (
            record.get("output")
            if _code(record) == 0 and not record.get("error")
            else None
        )
    # Same unchanged acceptance predicate; missing current observations cannot pass.
    reasons = list(
        dict.fromkeys([*last.get("reasons", []), *offline_reasons(observed)])
    )
    checks = []
    for reason in reasons:
        query = QUERIES.get(reason)
        if query is None:
            checks.append(
                {
                    "check": "unknown_check",
                    "command": None,
                    "return_code": None,
                    "category": "unverified",
                }
            )
            continue
        if (
            reason == "airplane_or_mobile_setting"
            and settings.get("airplane_mode_on") != "1"
        ):
            query = ("settings", "get", "global", "airplane_mode_on")
        record = _current(report, query)
        category = "operational_state_not_proven"
        if record is None:
            category = "not_observed_in_last_sample"
        elif record.get("error") == "TimeoutExpired":
            category = "command_timeout"
        elif _code(record) != 0:
            category = "command_failed"
        elif reason.startswith("routes"):
            category = _route_category(record.get("output", ""))
        else:
            category = _state_category(reason, record.get("output", ""))
        checks.append(
            {
                "check": reason,
                "command": query[0],
                "return_code": _code(record),
                "category": category,
            }
        )
    image = report.get("image", {})
    image_verified = (
        image.get("sdk") == "34"
        and image.get("abi") == "x86_64"
        and bool(image.get("fingerprint"))
    )
    required = [*QUERIES.values(), ("settings", "get", "global", "airplane_mode_on")]
    complete = image_verified and all(
        _code(_current(report, q)) == 0 and not _current(report, q).get("error")
        for q in required
    )
    verified = (
        accepted and report.get("beforeVerified") is True and not reasons and complete
    )
    if not verified and not checks:
        checks.append(
            {
                "check": "stability_or_image_not_proven",
                "command": None,
                "return_code": None,
                "category": "unverified",
            }
        )
    return {
        "result": "offline_verified" if verified else "offline_unverified",
        "application_acceptance": False,
        "states": {
            "airplane": {"0": "off", "1": "on"}.get(
                settings.get("airplane_mode_on"), "unknown"
            ),
            "wifi_setting": {
                "0": "off",
                "1": "on",
                "2": "on_airplane",
                "3": "off_airplane",
            }.get(settings.get("wifi_on"), "unknown"),
            "mobile_setting": {"0": "off", "1": "on"}.get(
                settings.get("mobile_data"), "unknown"
            ),
            "wifi_operational": _wifi(_current(report, ("dumpsys", "wifi"))),
            "mobile_operational": "off_and_disconnected"
            if _code(_current(report, ("dumpsys", "telephony.registry"))) == 0
            and "cellular_not_off_and_disconnected" not in reasons
            else "unverified",
        },
        "checks": checks,
    }


def diagnose(device, output: Path):
    gate = RadioGate(device, output)
    accepted = False
    failure = "none"
    try:
        gate.disable()
        accepted = True
    except Exception as error:
        # Security boundary: retain failure classification, never exception strings/argv.
        failure = "gate_rejected" if isinstance(error, ValueError) else "probe_error"
    summary = safe_summary(gate.report, accepted)
    summary["probe_status"] = failure
    return summary, 0 if summary["result"] == "offline_verified" else 1


def _device(adb):
    devices = [
        line.split()[0]
        for line in command(adb, "devices", timeout=5).splitlines()
        if line.endswith("\tdevice")
    ]
    if len(devices) != 1 or not devices[0].startswith("emulator-"):
        raise ValueError("unverified emulator")

    def device(*parts, timeout=60):
        return command(adb, "-s", devices[0], *parts, timeout=timeout)

    if device("shell", "getprop", "ro.kernel.qemu", timeout=5).strip() != "1":
        raise ValueError("unverified emulator")
    return device


def boot_and_diagnose(sdk: Path, private: Path):
    """Capture SDK/emulator output privately; never emit argv, dumps or boot logs."""
    adb = str(sdk / "platform-tools/adb")
    if any(
        line.endswith("\tdevice")
        for line in command(adb, "devices", timeout=5).splitlines()
    ):
        raise ValueError("existing device: refuse mutation")
    sdkmanager = sdk / "cmdline-tools/latest/bin/sdkmanager"
    avdmanager = sdk / "cmdline-tools/latest/bin/avdmanager"
    command(
        str(sdkmanager),
        "--install",
        "emulator",
        "system-images;android-34;google_apis;x86_64",
        "--channel=0",
        timeout=300,
    )
    (private / "avd").mkdir()
    environment = dict(os.environ, ANDROID_AVD_HOME=str(private / "avd"))
    subprocess.run(
        [
            str(avdmanager),
            "create",
            "avd",
            "--force",
            "-n",
            "test",
            "--package",
            "system-images;android-34;google_apis;x86_64",
        ],
        input="no\n",
        text=True,
        capture_output=True,
        env=environment,
        check=True,
        timeout=60,
    )
    with (private / "boot.log").open("wb") as boot_log:
        emulator = subprocess.Popen(
            [
                str(sdk / "emulator/emulator"),
                "-avd",
                "test",
                "-no-window",
                "-gpu",
                "swiftshader_indirect",
                "-no-snapshot",
                "-noaudio",
                "-no-boot-anim",
            ],
            env=environment,
            stdout=boot_log,
            stderr=subprocess.STDOUT,
        )
        try:
            deadline = time.monotonic() + 300
            while time.monotonic() < deadline:
                if emulator.poll() is not None:
                    raise ValueError("emulator stopped")
                ready = False
                try:
                    device = _device(adb)
                    ready = (
                        device(
                            "shell", "getprop", "sys.boot_completed", timeout=5
                        ).strip()
                        == "1"
                    )
                except (ValueError, subprocess.SubprocessError):
                    ready = False
                if ready:
                    return diagnose(device, private)
                # Bounded boot observation; the radio gate is never retried.
                time.sleep(min(1, max(0, deadline - time.monotonic())))
            raise ValueError("boot not proven")
        finally:
            emulator.terminate()
            try:
                emulator.wait(timeout=10)
            except subprocess.TimeoutExpired:
                emulator.kill()
                emulator.wait(timeout=10)


def main():
    summary = safe_summary({}, False)
    summary["checks"] = [
        {
            "check": "diagnostic_setup_not_proven",
            "command": None,
            "return_code": None,
            "category": "unverified",
        }
    ]
    status = 1
    try:
        with tempfile.TemporaryDirectory(prefix="radio-only-") as raw:
            summary, status = boot_and_diagnose(
                Path(os.environ["ANDROID_HOME"]), Path(raw)
            )
    except Exception as error:
        # Boundary deliberately exports no traceback, identifiers or environment values.
        summary = safe_summary({}, False)
        summary["checks"] = [
            {
                "check": "diagnostic_setup_not_proven",
                "command": _program(error),
                "return_code": _code(
                    {"returncode": getattr(error, "returncode", None)}
                ),
                "category": "command_timeout"
                if isinstance(error, subprocess.TimeoutExpired)
                else "setup_failed",
            }
        ]
        status = 1
    try:
        if os.environ.get("GITHUB_STEP_SUMMARY"):
            Path(os.environ["GITHUB_STEP_SUMMARY"]).write_text(
                json.dumps(summary, sort_keys=True) + "\n", encoding="utf-8"
            )
    except OSError:
        summary["result"] = "offline_unverified"
        summary["checks"].append(
            {
                "check": "summary_not_written",
                "command": None,
                "return_code": None,
                "category": "output_failed",
            }
        )
        status = 1
    print(json.dumps(summary, sort_keys=True))
    return status


if __name__ == "__main__":
    raise SystemExit(main())
