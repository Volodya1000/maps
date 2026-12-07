"""Functional evidence remains independent of the unmodified device-offline gate."""

import base64
import json
import unittest

from tools.AndroidSearchFixture.functional import decode_result
from tools.AndroidSearchFixture.prepare import APP_ID, APP_SHA, QUERY, SOURCE_ID


class FunctionalFixture:
    def setUp(self):
        self.contract = {
            "appSourceSha": APP_SHA,
            "appId": APP_ID,
            "query": QUERY,
            "sourceId": SOURCE_ID,
            "databaseSha256": "b" * 64,
        }
        self.proof = {
            "success": True,
            "appSourceSha": APP_SHA,
            "appId": APP_ID,
            "query": QUERY,
            "sourceId": SOURCE_ID,
            "installedDatabaseSha256": "b" * 64,
            "beforeStateSha256": "c" * 64,
            "afterStateSha256": "c" * 64,
            "waypointCount": 2,
            "routeCount": 1,
            "productionAcceptance": False,
            "searchMetadata": {
                "version": "1",
                "own_name_tokens": "1",
                "house_number_tokens": "1",
            },
            "focus": {"highlightedCoordinates": 6, "Width": 412, "Height": 860},
        }
        self.png = b"\x89PNG\r\n\x1a\nsynthetic-unit-only"

    def output(self, proof=None, code="-1", png=None):
        return (
            "INSTRUMENTATION_RESULT: proof="
            + json.dumps(self.proof if proof is None else proof)
            + "\nINSTRUMENTATION_RESULT: screenshotPngBase64="
            + base64.b64encode(self.png if png is None else png).decode()
            + "\nINSTRUMENTATION_CODE: "
            + code
            + "\n"
        )


class FunctionalResultTests(FunctionalFixture, unittest.TestCase):
    def test_same_pinned_address_focus_route_and_runtime_index_proof_is_required(self):
        proof, png = decode_result(self.output(), self.contract)
        self.assertEqual(self.proof, proof)
        self.assertEqual(self.png, png)
        for case, change in {
            "wrong_address": {"sourceId": "wrong"},
            "wrong_runtime_db": {"installedDatabaseSha256": "d" * 64},
            "route_changed": {"afterStateSha256": "d" * 64},
            "no_highlight": {
                "focus": {"highlightedCoordinates": 0, "Width": 412, "Height": 860}
            },
            "no_index": {"searchMetadata": {}},
            "probe_failed": {"success": False},
        }.items():
            with self.subTest(case=case):
                with self.assertRaises((ValueError, KeyError)):
                    decode_result(self.output(self.proof | change), self.contract)

    def test_adb_success_is_not_probe_success_and_partial_or_duplicate_payloads_fail(
        self,
    ):
        for case, text in {
            "cancelled": self.output(code="0"),
            "prefix_code": self.output(code="-10"),
            "missing_finish": self.output().replace("INSTRUMENTATION_CODE: -1\n", ""),
            "duplicate_proof": self.output() + "INSTRUMENTATION_RESULT: proof={}\n",
            "not_png": self.output(png=b"synthetic-not-png"),
        }.items():
            with self.subTest(case=case):
                with self.assertRaises((ValueError, KeyError)):
                    decode_result(text, self.contract)


