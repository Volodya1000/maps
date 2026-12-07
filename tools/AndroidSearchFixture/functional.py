"""Separate synthetic app scenario; never asserts whole-device offline status."""

import argparse
import base64
import hashlib
import json
import os
import re
import sqlite3
import subprocess
import tempfile
import zipfile
from pathlib import Path

from tools.AndroidSearchFixture.prepare import APP_ID, APP_SHA, QUERY, SOURCE_ID
from tools.AndroidSearchFixture.run import command, validate_proof

CRITICAL_INPUTS = (
    "SearchInstrumentation.cs",
    "Fixture.targets",
    "build.py",
    "prepare.py",
    "fixture.osm",
)
PROBE_CHECKPOINTS = frozenset(
    (
        "fixture_contract",
        "launch",
        "map_ready",
        "runtime_database",
        "runtime_index",
        "waypoints",
        "route_build",
        "search_open",
        "search_input",
        "search_results",
        "result_button",
        "selection",
        "route_preservation",
        "focus_geometry",
        "screenshot",
    )
)
PROBE_FAILURE_CATEGORIES = frozenset(
    ("cancelled", "invalid_operation", "sqlite", "io", "access_denied", "unexpected")
)
MAXIMUM_CANCELLATION_PROOF_CHARACTERS = 4096


class FunctionalProofError(ValueError):
    """Only fixed diagnostic labels cross the public report boundary."""

    def __init__(self, category, context=None):
        super().__init__(category)
        self.category = category
        self.context = context or {}


def cancellation_context(text):
    context = {"probe_checkpoint": "unknown", "probe_failure_category": "unknown"}
    rows = re.findall(r"(?m)^INSTRUMENTATION_RESULT: proof=([^\r\n]*)\r?$", text)
    if len(rows) != 1 or len(rows[0]) > MAXIMUM_CANCELLATION_PROOF_CHARACTERS:
        return context
    try:
        proof = json.loads(rows[0])
        if not isinstance(proof, dict) or proof.get("success") is not False:
            return context
        for key, source, allowed in (
            ("probe_checkpoint", "checkpoint", PROBE_CHECKPOINTS),
            ("probe_failure_category", "failureCategory", PROBE_FAILURE_CATEGORIES),
        ):
            value = proof.get(source)
            if isinstance(value, str) and value in allowed:
                context[key] = value
    except (ValueError, RecursionError):
        return context  # Malformed cancellation data adds no diagnostic credit.
    return context


def proof_failure_category(proof, contract):
    # Diagnostic-only mirror of the unchanged validator's order. It is called
    # only AFTER rejection; validate_proof remains the acceptance authority.
    try:
        for key, expected, category in (
            ("success", True, "proof.success"),
            ("appSourceSha", contract["appSourceSha"], "proof.app_source"),
            ("appId", contract["appId"], "proof.app_identity"),
            ("query", contract["query"], "proof.query"),
            ("sourceId", contract["sourceId"], "proof.source_id"),
            ("waypointCount", 2, "proof.waypoints"),
            ("productionAcceptance", False, "proof.production_acceptance"),
        ):
            if proof.get(key) != expected:
                return category
        if (
            proof.get("installedDatabaseSha256", "").lower()
            != contract["databaseSha256"]
        ):
            return "proof.database_hash"
        state = proof.get("beforeStateSha256", "")
        if (
            not re.fullmatch(r"[0-9a-fA-F]{64}", state)
            or state != proof.get("afterStateSha256")
            or proof.get("routeCount", 0) < 1
        ):
            return "proof.route_state"
        metadata = proof.get("searchMetadata", {})
        if any(
            metadata.get(key) != "1"
            for key in ("version", "own_name_tokens", "house_number_tokens")
        ):
            return "proof.runtime_index"
        focus = proof.get("focus", {})
        if not (
            focus.get("highlightedCoordinates", 0) > 1
            and 0 < focus.get("Width", 0) < focus.get("Height", 0)
        ):
            return "proof.focus_geometry"
    except (AttributeError, KeyError, TypeError, ValueError):
        return "proof.invalid"
    return "proof.unexpected"


def decode_result(text, contract):
    codes = re.findall(r"(?m)^INSTRUMENTATION_CODE: (-?\d+)\r?$", text)
    if codes != ["-1"]:
        rows = re.findall(r"(?m)^INSTRUMENTATION_CODE:([^\r\n]*)\r?$", text)
        category = (
            "finish.missing"
            if not rows
            else "finish.duplicate"
            if len(rows) != 1
            else "finish.invalid"
            if not re.fullmatch(r" -?\d+", rows[0])
            else "finish.not_success"
        )
        raise FunctionalProofError(
            category, cancellation_context(text) if codes == ["0"] else None
        )
    values = {}
    for key, prefix in (("proof", "proof"), ("screenshotPngBase64", "screenshot")):
        rows = re.findall(rf"(?m)^INSTRUMENTATION_RESULT: {key}=([^\r\n]*)\r?$", text)
        if len(rows) != 1:
            raise FunctionalProofError(
                prefix + (".missing" if not rows else ".duplicate")
            )
        values[key] = rows[0]
    try:
        proof = json.loads(values["proof"])
    except (ValueError, RecursionError):
        raise FunctionalProofError("proof.invalid") from None
    try:
        validate_proof(proof, contract)
    except Exception:
        raise FunctionalProofError(proof_failure_category(proof, contract)) from None
    try:
        png = base64.b64decode(values["screenshotPngBase64"], validate=True)
    except (ValueError, TypeError):
        raise FunctionalProofError("screenshot.encoding") from None
    if not png.startswith(b"\x89PNG\r\n\x1a\n"):
        raise FunctionalProofError("screenshot.png")
    return proof, png


