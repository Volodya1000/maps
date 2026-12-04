"""Safe public projection and radio-only orchestration, no emulator or APK needed."""

import io
import json
import os
import subprocess
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import Mock, patch

from tools.AndroidSearchFixture import diagnose_radio as diagnostic


class RadioOnlyTests(unittest.TestCase):
    def report(self):
        settings = {"airplane_mode_on": "1", "wifi_on": "3", "mobile_data": "0"}
        outputs = {
            ("settings", "get", "global", "airplane_mode_on"): "1",
            ("settings", "get", "global", "wifi_on"): "3",
            ("settings", "get", "global", "mobile_data"): "0",
            ("dumpsys", "wifi"): "Wi-Fi is disabled\nSSID=DONT_LEAK_SSID\n",
            ("cmd", "wifi", "status"): "Wifi is disabled\n",
            (
                "dumpsys",
                "telephony.registry",
            ): "last known state:\n Phone Id=0\n mDataConnectionState=0\n mRadioPowerState=0\nlocal logs:\n DONT_LEAK_DEVICE\n",
            (
                "dumpsys",
                "connectivity",
            ): "Active default network: none\nCurrent Networks:\n\nStatus for known UIDs:\n",
            (
                "ip",
                "-4",
                "route",
                "show",
                "table",
                "all",
            ): "local 127.0.0.1 dev lo table local proto kernel scope host src 127.0.0.1\n",
            (
                "ip",
                "-6",
                "route",
                "show",
                "table",
                "all",
            ): "local ::1 dev lo table local proto kernel metric 0 pref medium\n",
        }
        return {
            "image": {
                "sdk": "34",
                "abi": "x86_64",
                "fingerprint": "DONT_LEAK_FINGERPRINT",
            },
            "beforeVerified": True,
            "samples": [
                {"seconds": 1, "settings": settings, "reasons": []},
                {"seconds": 3, "settings": settings, "reasons": []},
            ],
            "commands": [
                {
                    "command": ["shell", *q],
                    "startedSeconds": 2,
                    "returncode": 0,
                    "output": out,
                }
                for q, out in outputs.items()
            ],
        }

    def change(self, report, query, **fields):
        record = next(
            r for r in report["commands"] if r["command"] == ["shell", *query]
        )
        record.update(fields)

    def assert_safe(self, value):
        rendered = json.dumps(value)
        self.assertNotIn("DONT_LEAK", rendered)
        self.assertNotIn("10.0.2.255", rendered)
        self.assertFalse(value["application_acceptance"])
        self.assertTrue(
            all(
                c["command"]
                in (
                    None,
                    "ip",
                    "dumpsys",
                    "settings",
                    "cmd",
                    "adb",
                    "sdkmanager",
                    "avdmanager",
                    "emulator",
                )
                for c in value["checks"]
            )
        )

    def test_complete_fresh_evidence_exports_only_safe_labels_and_no_application_acceptance(
        self,
    ):
        summary = diagnostic.safe_summary(self.report(), True)
        self.assertEqual("offline_verified", summary["result"])
        self.assertEqual("disabled", summary["states"]["wifi_operational"])
        self.assertEqual("off_airplane", summary["states"]["wifi_setting"])
        self.assert_safe(summary)

    def test_raw_route_address_identifiers_unknown_reason_and_tokens_are_not_exported(
        self,
    ):
        report = self.report()
        report["samples"][-1]["reasons"] = ["routes4_not_offline", "DONT_LEAK_REASON"]
        self.change(
            report,
            ("ip", "-4", "route", "show", "table", "all"),
            output="broadcast 10.0.2.255 dev DONT_LEAK_INTERFACE table local\nDONT_LEAK_TOKEN",
        )
        summary = diagnostic.safe_summary(report, False)
        self.assertEqual("offline_unverified", summary["result"])
        self.assertEqual("non_loopback_destination", summary["checks"][0]["category"])
        self.assertEqual("unknown_check", summary["checks"][1]["check"])
        self.assert_safe(summary)

    def test_missing_or_stale_last_command_never_reuses_previous_success(self):
        report = self.report()
        report["samples"][-1]["reasons"] = ["wifi_not_disabled"]
        self.change(report, ("dumpsys", "wifi"), startedSeconds=0.5)
        summary = diagnostic.safe_summary(report, True)
        self.assertEqual("offline_unverified", summary["result"])
        self.assertEqual(
            "not_observed_in_last_sample", summary["checks"][0]["category"]
        )
        self.assertIsNone(summary["checks"][0]["return_code"])
        self.assertEqual("unverified", summary["states"]["wifi_operational"])
        self.assert_safe(summary)

    def test_incomplete_operational_state_cannot_become_success_from_empty_reason_list(
        self,
    ):
        report = self.report()
        self.change(
            report, ("dumpsys", "wifi"), output="Wi-Fi is disabling\nDONT_LEAK_TOKEN"
        )
        summary = diagnostic.safe_summary(report, True)
        self.assertEqual("offline_unverified", summary["result"])
        self.assertEqual("disabling", summary["states"]["wifi_operational"])
        self.assert_safe(summary)

    def test_timeout_and_exit_codes_are_classified_without_command_arguments_or_output(
        self,
    ):
        for case, fields, category, code in (
            (
                "timeout",
                {
                    "error": "TimeoutExpired",
                    "returncode": None,
                    "output": "DONT_LEAK_PARTIAL",
                },
                "command_timeout",
                None,
            ),
            (
                "exit",
                {"returncode": 9, "output": "DONT_LEAK_STDERR"},
                "command_failed",
                9,
            ),
        ):
            with self.subTest(case=case):
                report = self.report()
                report["samples"][-1]["reasons"] = ["routes6_not_offline"]
                self.change(
                    report, ("ip", "-6", "route", "show", "table", "all"), **fields
                )
                summary = diagnostic.safe_summary(report, False)
                self.assertEqual(category, summary["checks"][0]["category"])
                self.assertEqual(code, summary["checks"][0]["return_code"])
                self.assert_safe(summary)

    def test_current_mobile_and_network_incompatibilities_have_fixed_reproducible_categories(
        self,
    ):
        cases = (
            (
                "missing_phone_field",
                "cellular_not_off_and_disconnected",
                ("dumpsys", "telephony.registry"),
                "last known state:\n Phone Id=0\n mDataConnectionState=0\nlocal logs:\n DONT_LEAK_TOKEN",
                "missing_operational_field",
            ),
            (
                "active_mobile_data",
                "cellular_not_off_and_disconnected",
                ("dumpsys", "telephony.registry"),
                "last known state:\n Phone Id=0\n mDataConnectionState=2\n mRadioPowerState=1\nlocal logs:\n",
                "mobile_data_not_disconnected",
            ),
            (
                "network_format",
                "active_or_unknown_android_network",
                ("dumpsys", "connectivity"),
                "DONT_LEAK_NETWORK_HEADER",
                "unrecognized_network_section",
            ),
            (
                "nondefault_network",
                "active_or_unknown_android_network",
                ("dumpsys", "connectivity"),
                "Active default network: none\nCurrent Networks:\n DONT_LEAK_NETWORK_ID\nStatus for known UIDs:\n",
                "current_network_present",
            ),
        )
        for case, reason, query, output, category in cases:
            with self.subTest(case=case):
                report = self.report()
                report["samples"][-1]["reasons"] = [reason]
                self.change(report, query, output=output)
                summary = diagnostic.safe_summary(report, False)
                self.assertEqual(category, summary["checks"][0]["category"])
                self.assert_safe(summary)

    def test_gate_is_invoked_once_with_same_arguments_and_rejection_is_not_retried(
        self,
    ):
        device = Mock()
        gate = Mock(report=self.report())
        gate.report["beforeVerified"] = False
        gate.disable.side_effect = ValueError("DONT_LEAK_EXCEPTION")
        with (
            tempfile.TemporaryDirectory() as raw,
            patch.object(diagnostic, "RadioGate", return_value=gate) as factory,
        ):
            summary, code = diagnostic.diagnose(device, Path(raw))
            factory.assert_called_once_with(device, Path(raw))
        gate.disable.assert_called_once_with()
        self.assertEqual(["disable"], [c[0] for c in gate.method_calls])
        self.assertEqual(1, code)
        self.assert_safe(summary)

    def test_public_stdout_and_summary_do_not_leak_setup_exception_environment_or_argv(
        self,
    ):
        error = subprocess.CalledProcessError(
            7, ["adb", "DONT_LEAK_SERIAL"], "DONT_LEAK_TOKEN"
        )
        with tempfile.TemporaryDirectory() as raw:
            summary_path = Path(raw) / "summary.md"
            with (
                patch.dict(
                    os.environ,
                    {
                        "ANDROID_HOME": "DONT_LEAK_ENV",
                        "GITHUB_STEP_SUMMARY": str(summary_path),
                    },
                    clear=True,
                ),
                patch.object(diagnostic, "boot_and_diagnose", side_effect=error),
                redirect_stdout(io.StringIO()) as stdout,
            ):
                code = diagnostic.main()
            rendered = stdout.getvalue()
            self.assertEqual(rendered, summary_path.read_text())
            summary = json.loads(rendered)
            self.assertEqual(1, code)
            self.assertEqual(7, summary["checks"][0]["return_code"])
            self.assert_safe(summary)

    def test_fresh_raw_data_is_private_deleted_and_not_copied_to_stdout_or_summary(
        self,
    ):
        private_paths = []
        expected = diagnostic.safe_summary(self.report(), False)

        def fresh(sdk, private):
            self.assertEqual("DONT_LEAK_ENV", str(sdk))
            self.assertFalse(list(private.iterdir()))
            (private / "network.json").write_text("DONT_LEAK_FRESH_RAW_DATA")
            private_paths.append(private)
            return expected, 1

        with tempfile.TemporaryDirectory() as raw:
            summary_path = Path(raw) / "summary.md"
            with (
                patch.dict(
                    os.environ,
                    {
                        "ANDROID_HOME": "DONT_LEAK_ENV",
                        "GITHUB_STEP_SUMMARY": str(summary_path),
                    },
                    clear=True,
                ),
                patch.object(diagnostic, "boot_and_diagnose", side_effect=fresh),
                redirect_stdout(io.StringIO()) as stdout,
            ):
                self.assertEqual(1, diagnostic.main())
            self.assertEqual(expected, json.loads(stdout.getvalue()))
            self.assertEqual(stdout.getvalue(), summary_path.read_text())
            self.assert_safe(json.loads(stdout.getvalue()))
        self.assertEqual(1, len(private_paths))
        self.assertFalse(private_paths[0].exists())

    def test_existing_device_is_rejected_before_sdk_install_or_mutation(self):
        with (
            tempfile.TemporaryDirectory() as raw,
            patch.object(
                diagnostic, "command", return_value="DONT_LEAK_DEVICE\tdevice\n"
            ) as command,
        ):
            with self.assertRaises(ValueError):
                diagnostic.boot_and_diagnose(Path(raw) / "sdk", Path(raw))
            command.assert_called_once_with(
                str(Path(raw) / "sdk/platform-tools/adb"), "devices", timeout=5
            )

    def test_radio_only_boot_captures_logs_uses_same_image_and_never_builds_or_installs_apk(
        self,
    ):
        def command(*args, **kwargs):
            if args[1:] == ("devices",):
                command.devices += 1
                return "" if command.devices == 1 else "emulator-5554\tdevice\n"
            if args[-1:] in (("ro.kernel.qemu",), ("sys.boot_completed",)):
                return "1"
            return ""

        command.devices = 0
        process = Mock()
        process.poll.return_value = None
        expected = diagnostic.safe_summary(self.report(), False)
        with (
            tempfile.TemporaryDirectory() as raw,
            patch.object(diagnostic, "command", side_effect=command) as calls,
            patch.object(diagnostic.subprocess, "run") as create_avd,
            patch.object(diagnostic.subprocess, "Popen", return_value=process) as start,
            patch.object(diagnostic, "diagnose", return_value=(expected, 1)) as probe,
        ):
            result = diagnostic.boot_and_diagnose(Path(raw) / "sdk", Path(raw))
            self.assertEqual((expected, 1), result)
            probe.assert_called_once()
            self.assertIn(
                "system-images;android-34;google_apis;x86_64",
                calls.call_args_list[1].args,
            )
            avd = create_avd.call_args.args[0]
            self.assertIn("system-images;android-34;google_apis;x86_64", avd)
            emulator_args = start.call_args.args[0]
            self.assertEqual(
                [
                    "-avd",
                    "test",
                    "-no-window",
                    "-gpu",
                    "swiftshader_indirect",
                    "-no-snapshot",
                    "-noaudio",
                    "-no-boot-anim",
                ],
                emulator_args[1:],
            )
            self.assertIsNotNone(start.call_args.kwargs["stdout"])
            self.assertEqual(subprocess.STDOUT, start.call_args.kwargs["stderr"])
            for call in calls.call_args_list:
                self.assertIn(Path(call.args[0]).name, ("adb", "sdkmanager"))
                self.assertFalse(any(str(arg).endswith(".apk") for arg in call.args))
                if Path(call.args[0]).name == "adb":
                    self.assertNotIn(call.args[1], ("install", "uninstall"))
        process.terminate.assert_called_once_with()


if __name__ == "__main__":
    unittest.main()