class FunctionalExecutionTests(FunctionalFixture, unittest.TestCase):
    def setUp(self):
        super().setUp()
        import tempfile
        from pathlib import Path

        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)

    def package(self, *, index=True, pin=APP_SHA, house="8A"):
        import hashlib
        import sqlite3
        import zipfile
        from pathlib import Path

        from tools.AndroidSearchFixture.functional import CRITICAL_INPUTS

        with sqlite3.connect(":memory:") as db:
            db.executescript(
                "CREATE TABLE search_metadata(key TEXT,value TEXT); CREATE TABLE search_places(source_id TEXT,kind TEXT,house_number TEXT); CREATE TABLE search_tokens(token TEXT,place_id INTEGER);"
            )
            db.executemany(
                "INSERT INTO search_metadata VALUES(?,?)",
                [
                    ("version", "1"),
                    ("own_name_tokens", "1"),
                    ("house_number_tokens", "1"),
                ],
            )
            db.execute(
                "INSERT INTO search_places VALUES(?,?,?)", (SOURCE_ID, "House", house)
            )
            if index == "wrong_table":
                db.execute(
                    "CREATE INDEX search_tokens_by_place ON search_places(source_id)"
                )
            elif index:
                db.execute(
                    "CREATE INDEX search_tokens_by_place ON search_tokens(place_id)"
                )
            db.commit()
            data = db.serialize()
        contract = self.contract | {
            "appSourceSha": pin,
            "synthetic": True,
            "databaseSha256": hashlib.sha256(data).hexdigest(),
            "searchMetadata": self.proof["searchMetadata"],
        }
        apk = self.root / "fixture.apk"
        with zipfile.ZipFile(apk, "w") as z:
            z.writestr("assets/Data/fixture-test.json", json.dumps(contract))
            z.writestr("assets/Data/geodata.sqlite", data)
        inputs = Path(__file__).resolve().parents[2] / "tools/AndroidSearchFixture"
        receipt = {
            "appSourceSha": APP_SHA,
            "appId": APP_ID,
            "harnessHeadSha": "e" * 40,
            "apkBytes": apk.stat().st_size,
            "apkSha256": hashlib.sha256(apk.read_bytes()).hexdigest(),
            "harnessFilesSha256": {
                "tools/AndroidSearchFixture/" + name: hashlib.sha256(
                    (inputs / name).read_bytes()
                ).hexdigest()
                for name in CRITICAL_INPUTS
            },
        }
        return apk, receipt, contract

    def calls(
        self,
        apk,
        contract,
        *,
        internet=False,
        bad_installed=False,
        granted=False,
        instrument=None,
    ):
        from pathlib import Path
        from shutil import copyfile
        from unittest.mock import Mock

        proof = self.proof | {
            "installedDatabaseSha256": contract["databaseSha256"],
            "strict_device_offline": "DONT_LEAK_FAKE_PASS",
            "error": "DONT_LEAK_ERROR",
        }
        output = self.output(proof) if instrument is None else instrument

        def call(*args, **kwargs):
            name = Path(args[0]).name
            if name == "git":
                return "e" * 40
            if name == "apksigner":
                return "Signer #1 certificate SHA-256 digest: " + "a" * 64 + "\n"
            if name == "aapt":
                return (
                    ("android.permission.INTERNET" if internet else "")
                    if args[2] == "permissions"
                    else "package: name='" + APP_ID + "' versionCode='6'\n"
                )
            if args[1:] == ("devices",):
                return "emulator-DONT_LEAK_SERIAL\tdevice\n"
            self.assertEqual(("-s", "emulator-DONT_LEAK_SERIAL"), args[1:3])
            parts = args[3:]
            if parts[:2] == ("shell", "getprop"):
                return {
                    "ro.kernel.qemu": "1",
                    "ro.build.version.sdk": "34",
                    "ro.product.cpu.abi": "x86_64",
                }[parts[2]]
            if parts[:4] == ("shell", "pm", "list", "packages"):
                return ""
            if parts[0] == "install":
                return "Performing Streamed Install\nSuccess\n"
            if parts[:3] == ("shell", "pm", "path"):
                return "package:/data/app/DONT_LEAK_PATH/base.apk\n"
            if parts[0] == "pull":
                copyfile(apk, parts[2])
                if bad_installed:
                    Path(parts[2]).write_bytes(b"synthetic-wrong-binary")
                return "DONT_LEAK_PULL_LOG"
            if parts[:3] == ("shell", "dumpsys", "package"):
                return (
                    "android.permission.ACCESS_FINE_LOCATION: granted=true"
                    if granted
                    else "DONT_LEAK_PACKAGE_STATE"
                )
            if parts[:3] == ("shell", "am", "instrument"):
                return output
            raise AssertionError("unexpected command in functional-only path")

        return Mock(side_effect=call)

    def test_new_signed_package_manifest_pin_database_index_and_installed_binary_are_verified(
        self,
    ):
        from tools.AndroidSearchFixture.functional import run_functional

        apk, receipt, contract = self.package()
        call = self.calls(apk, contract)
        report = run_functional(apk, receipt, self.root, self.root, call)
        self.assertEqual("pass", report["functional_search"])
        for field in (
            "signature_verified",
            "manifest_without_internet",
            "packaged_index_verified",
            "build_receipt_verified",
            "installed_apk_hash_verified",
            "installed_runtime_index_verified",
            "address_verified",
            "focus_geometry_verified",
            "route_waypoints_unchanged",
        ):
            self.assertTrue(report[field], field)
        self.assertEqual(receipt["apkSha256"], report["apk_sha256"])
        self.assertEqual("new_synthetic_build", report["apk_origin"])
        self.assertEqual("not_proven", report["strict_device_offline"])
        self.assertFalse(report["physical_device_verified"])
        self.assertFalse(report["country_verified"])
        self.assertFalse(report["production_acceptance"])
        self.assertNotIn("DONT_LEAK", json.dumps(report))
        self.assertTrue(
            any(
                c.args[3:6] == ("shell", "am", "instrument")
                for c in call.call_args_list
            )
        )
        self.assertFalse(
            any(
                "svc" in c.args or ("shell", "cmd", "connectivity") == c.args[3:6]
                for c in call.call_args_list
            )
        )

    def test_missing_index_wrong_app_or_unmapped_house_cannot_reach_install(self):
        from tools.AndroidSearchFixture.functional import run_functional

        for case, options in {
            "index_missing": {"index": False},
            "index_wrong_table": {"index": "wrong_table"},
            "wrong_pin": {"pin": "d" * 40},
            "wrong_house": {"house": "9"},
        }.items():
            with self.subTest(case=case):
                apk, receipt, contract = self.package(**options)
                call = self.calls(apk, contract)
                report = run_functional(apk, receipt, self.root, self.root, call)
                self.assertEqual("fail", report["functional_search"])
                self.assertEqual("packaged_apk", report["stage"])
                self.assertFalse(any("install" in c.args for c in call.call_args_list))
                self.assertEqual("not_proven", report["strict_device_offline"])

    def test_receipt_signature_and_actual_manifest_fail_before_device_mutations(self):
        import subprocess

        from tools.AndroidSearchFixture.functional import run_functional

        for case in ("receipt_hash", "receipt_harness", "signature", "internet"):
            with self.subTest(case=case):
                apk, receipt, contract = self.package()
                call = self.calls(apk, contract, internet=case == "internet")
                if case == "receipt_hash":
                    receipt["apkSha256"] = "d" * 64
                if case == "receipt_harness":
                    receipt["harnessHeadSha"] = "d" * 40
                if case == "signature":
                    old = call.side_effect

                    def rejected(*args, _original=old, **kwargs):
                        if args[1:2] == ("verify",):
                            raise subprocess.CalledProcessError(
                                1, args, "DONT_LEAK_SIGNER_ERROR"
                            )
                        return _original(*args, **kwargs)

                    call.side_effect = rejected
                report = run_functional(apk, receipt, self.root, self.root, call)
                self.assertEqual("fail", report["functional_search"])
                self.assertEqual("packaged_apk", report["stage"])
                self.assertFalse(any("install" in c.args for c in call.call_args_list))
                self.assertNotIn("DONT_LEAK", json.dumps(report))

    def test_install_mismatch_permissions_and_probe_failure_keep_offline_unproven(self):
        from tools.AndroidSearchFixture.functional import run_functional

        for case, options, stage in (
            ("installed_hash", {"bad_installed": True}, "installed_apk"),
            ("location_granted", {"granted": True}, "installed_permissions"),
            (
                "probe_cancelled",
                {"instrument": self.output(code="0")},
                "functional_proof",
            ),
        ):
            with self.subTest(case=case):
                apk, receipt, contract = self.package()
                call = self.calls(apk, contract, **options)
                report = run_functional(apk, receipt, self.root, self.root, call)
                self.assertEqual("fail", report["functional_search"])
                self.assertEqual(stage, report["stage"])
                self.assertEqual("not_proven", report["strict_device_offline"])
                self.assertFalse(report["installed_runtime_index_verified"])
                self.assertNotIn("DONT_LEAK", json.dumps(report))

    def test_unverified_device_is_rejected_before_install_or_probe(self):
        from tools.AndroidSearchFixture.functional import run_functional

        for case in ("physical", "not_qemu", "wrong_api", "wrong_abi"):
            with self.subTest(case=case):
                apk, receipt, contract = self.package()
                call = self.calls(apk, contract)
                original = call.side_effect

                def identity(*args, _original=original, _case=case, **kwargs):
                    if _case == "physical" and args[1:] == ("devices",):
                        return "DONT_LEAK_PHYSICAL\tdevice\n"
                    if _case == "not_qemu" and args[-1:] == ("ro.kernel.qemu",):
                        return "0"
                    if _case == "wrong_api" and args[-1:] == ("ro.build.version.sdk",):
                        return "35"
                    if _case == "wrong_abi" and args[-1:] == ("ro.product.cpu.abi",):
                        return "arm64-v8a"
                    return _original(*args, **kwargs)

                call.side_effect = identity
                report = run_functional(apk, receipt, self.root, self.root, call)
                self.assertEqual("fail", report["functional_search"])
                self.assertEqual("emulator_identity", report["stage"])
                self.assertFalse(
                    any(
                        "install" in c.args or "instrument" in c.args
                        for c in call.call_args_list
                    )
                )
                self.assertEqual("not_proven", report["strict_device_offline"])

    def test_public_log_and_summary_always_mark_functional_scope_without_raw_data(self):
        import io
        import os
        from contextlib import redirect_stdout
        from unittest.mock import patch

        from tools.AndroidSearchFixture import functional

        apk, receipt, contract = self.package()
        report = functional.run_functional(
            apk, receipt, self.root, self.root, self.calls(apk, contract)
        )
        receipt_file = self.root / "build.json"
        summary = self.root / "summary.md"
        for case in ("valid", "bad_receipt"):
            with self.subTest(case=case):
                receipt_file.write_text(
                    json.dumps(receipt) if case == "valid" else "DONT_LEAK_BAD_JSON"
                )
                with (
                    patch.dict(
                        os.environ,
                        {
                            "ANDROID_HOME": "DONT_LEAK_ENV",
                            "GITHUB_STEP_SUMMARY": str(summary),
                        },
                        clear=True,
                    ),
                    patch.object(functional, "run_functional", return_value=report),
                    redirect_stdout(io.StringIO()) as output,
                ):
                    code = functional.main(
                        ["--apk", str(apk), "--build-report", str(receipt_file)]
                    )
                rendered = output.getvalue()
                self.assertEqual(rendered, summary.read_text())
                data = json.loads(rendered)
                self.assertEqual(0 if case == "valid" else 1, code)
                self.assertEqual("not_proven", data["strict_device_offline"])
                self.assertFalse(data["physical_device_verified"])
                self.assertFalse(data["country_verified"])
                self.assertFalse(data["production_acceptance"])
                self.assertNotIn("DONT_LEAK", rendered)

    def diagnostic_report(self, render):
        from tools.AndroidSearchFixture.functional import run_functional

        apk, receipt, contract = self.package()
        proof = self.proof | {"installedDatabaseSha256": contract["databaseSha256"]}
        report = run_functional(
            apk,
            receipt,
            self.root,
            self.root,
            self.calls(apk, contract, instrument=render(proof)),
        )
        self.assertEqual("functional_proof", report["stage"])
        self.assertEqual("validation_failed", report["failure_kind"])
        self.assertIsNone(report["return_code"])
        self.assertTrue(report["installed_apk_hash_verified"])
        self.assertTrue(report["packaged_index_verified"])
        for key in (
            "installed_runtime_index_verified",
            "address_verified",
            "focus_geometry_verified",
            "route_waypoints_unchanged",
            "physical_device_verified",
            "country_verified",
            "production_acceptance",
        ):
            self.assertFalse(report[key], key)
        self.assertEqual("not_proven", report["strict_device_offline"])
        self.assertNotIn("DONT_LEAK", json.dumps(report))
        return report

    def test_decoder_reports_first_finish_failure_without_offending_code(self):
        for code, category in (
            (None, "finish.missing"),
            ("0", "finish.not_success"),
            ("-10", "finish.not_success"),
            ("DONT_LEAK_CODE", "finish.invalid"),
            ("-1\nINSTRUMENTATION_CODE: -1", "finish.duplicate"),
        ):
            with self.subTest(category=category, code=code):
                text = (
                    "DONT_LEAK_STDOUT"
                    if code is None
                    else "INSTRUMENTATION_CODE: " + code + "\nDONT_LEAK_STDOUT"
                )
                report = self.diagnostic_report(lambda _proof, text=text: text)
                self.assertEqual(category, report.get("failure_category"))

    def test_decoder_distinguishes_missing_duplicate_and_invalid_payloads(self):
        for key in ("proof", "screenshotPngBase64"):
            for duplicate in (False, True):
                with self.subTest(key=key, duplicate=duplicate):

                    def render(proof, key=key, duplicate=duplicate):
                        text = self.output(proof)
                        if duplicate:
                            return text + f"INSTRUMENTATION_RESULT: {key}=DONT_LEAK\n"
                        return "\n".join(
                            line
                            for line in text.splitlines()
                            if not line.startswith(f"INSTRUMENTATION_RESULT: {key}=")
                        )

                    report = self.diagnostic_report(render)
                    prefix = "proof" if key == "proof" else "screenshot"
                    self.assertEqual(
                        prefix + (".duplicate" if duplicate else ".missing"),
                        report.get("failure_category"),
                    )
        for payload in ("DONT_LEAK_JSON", "[]", "null"):
            with self.subTest(payload=payload):
                report = self.diagnostic_report(
                    lambda proof, payload=payload: self.output(proof).replace(
                        json.dumps(proof), payload
                    )
                )
                self.assertEqual("proof.invalid", report.get("failure_category"))

    def test_decoder_names_original_proof_criterion_in_original_order(self):
        cases = (
            ({"success": False}, "proof.success"),
            ({"appSourceSha": "DONT_LEAK"}, "proof.app_source"),
            ({"appId": "DONT_LEAK"}, "proof.app_identity"),
            ({"query": "DONT_LEAK"}, "proof.query"),
            ({"sourceId": "DONT_LEAK"}, "proof.source_id"),
            ({"waypointCount": 3}, "proof.waypoints"),
            ({"productionAcceptance": True}, "proof.production_acceptance"),
            ({"installedDatabaseSha256": "DONT_LEAK"}, "proof.database_hash"),
            ({"afterStateSha256": "DONT_LEAK"}, "proof.route_state"),
            ({"routeCount": 0}, "proof.route_state"),
            ({"searchMetadata": {}}, "proof.runtime_index"),
            ({"focus": {}}, "proof.focus_geometry"),
            ({"success": False, "sourceId": "DONT_LEAK"}, "proof.success"),
            ({"focus": None}, "proof.invalid"),
        )
        for change, category in cases:
            with self.subTest(category=category, change=change):
                report = self.diagnostic_report(
                    lambda proof, change=change: self.output(proof | change)
                )
                self.assertEqual(category, report.get("failure_category"))

    def test_decoder_distinguishes_screenshot_encoding_from_png_signature(self):
        report = self.diagnostic_report(
            lambda proof: self.output(proof).replace(
                base64.b64encode(self.png).decode(), "DONT_LEAK_BASE64!"
            )
        )
        self.assertEqual("screenshot.encoding", report.get("failure_category"))
        report = self.diagnostic_report(
            lambda proof: self.output(proof, png=b"DONT_LEAK_NOT_PNG")
        )
        self.assertEqual("screenshot.png", report.get("failure_category"))

    def test_cancelled_probe_exports_only_allowlisted_checkpoint_and_category(self):
        for case, (context, expected) in enumerate(
            (
                (
                    {"checkpoint": "search_results", "failureCategory": "cancelled"},
                    ("search_results", "cancelled"),
                ),
                (
                    {
                        "checkpoint": "DONT_LEAK_PATH_DEVICE",
                        "failureCategory": "DONT_LEAK_CREDENTIAL",
                    },
                    ("unknown", "unknown"),
                ),
                ({"checkpoint": [], "failureCategory": {}}, ("unknown", "unknown")),
                ({}, ("unknown", "unknown")),
                ({"error": "DONT_LEAK_" + "x" * 4096}, ("unknown", "unknown")),
            )
        ):
            with self.subTest(case=case):
                report = self.diagnostic_report(
                    lambda _proof, context=context: (
                        "INSTRUMENTATION_RESULT: proof="
                        + json.dumps(
                            {
                                "success": False,
                                "error": "DONT_LEAK_STACK_STDOUT",
                                **context,
                            }
                        )
                        + "\nINSTRUMENTATION_CODE: 0\n"
                    )
                )
                self.assertEqual("finish.not_success", report.get("failure_category"))
                self.assertEqual(expected[0], report.get("probe_checkpoint"))
                self.assertEqual(expected[1], report.get("probe_failure_category"))

    def test_cancellation_context_limit_is_bounded_without_changing_rejection(self):
        for length in (4095, 4096, 4097):
            with self.subTest(length=length):
                payload = {
                    "success": False,
                    "checkpoint": "map_ready",
                    "failureCategory": "cancelled",
                    "error": "DONT_LEAK",
                }
                payload["error"] += "x" * (length - len(json.dumps(payload)))
                encoded = json.dumps(payload)
                self.assertEqual(length, len(encoded))
                report = self.diagnostic_report(
                    lambda _proof, encoded=encoded: "INSTRUMENTATION_RESULT: proof="
                    + encoded
                    + "\nINSTRUMENTATION_CODE: 0\n"
                )
                self.assertEqual("finish.not_success", report.get("failure_category"))
                self.assertEqual(
                    "map_ready" if length <= 4096 else "unknown",
                    report.get("probe_checkpoint"),
                )

    def test_diagnostic_classification_preserves_original_proof_acceptance(self):
        from tools.AndroidSearchFixture.run import validate_proof

        for change in (
            {},
            {"success": 1, "waypointCount": 2.0, "productionAcceptance": 0},
            {"success": False},
            {"installedDatabaseSha256": None},
            {"beforeStateSha256": 42},
            {"searchMetadata": None},
            {"focus": None},
            {"routeCount": "DONT_LEAK"},
        ):
            proof = self.proof | change
            with self.subTest(change=change):
                try:
                    validate_proof(proof, self.contract)
                    original_accepted = True
                except (ValueError, AttributeError, TypeError):
                    original_accepted = False
                try:
                    decode_result(self.output(proof), self.contract)
                    diagnostic_accepted = True
                except ValueError:
                    diagnostic_accepted = False
                self.assertEqual(original_accepted, diagnostic_accepted)

    def test_cancelled_csharp_probe_uses_exact_allowlists_without_exception_details(
        self,
    ):
        import re
        from pathlib import Path

        from tools.AndroidSearchFixture.functional import (
            PROBE_CHECKPOINTS,
            PROBE_FAILURE_CATEGORIES,
        )

        source = (
            Path(__file__).resolve().parents[2]
            / "tools/AndroidSearchFixture/SearchInstrumentation.cs"
        ).read_text()
        self.assertEqual(
            PROBE_CHECKPOINTS, set(re.findall(r'checkpoint = "([^"]+)"', source))
        )
        self.assertEqual(
            PROBE_FAILURE_CATEGORIES, set(re.findall(r'=> "([^"]+)"', source))
        )
        self.assertNotIn("error.ToString()", source)
        self.assertNotIn("error.Message", source)

    def test_diagnostic_failure_summary_is_redacted_and_does_not_credit_acceptance(
        self,
    ):
        import io
        import os
        from contextlib import redirect_stdout
        from unittest.mock import patch

        from tools.AndroidSearchFixture import functional

        report = self.diagnostic_report(
            lambda proof: self.output(proof | {"sourceId": "DONT_LEAK_ADDRESS"})
        )
        receipt = self.root / "receipt.json"
        receipt.write_text("{}")
        summary = self.root / "summary.md"
        with (
            patch.dict(
                os.environ,
                {"ANDROID_HOME": "DONT_LEAK_ENV", "GITHUB_STEP_SUMMARY": str(summary)},
            ),
            patch.object(functional, "run_functional", return_value=report),
            redirect_stdout(io.StringIO()) as output,
        ):
            code = functional.main(
                ["--apk", "DONT_LEAK_APK", "--build-report", str(receipt)]
            )
        self.assertEqual(1, code)
        self.assertEqual(output.getvalue(), summary.read_text())
        self.assertEqual(
            "proof.source_id", json.loads(output.getvalue()).get("failure_category")
        )
        self.assertNotIn("DONT_LEAK", output.getvalue())

    def test_hosted_mode_pins_app_builds_once_and_has_no_artifact_distribution(self):
        from pathlib import Path

        import yaml

        workflow = yaml.load(
            (
                Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml"
            ).read_text(),
            Loader=yaml.BaseLoader,
        )
        steps = workflow["jobs"]["android-search-functional"]["steps"]
        refs = [
            step["with"]["ref"]
            for step in steps
            if step.get("uses") == "actions/checkout@v7"
            and "ref" in step.get("with", {})
        ]
        self.assertEqual([APP_SHA], refs)
        builds = [
            step
            for step in steps
            if "tools.AndroidSearchFixture.build" in step.get("run", "")
        ]
        self.assertEqual(1, len(builds))
        self.assertFalse(
            any("upload-artifact" in step.get("uses", "") for step in steps)
        )
        probe = next(
            step
            for step in steps
            if step.get("uses") == "reactivecircus/android-emulator-runner@v2"
        )
        self.assertIn("tools.AndroidSearchFixture.functional", probe["with"]["script"])
        self.assertIn(
            "--build-report artifacts/search-functional/build.json",
            probe["with"]["script"],
        )


if __name__ == "__main__":
    unittest.main()