def verify_package(apk_path, receipt, sdk, call=command):
    raw = apk_path.read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    if (
        receipt.get("appSourceSha") != APP_SHA
        or receipt.get("appId") != APP_ID
        or receipt.get("apkSha256") != sha
        or receipt.get("apkBytes") != len(raw)
    ):
        raise ValueError("build receipt does not match exact new APK")
    harness = Path(__file__).resolve().parents[2]
    head = call("git", "-C", str(harness), "rev-parse", "HEAD").strip()
    if not re.fullmatch(r"[0-9a-f]{40}", head) or receipt.get("harnessHeadSha") != head:
        raise ValueError("new build must belong to the current reviewed harness")
    for name in CRITICAL_INPUTS:
        key = "tools/AndroidSearchFixture/" + name
        if (
            receipt.get("harnessFilesSha256", {}).get(key)
            != hashlib.sha256(Path(__file__).with_name(name).read_bytes()).hexdigest()
        ):
            raise ValueError("reviewed harness source mismatch")
    tools = sdk / "build-tools/34.0.0"
    certificate = call(
        str(tools / "apksigner"), "verify", "--verbose", "--print-certs", str(apk_path)
    )
    signers = re.findall(
        r"(?m)^Signer #1 certificate SHA-256 digest: ([0-9a-fA-F]{64})\r?$", certificate
    )
    if len(signers) != 1:
        raise ValueError("signature signer not identified")
    permissions = call(str(tools / "aapt"), "dump", "permissions", str(apk_path))
    badging = call(str(tools / "aapt"), "dump", "badging", str(apk_path))
    if "android.permission.INTERNET" in permissions or re.findall(
        r"(?m)^package: name='([^']+)'", badging
    ) != [APP_ID]:
        raise ValueError("manifest permission or identity mismatch")
    with zipfile.ZipFile(apk_path) as apk:
        contract = json.loads(apk.read("assets/Data/fixture-test.json"))
        database_bytes = apk.read("assets/Data/geodata.sqlite")
    if (
        contract.get("appSourceSha") != APP_SHA
        or contract.get("appId") != APP_ID
        or contract.get("synthetic") is not True
        or contract.get("query") != QUERY
        or contract.get("sourceId") != SOURCE_ID
        or hashlib.sha256(database_bytes).hexdigest() != contract.get("databaseSha256")
    ):
        raise ValueError("pinned synthetic database contract mismatch")
    with sqlite3.connect(":memory:") as database:
        database.deserialize(database_bytes)
        if database.execute("PRAGMA integrity_check").fetchone() != ("ok",):
            raise ValueError("database integrity not verified")
        metadata = dict(database.execute("SELECT key,value FROM search_metadata"))
        if (
            metadata != contract.get("searchMetadata")
            or any(
                metadata.get(k) != "1"
                for k in ("version", "own_name_tokens", "house_number_tokens")
            )
            or database.execute(
                "SELECT count(*) FROM sqlite_master WHERE type='index' AND tbl_name='search_tokens' AND name='search_tokens_by_place'"
            ).fetchone()
            != (1,)
            or database.execute(
                "SELECT kind,house_number FROM search_places WHERE source_id=?",
                (SOURCE_ID,),
            ).fetchone()
            != ("House", "8A")
        ):
            raise ValueError("mapped address and search index not verified")
    return contract, {
        "apk_sha256": sha,
        "apk_bytes": len(raw),
        "signer_sha256": signers[0].lower(),
        "signature_verified": True,
        "manifest_without_internet": True,
        "packaged_index_verified": True,
        "build_receipt_verified": True,
        "harness_source_sha": head,
    }


