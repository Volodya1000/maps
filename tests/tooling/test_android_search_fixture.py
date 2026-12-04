"""Fail-closed evidence handling for the isolated emulator acceptance route."""

import copy
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock

from tools.AndroidSearchFixture.radio import RadioGate, offline_reasons
from tools.AndroidSearchFixture.run import validate_proof


class FixtureEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.contract = {
            "appSourceSha": "a" * 40,
            "appId": "by.cablerouteplanner.fixture.search79",
            "databaseSha256": "b" * 64,
            "query": "Fixtureville Birch Street 8A",
            "sourceId": "way/20",
        }
        self.proof = {
            "success": True,
            "appSourceSha": "a" * 40,
            "appId": self.contract["appId"],
            "installedDatabaseSha256": "b" * 64,
            "query": self.contract["query"],
            "sourceId": "way/20",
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

    def test_accepts_complete_pinned_positive_emulator_proof(self):
        validate_proof(self.proof, self.contract)

    def test_rejects_startup_only_missing_or_wrong_installed_database(self):
        for field in ("sourceId", "installedDatabaseSha256", "appSourceSha", "query"):
            with self.subTest(field=field):
                value = copy.deepcopy(self.proof)
                value[field] = "wrong"
                with self.assertRaises(ValueError):
                    validate_proof(value, self.contract)

    def test_rejects_route_mutation_absent_index_or_failed_probe(self):
        for changes in (
            {"afterStateSha256": "d" * 64},
            {"searchMetadata": {}},
            {"success": False},
            {"waypointCount": 3},
            {"routeCount": 0},
            {"productionAcceptance": True},
        ):
            with self.subTest(changes=changes):
                with self.assertRaises(ValueError):
                    validate_proof(self.proof | changes, self.contract)

    def test_rejects_missing_highlight_or_non_phone_viewport(self):
        for focus in (
            {"highlightedCoordinates": 0, "Width": 412, "Height": 860},
            {"highlightedCoordinates": 6, "Width": 860, "Height": 412},
        ):
            with self.subTest(focus=focus):
                with self.assertRaises(ValueError):
                    validate_proof(self.proof | {"focus": focus}, self.contract)


class RadioEvidenceTests(unittest.TestCase):
    def sample(self):
        return {
            "settings": {"airplane_mode_on": "1", "wifi_on": "0", "mobile_data": "0"},
            "wifi": "Wi-Fi is disabled\nVerbose logging is off\n",
            "wifi_status": "Wifi is disabled\nWifi scanning is only available when wifi is enabled\n",
            "phone": "last known state:\n  Phone Id=0\n    mDataConnectionState=0\n  mRadioPowerState=0\nlocal logs:\n  old mDataConnectionState=2\n",
            "connectivity": "Active default network: none\nCurrent Networks:\n\nStatus for known UIDs:\nNetwork Requests:\n",
            "routes4": "local 127.0.0.0/8 dev lo table local scope host\n",
            "routes6": "local ::1 dev lo table local metric 0\n",
        }

    def test_accepts_real_disabled_states_with_airplane_wifi_setting(self):
        for stored in ("0", "3"):
            with self.subTest(stored=stored):
                sample = self.sample()
                sample["settings"]["wifi_on"] = stored
                self.assertEqual([], offline_reasons(sample))

        sample = self.sample()
        sample["wifi"] += "Wi-Fi is disabled\n"
        self.assertEqual([], offline_reasons(sample))

    def test_stored_flags_never_override_operational_state(self):
        sample = self.sample()
        sample["settings"]["wifi_on"] = "3"
        self.assertIn(
            "wifi_not_disabled",
            offline_reasons(sample | {"wifi": "Wi-Fi is enabling\n"}),
        )
        for value in ("1", "2", "null"):
            with self.subTest(value=value):
                sample = self.sample()
                sample["settings"]["wifi_on"] = value
                self.assertIn("wifi_setting_not_disabled", offline_reasons(sample))

    def test_rejects_incomplete_shutdown_despite_disabled_settings(self):
        for field, value in (
            ("wifi", "Wi-Fi is disabling\n"),
            ("wifi", "Wi-Fi is enabled\n"),
            ("wifi_status", "Wifi is enabled\n"),
            (
                "phone",
                "last known state:\n Phone Id=0\n mDataConnectionState=1\n mRadioPowerState=0\nlocal logs:\n",
            ),
            (
                "phone",
                "last known state:\n Phone Id=0\n mDataConnectionState=0\n mRadioPowerState=1\nlocal logs:\n",
            ),
        ):
            with self.subTest(field=field, value=value):
                self.assertTrue(offline_reasons(self.sample() | {field: value}))

    def test_rejects_active_default_nondefault_and_virtual_networks(self):
        sample = self.sample()
        for field, value in (
            (
                "connectivity",
                sample["connectivity"].replace("network: none", "network: 101"),
            ),
            (
                "connectivity",
                sample["connectivity"].replace(
                    "Current Networks:\n",
                    "Current Networks:\n  NetworkAgentInfo{VPN tun0}\n",
                ),
            ),
            ("routes4", "default via 10.0.2.2 dev eth0 table 100\n"),
            ("routes6", "default via fe80::1 dev veth0 table 101\n"),
        ):
            with self.subTest(field=field):
                self.assertTrue(offline_reasons(sample | {field: value}))

    def test_rejects_missing_truncated_unknown_or_contradictory_evidence(self):
        for field in (
            "wifi",
            "wifi_status",
            "phone",
            "connectivity",
            "routes4",
            "routes6",
        ):
            with self.subTest(field=field):
                self.assertTrue(offline_reasons(self.sample() | {field: None}))
        for field, value in (
            ("phone", "last known state:\n Phone Id=0\n mDataConnectionState=0\n"),
            ("wifi", "Wi-Fi is disabled\nWi-Fi is enabled\n"),
            ("connectivity", "Active default network: none\nCurrent Networks:\n"),
            ("routes4", "Permission denied\n"),
            ("routes4", "local\n"),
        ):
            with self.subTest(field=field):
                self.assertTrue(offline_reasons(self.sample() | {field: value}))

    def gate(self, samples, errors=None):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        state = {"seconds": 0, "sample": -1}
        commands = {
            ("dumpsys", "wifi"): "wifi",
            ("cmd", "wifi", "status"): "wifi_status",
            ("dumpsys", "telephony.registry"): "phone",
            ("dumpsys", "connectivity"): "connectivity",
            ("ip", "-4", "route", "show", "table", "all"): "routes4",
            ("ip", "-6", "route", "show", "table", "all"): "routes6",
        }

        def device(*parts, timeout):
            self.assertGreater(timeout, 0)
            self.assertLessEqual(timeout, 5)
            if parts in (errors or {}):
                raise errors[parts]
            args = parts[1:]
            if args[:1] == ("getprop",):
                return {
                    "ro.build.version.sdk": "34",
                    "ro.build.fingerprint": "synthetic-api34",
                    "ro.product.cpu.abi": "x86_64",
                    "ro.build.version.incremental": "synthetic",
                }[args[1]]
            if args == ("settings", "get", "global", "airplane_mode_on"):
                state["sample"] += 1
            sample = samples[min(state["sample"], len(samples) - 1)]
            if args[:3] == ("settings", "get", "global"):
                return sample["settings"][args[3]]
            return sample[commands[args]] if args in commands else ""

        def sleep(seconds):
            state["seconds"] += seconds

        gate = RadioGate(
            Mock(side_effect=device),
            Path(directory.name),
            clock=lambda: state["seconds"],
            sleep=Mock(side_effect=sleep),
        )
        return gate, state

    def test_waits_for_stable_actual_states_and_records_initial_values_commands_and_image(
        self,
    ):
        initial = self.sample()
        initial["settings"] = {
            "airplane_mode_on": "0",
            "wifi_on": "1",
            "mobile_data": "1",
        }
        initial["wifi"] = "Wi-Fi is enabled\n"
        pending = self.sample() | {"wifi": "Wi-Fi is disabling\n"}
        gate, state = self.gate([initial, pending, self.sample(), self.sample()])
        before = gate.disable()
        self.assertEqual([], before["reasons"])
        self.assertTrue(gate.report["beforeVerified"])
        self.assertGreaterEqual(state["seconds"], 2)
        self.assertEqual(initial["settings"], gate.report["samples"][0]["settings"])
        self.assertEqual("synthetic-api34", gate.report["image"]["fingerprint"])
        mutations = [
            r
            for r in gate.report["commands"]
            if r["command"]
            in (
                ["shell", "cmd", "connectivity", "airplane-mode", "enable"],
                ["shell", "svc", "wifi", "disable"],
                ["shell", "svc", "data", "disable"],
            )
        ]
        self.assertEqual(3, len(mutations))
        for record in gate.report["commands"]:
            self.assertIn("utc", record)
            self.assertIn("elapsedSeconds", record)
            self.assertEqual(0, record["returncode"])
        self.assertEqual(
            gate.report, json.loads((gate.output / "network.json").read_text())
        )

    def test_incomplete_shutdown_expires_with_diagnostics_and_no_offline_success(self):
        pending = self.sample() | {"wifi": "Wi-Fi is disabling\n"}
        gate, state = self.gate([pending])
        with self.assertRaises(ValueError):
            try:
                gate.disable()
            finally:
                gate.diagnostics()
        self.assertEqual(30, state["seconds"])
        self.assertFalse(gate.report["beforeVerified"])
        persisted = json.loads((gate.output / "network.json").read_text())
        self.assertIn("wifi_not_disabled", persisted["samples"][-1]["reasons"])
        self.assertIn(
            ["shell", "ip", "-o", "link"], [r["command"] for r in persisted["commands"]]
        )
        self.assertEqual(
            ["logcat", "-d", "-t", "2000"], persisted["commands"][-1]["command"]
        )

    def test_rejects_new_active_network_after_instrumentation(self):
        active = self.sample()
        active["connectivity"] = active["connectivity"].replace(
            "network: none", "network: 100"
        )
        gate, _ = self.gate([self.sample(), self.sample(), self.sample(), active])
        gate.disable()
        with self.assertRaises(ValueError):
            gate.verify_after()
        self.assertTrue(gate.report["beforeVerified"])
        self.assertFalse(gate.report["afterVerified"])
        self.assertIn(
            "active_or_unknown_android_network", gate.report["samples"][-1]["reasons"]
        )

    def test_command_failure_and_diagnostic_timeout_are_preserved_without_masking_gate_failure(
        self,
    ):
        disable = ("shell", "svc", "wifi", "disable")
        logcat = ("logcat", "-d", "-t", "2000")
        gate, _ = self.gate(
            [self.sample()],
            {
                disable: subprocess.CalledProcessError(
                    1, disable, "synthetic svc failure"
                ),
                logcat: subprocess.TimeoutExpired(logcat, 5, "partial synthetic log"),
            },
        )
        with self.assertRaises(ValueError):
            try:
                gate.disable()
            finally:
                gate.diagnostics()
        self.assertFalse(gate.report["beforeVerified"])
        failures = [
            r
            for r in json.loads((gate.output / "network.json").read_text())["commands"]
            if "error" in r
        ]
        self.assertEqual(
            ["CalledProcessError", "TimeoutExpired"], [r["error"] for r in failures]
        )
        self.assertEqual("synthetic svc failure", failures[0]["output"])
        self.assertEqual("partial synthetic log", failures[1]["output"])

    def test_slow_commands_share_the_settle_deadline_and_timeout_partial_output_is_saved(
        self,
    ):
        gate, state = self.gate([self.sample() | {"wifi": "Wi-Fi is disabling\n"}])
        respond = gate.device.side_effect

        def slow(*parts, timeout):
            duration = min(timeout, 0.7)
            state["seconds"] += duration
            if timeout < 0.7:
                raise subprocess.TimeoutExpired(
                    parts, timeout, "partial synthetic state"
                )
            return respond(*parts, timeout=timeout)

        gate.device.side_effect = slow
        with self.assertRaises(ValueError):
            gate.disable()
        self.assertAlmostEqual(gate.report["settleDeadlineSeconds"], state["seconds"])
        self.assertFalse(gate.report["beforeVerified"])
        errors = [
            r for r in gate.report["commands"] if r.get("error") == "TimeoutExpired"
        ]
        self.assertTrue(errors)
        self.assertEqual("partial synthetic state", errors[-1]["output"])

    def test_rejects_another_phone_slot_and_forwarding_route_without_default(self):
        sample = self.sample()
        sample["phone"] = sample["phone"].replace(
            "  mRadioPowerState=0",
            "  Phone Id=1\n    mDataConnectionState=2\n  mRadioPowerState=0",
        )
        self.assertIn("cellular_not_off_and_disconnected", offline_reasons(sample))
        self.assertIn(
            "routes4_not_offline",
            offline_reasons(
                self.sample()
                | {"routes4": "10.0.2.0/24 dev eth0 proto kernel scope link\n"}
            ),
        )

    def test_rejects_unrecognized_or_ambiguous_loopback_attributes(self):
        for case, line in {
            "unknown_pair": "local 127.0.0.1 dev lo unexpected-output value",
            "duplicate_device": "local 127.0.0.1 dev lo dev lo",
            "missing_metric": "local 127.0.0.1 dev lo metric",
            "nonnumeric_metric": "local 127.0.0.1 dev lo metric unknown",
            "external_source": "local 127.0.0.1 dev lo src 10.0.2.15",
            "unknown_protocol": "local 127.0.0.1 dev lo proto unknown",
        }.items():
            with self.subTest(case=case):
                self.assertIn(
                    "routes4_not_offline",
                    offline_reasons(self.sample() | {"routes4": line + "\n"}),
                )

    def reviewed_route_counterexamples(self):
        return {
            "external_broadcast": "broadcast 10.0.2.255 dev eth0 table local proto kernel scope link src 10.0.2.15",
            "unknown_suffix": "local 127.0.0.1 unexpected-output",
            "truncated_device": "broadcast 127.255.255.255 dev",
        }

    def test_rejects_reviewed_route_counterexamples_through_pre_probe_gate(self):
        for case, line in self.reviewed_route_counterexamples().items():
            with self.subTest(case=case):
                sample = self.sample()
                sample["routes4"] += line + "\n"
                gate, state = self.gate([sample])
                with self.assertRaises(ValueError):
                    try:
                        gate.disable()
                    finally:
                        gate.diagnostics()
                self.assertFalse(gate.report["beforeVerified"])
                self.assertEqual(30, state["seconds"])
                report = json.loads((gate.output / "network.json").read_text())
                self.assertIn("routes4_not_offline", report["samples"][-1]["reasons"])
                self.assertIn(
                    sample["routes4"], [r["output"] for r in report["commands"]]
                )

    def test_rejects_reviewed_route_counterexamples_through_post_probe_gate(self):
        for case, line in self.reviewed_route_counterexamples().items():
            with self.subTest(case=case):
                sample = self.sample()
                sample["routes4"] += line + "\n"
                gate, _ = self.gate(
                    [self.sample(), self.sample(), self.sample(), sample]
                )
                gate.disable()
                with self.assertRaises(ValueError):
                    gate.verify_after()
                self.assertTrue(gate.report["beforeVerified"])
                self.assertFalse(gate.report["afterVerified"])
                report = json.loads((gate.output / "network.json").read_text())
                self.assertIn("routes4_not_offline", report["samples"][-1]["reasons"])
                self.assertIn(
                    sample["routes4"], [r["output"] for r in report["commands"]]
                )

    def test_accepts_supported_loopback_route_forms_through_complete_gate(self):
        # Route text observed on local Linux iproute2-6.15.0, NOT an Android/CI dump.
        # Other state fields and all device responses in this test remain synthetic.
        host = self.sample() | {
            "routes4": "local 127.0.0.0/8 dev lo table local proto kernel scope host src 127.0.0.1 \n"
            "local 127.0.0.1 dev lo table local proto kernel scope host src 127.0.0.1 \n"
            "broadcast 127.255.255.255 dev lo table local proto kernel scope link src 127.0.0.1 \n",
            "routes6": "local ::1 dev lo table local proto kernel metric 0 pref medium\n",
        }
        for case, sample in {
            "sparse_synthetic": self.sample(),
            "host_iproute2_route_text": host,
        }.items():
            with self.subTest(case=case):
                gate, _ = self.gate([sample])
                self.assertEqual([], gate.disable()["reasons"])
                self.assertEqual([], gate.verify_after()["reasons"])
                self.assertTrue(gate.report["beforeVerified"])
                self.assertTrue(gate.report["afterVerified"])
                report = json.loads((gate.output / "network.json").read_text())
                self.assertIn(
                    sample["routes4"], [r["output"] for r in report["commands"]]
                )
                self.assertIn(
                    sample["routes6"], [r["output"] for r in report["commands"]]
                )


if __name__ == "__main__":
    unittest.main()
