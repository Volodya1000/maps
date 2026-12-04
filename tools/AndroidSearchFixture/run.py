"""Run a reviewed fixture APK on an emulator; persist evidence, never publish it."""

import argparse
import base64
import hashlib
import json
import os
import re
import sqlite3
import subprocess
import zipfile
from pathlib import Path

from tools.AndroidSearchFixture.prepare import APP_ID, APP_SHA
from tools.AndroidSearchFixture.radio import RadioGate


def validate_proof(proof: dict, contract: dict) -> None:
    expected = {
        "success": True,
        "appSourceSha": contract["appSourceSha"],
        "appId": contract["appId"],
        "query": contract["query"],
        "sourceId": contract["sourceId"],
        "waypointCount": 2,
        "productionAcceptance": False,
    }
    for key, value in expected.items():
        if proof.get(key) != value:
            raise ValueError(f"Invalid positive-search evidence: {key}")
    if proof.get("installedDatabaseSha256", "").lower() != contract["databaseSha256"]:
        raise ValueError("Installed database hash mismatch")
    state = proof.get("beforeStateSha256", "")
    if (
        not re.fullmatch(r"[0-9a-fA-F]{64}", state)
        or state != proof.get("afterStateSha256")
        or proof.get("routeCount", 0) < 1
    ):
        raise ValueError("Waypoints/routes not proven unchanged")
    metadata = proof.get("searchMetadata", {})
    if any(
        metadata.get(key) != "1"
        for key in ("version", "own_name_tokens", "house_number_tokens")
    ):
        raise ValueError("Installed runtime search capability not proven")
    focus = proof.get("focus", {})
    if not (
        focus.get("highlightedCoordinates", 0) > 1
        and 0 < focus.get("Width", 0) < focus.get("Height", 0)
    ):
        raise ValueError("Tall-viewport highlight/focus evidence missing")


def command(*args: str, timeout: int = 60) -> str:
    return subprocess.check_output(
        args, text=True, stderr=subprocess.STDOUT, timeout=timeout
    )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if list(output.iterdir()):
        raise ValueError("Evidence output must be empty")
    sdk = Path(os.environ["ANDROID_HOME"])
    adb = str(sdk / "platform-tools/adb")
    devices = [
        line.split()[0]
        for line in command(adb, "devices").splitlines()
        if line.endswith("\tdevice")
    ]
    if len(devices) != 1 or not devices[0].startswith("emulator-"):
        raise ValueError("Exactly one emulator is required; no physical device actions")
    serial = devices[0]

    def device(*parts: str, timeout: int = 60) -> str:
        return command(adb, "-s", serial, *parts, timeout=timeout)

    if device("shell", "getprop", "ro.kernel.qemu").strip() != "1":
        raise ValueError("Target is not proven to be an emulator")
    build_tools = sdk / "build-tools/34.0.0"
    certificate = command(
        str(build_tools / "apksigner"),
        "verify",
        "--verbose",
        "--print-certs",
        str(args.apk),
    )
    permissions = command(
        str(build_tools / "aapt"), "dump", "permissions", str(args.apk)
    )
    badging = command(str(build_tools / "aapt"), "dump", "badging", str(args.apk))
    if (
        "android.permission.INTERNET" in permissions
        or f"package: name='{APP_ID}'" not in badging
    ):
        raise ValueError("Wrong identity or network permission in fixture APK")
    with zipfile.ZipFile(args.apk) as apk:
        contract = json.loads(apk.read("assets/Data/fixture-test.json"))
        raw_database = apk.read("assets/Data/geodata.sqlite")
    if (
        contract["appSourceSha"] != APP_SHA
        or contract["appId"] != APP_ID
        or not contract["synthetic"]
    ):
        raise ValueError("Unpinned/non-synthetic fixture")
    if hashlib.sha256(raw_database).hexdigest() != contract["databaseSha256"]:
        raise ValueError("Packaged database does not match contract")
    with sqlite3.connect(":memory:") as database:
        database.deserialize(raw_database)
        if database.execute("PRAGMA integrity_check").fetchone() != ("ok",):
            raise ValueError("Packaged database integrity failure")
        if (
            dict(database.execute("SELECT key,value FROM search_metadata"))
            != contract["searchMetadata"]
        ):
            raise ValueError("Packaged search capability mismatch")
    # All mutations are restricted to this fixed fixture identity on the proven emulator.
    existing = device("shell", "pm", "list", "packages", APP_ID).splitlines()
    if f"package:{APP_ID}" in existing:
        if device("uninstall", APP_ID).strip() != "Success":
            raise ValueError("Could not remove the previous isolated fixture")
    device("install", str(args.apk.resolve()))
    image = sdk / "system-images/android-34/google_apis/x86_64/source.properties"
    (output / "system-image-source.properties").write_text(
        image.read_text()
        if image.is_file()
        else "System-image source.properties unavailable\n",
        encoding="utf-8",
    )
    (output / "certificate.txt").write_text(certificate, encoding="utf-8")
    (output / "permissions.txt").write_text(permissions, encoding="utf-8")
    (output / "fixture.json").write_text(
        json.dumps(contract, indent=2) + "\n", encoding="utf-8"
    )
    radios = RadioGate(device, output)
    try:
        network = radios.disable()
        package_state = device("shell", "dumpsys", "package", APP_ID)
        if re.search(
            r"android.permission.ACCESS_(?:FINE|COARSE)_LOCATION: granted=true",
            package_state,
        ):
            raise ValueError("Fixture must run without granted location permission")
        instrument = device(
            "shell",
            "am",
            "instrument",
            "-w",
            "-r",
            f"{APP_ID}/{APP_ID}.SearchProbe",
            timeout=180,
        )
        # Do not persist base64 twice or accept a zero adb exit as test success.
        fields = dict(
            re.findall(
                r"^INSTRUMENTATION_RESULT: (\w+)=(.*)$", instrument, re.MULTILINE
            )
        )
        (output / "instrumentation.txt").write_text(
            re.sub(
                r"(?m)^INSTRUMENTATION_RESULT: screenshotPngBase64=.*$",
                "INSTRUMENTATION_RESULT: screenshotPngBase64=[saved separately]",
                instrument,
            ),
            encoding="utf-8",
        )
        if "INSTRUMENTATION_CODE: -1" not in instrument:
            raise ValueError("Instrumentation did not finish successfully")
        proof = json.loads(fields["proof"])
        validate_proof(proof, contract)
        png = base64.b64decode(fields["screenshotPngBase64"], validate=True)
        if not png.startswith(b"\x89PNG\r\n\x1a\n"):
            raise ValueError("Missing PNG screenshot")
        (output / "selected-address.png").write_bytes(png)
        network_after = radios.verify_after()
        proof.update(
            {
                "emulatorSerial": serial,
                "androidVersion": device(
                    "shell", "getprop", "ro.build.version.release"
                ).strip(),
                "abi": device("shell", "getprop", "ro.product.cpu.abi").strip(),
                "network": {
                    "before": network,
                    "after": network_after,
                    "report": "network.json",
                },
                "apkBytes": args.apk.stat().st_size,
                "apkSha256": hashlib.sha256(args.apk.read_bytes()).hexdigest(),
                "screenshotSha256": hashlib.sha256(png).hexdigest(),
                "physicalDeviceVerified": False,
            }
        )
        (output / "proof.json").write_text(
            json.dumps(proof, indent=2) + "\n", encoding="utf-8"
        )
    finally:
        radios.diagnostics()


if __name__ == "__main__":
    main()