def run_functional(apk_path, receipt, sdk, private, call=command):
    report = {
        "kind": "synthetic_search_functional",
        "functional_search": "fail",
        "strict_device_offline": "not_proven",
        "production_acceptance": False,
        "physical_device_verified": False,
        "country_verified": False,
        "apk_origin": "new_synthetic_build",
        "app_source_sha": APP_SHA,
        "app_id": APP_ID,
        "query": QUERY,
        "source_id": SOURCE_ID,
        "signature_verified": False,
        "manifest_without_internet": False,
        "packaged_index_verified": False,
        "build_receipt_verified": False,
        "installed_apk_hash_verified": False,
        "installed_runtime_index_verified": False,
        "address_verified": False,
        "focus_geometry_verified": False,
        "route_waypoints_unchanged": False,
    }
    stage = "packaged_apk"
    try:
        contract, package = verify_package(apk_path, receipt, sdk, call)
        report.update(package)
        stage = "emulator_identity"
        adb = str(sdk / "platform-tools/adb")
        devices = [
            line.split()[0]
            for line in call(adb, "devices").splitlines()
            if line.endswith("\tdevice")
        ]
        if len(devices) != 1 or not devices[0].startswith("emulator-"):
            raise ValueError("one emulator required")

        def device(*parts, timeout=60):
            return call(adb, "-s", devices[0], *parts, timeout=timeout)

        if (
            device("shell", "getprop", "ro.kernel.qemu").strip() != "1"
            or device("shell", "getprop", "ro.build.version.sdk").strip() != "34"
            or device("shell", "getprop", "ro.product.cpu.abi").strip() != "x86_64"
        ):
            raise ValueError("API 34 x86_64 emulator not verified")
        stage = "install"
        if (
            f"package:{APP_ID}"
            in device("shell", "pm", "list", "packages", APP_ID).splitlines()
        ):
            if device("uninstall", APP_ID).strip() != "Success":
                raise ValueError("isolated fixture removal failed")
        if hashlib.sha256(apk_path.read_bytes()).hexdigest() != report["apk_sha256"]:
            raise ValueError("APK changed after verification")
        if device("install", str(apk_path.resolve())).strip().splitlines()[-1:] != [
            "Success"
        ]:
            raise ValueError("installation not verified")
        stage = "installed_apk"
        paths = device("shell", "pm", "path", APP_ID).strip().splitlines()
        if (
            len(paths) != 1
            or not paths[0].startswith("package:/data/app/")
            or not paths[0].endswith("/base.apk")
        ):
            raise ValueError("installed fixture source not identified")
        installed = private / "installed.apk"
        device("pull", paths[0].removeprefix("package:"), str(installed))
        if hashlib.sha256(installed.read_bytes()).hexdigest() != report["apk_sha256"]:
            raise ValueError("installed APK hash mismatch")
        report["installed_apk_hash_verified"] = True
        stage = "installed_permissions"
        state = device("shell", "dumpsys", "package", APP_ID)
        if re.search(
            r"android.permission.(?:INTERNET|ACCESS_FINE_LOCATION|ACCESS_COARSE_LOCATION): granted=true",
            state,
        ):
            raise ValueError("unexpected network/location grant")
        stage = "instrumentation"
        text = device(
            "shell",
            "am",
            "instrument",
            "-w",
            "-r",
            f"{APP_ID}/{APP_ID}.SearchProbe",
            timeout=180,
        )
        stage = "functional_proof"
        proof, png = decode_result(text, contract)
        report.update(
            functional_search="pass",
            installed_runtime_index_verified=True,
            address_verified=True,
            focus_geometry_verified=True,
            route_waypoints_unchanged=True,
            installed_database_sha256=contract["databaseSha256"],
            route_state_sha256=proof["beforeStateSha256"].lower(),
            screenshot_sha256=hashlib.sha256(png).hexdigest(),
        )
        stage = "complete"
    except Exception as error:
        # Public boundary: no raw adb/probe output, serials, paths or exception text.
        if stage == "functional_proof":
            report["failure_category"] = (
                error.category
                if isinstance(error, FunctionalProofError)
                else "unexpected"
            )
            if isinstance(error, FunctionalProofError):
                report.update(error.context)
        report["failure_kind"] = (
            "command_timeout"
            if isinstance(error, subprocess.TimeoutExpired)
            else "command_failed"
            if isinstance(error, subprocess.CalledProcessError)
            else "validation_failed"
        )
        code = getattr(error, "returncode", None)
        report["return_code"] = (
            code if type(code) is int and -(2**31) <= code < 2**31 else None
        )
    report["stage"] = stage
    return report


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--build-report", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        receipt = json.loads(args.build_report.read_text())
        with tempfile.TemporaryDirectory(prefix="functional-fixture-") as private:
            report = run_functional(
                args.apk, receipt, Path(os.environ["ANDROID_HOME"]), Path(private)
            )
    except Exception:
        report = {
            "kind": "synthetic_search_functional",
            "functional_search": "fail",
            "strict_device_offline": "not_proven",
            "stage": "setup",
            "production_acceptance": False,
            "physical_device_verified": False,
            "country_verified": False,
        }
    try:
        if os.environ.get("GITHUB_STEP_SUMMARY"):
            Path(os.environ["GITHUB_STEP_SUMMARY"]).write_text(
                json.dumps(report, sort_keys=True) + "\n", encoding="utf-8"
            )
    except OSError:
        report.update(functional_search="fail", stage="summary_output")
    print(json.dumps(report, sort_keys=True))
    return 0 if report["functional_search"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
