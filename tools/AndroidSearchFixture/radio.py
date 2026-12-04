"""Fail-closed emulator radio evidence; unknown dump formats remain unverified."""

import ipaddress
import json
import re
import subprocess
import time
from datetime import UTC, datetime
from pathlib import Path

SETTLE_SECONDS = 30
COMMAND_SECONDS = 5
SAMPLE_INTERVAL_SECONDS = 1


def _values(text: str, pattern: str) -> list[str]:
    return re.findall(pattern, text, re.MULTILINE)


def _section(text: str, start: str, end: str) -> str | None:
    parts = re.split(rf"(?m)^[ \t]*{re.escape(start)}[ \t]*$", text)
    if len(parts) != 2:
        return None
    parts = re.split(rf"(?m)^[ \t]*{re.escape(end)}[ \t]*$", parts[1])
    return parts[0] if len(parts) == 2 else None


def _routes_offline(text: str) -> bool:
    for line in text.splitlines():
        parts = line.split()
        if not parts:
            continue
        kind = parts.pop(0) if parts[0] in ("local", "broadcast") else "unicast"
        if not parts:
            return False
        try:
            destination = ipaddress.ip_network(parts.pop(0), strict=False)
            if not destination.is_loopback:
                return False
            if kind == "broadcast" and (
                destination.version != 4 or destination.prefixlen != 32
            ):
                return False
            # No ignored suffixes: every attribute must be a recognized, unique pair.
            if len(parts) % 2:
                return False
            attributes = dict(zip(parts[::2], parts[1::2], strict=True))
            if (
                len(attributes) != len(parts) // 2
                or attributes.pop("dev", None) != "lo"
            ):
                return False
            allowed = {
                "table": ("local", "255"),
                "proto": ("kernel", "2"),
                "scope": ("host", "link", "254", "253"),
            }
            for key, value in attributes.items():
                if key in allowed:
                    if value not in allowed[key]:
                        return False
                elif key == "src":
                    source = ipaddress.ip_address(value)
                    if source.version != destination.version or not source.is_loopback:
                        return False
                elif key == "metric":
                    if (
                        not re.fullmatch(r"[0-9]{1,10}", value)
                        or int(value) > 0xFFFFFFFF
                    ):
                        return False
                elif key == "pref":
                    if destination.version != 6 or value not in (
                        "low",
                        "medium",
                        "high",
                    ):
                        return False
                else:
                    return False
        except ValueError:
            return False
    return True


def offline_reasons(sample: dict) -> list[str]:
    reasons = []
    settings = sample.get("settings", {})
    if settings.get("airplane_mode_on") != "1" or settings.get("mobile_data") != "0":
        reasons.append("airplane_or_mobile_setting")
    # Both persisted disabled values still require positive operational evidence.
    if settings.get("wifi_on") not in ("0", "3"):
        reasons.append("wifi_setting_not_disabled")
    if set(_values(sample.get("wifi") or "", r"^[ \t]*Wi-Fi is ([^\r\n]+)$")) != {
        "disabled"
    }:
        reasons.append("wifi_not_disabled")
    if set(_values(sample.get("wifi_status") or "", r"^[ \t]*Wifi is ([^\r\n]+)$")) != {
        "disabled"
    }:
        reasons.append("wifi_status_not_disabled")
    phone = _section(sample.get("phone") or "", "last known state:", "local logs:")
    slots = re.split(r"(?m)^[ \t]*Phone Id=(\d+)[ \t]*$", phone or "")
    if (
        phone is None
        or len(slots) < 3
        or len(set(slots[1::2])) != len(slots[1::2])
        or any(
            _values(slot, r"^[ \t]*mDataConnectionState=(-?\d+)[ \t]*$") != ["0"]
            for slot in slots[2::2]
        )
        or _values(phone or "", r"^[ \t]*mRadioPowerState=(-?\d+)[ \t]*$") != ["0"]
    ):
        reasons.append("cellular_not_off_and_disconnected")
    connectivity = sample.get("connectivity") or ""
    networks = _section(connectivity, "Current Networks:", "Status for known UIDs:")
    if (
        _values(connectivity, r"^[ \t]*Active default network: ([^\r\n]+)$") != ["none"]
        or networks is None
        or networks.strip()
    ):
        reasons.append("active_or_unknown_android_network")
    for key in ("routes4", "routes6"):
        if not isinstance(sample.get(key), str) or not _routes_offline(sample[key]):
            reasons.append(key + "_not_offline")
    return reasons


class RadioGate:
    """Record every observation and mutation, including unsuccessful commands."""

    def __init__(self, device, output: Path, *, clock=time.monotonic, sleep=time.sleep):
        self.device, self.output, self.clock, self.sleep = device, output, clock, sleep
        self.report = {
            "commands": [],
            "samples": [],
            "beforeVerified": False,
            "afterVerified": False,
        }

    def _save(self):
        (self.output / "network.json").write_text(
            json.dumps(self.report, indent=2) + "\n", encoding="utf-8"
        )

    def _read(self, *parts, timeout=COMMAND_SECONDS):
        start = self.clock()
        record = {
            "command": list(parts),
            "utc": datetime.now(UTC).isoformat(),
            "startedSeconds": start,
        }
        try:
            result = self.device(*parts, timeout=timeout)
            record.update(returncode=0, output=result)
        except (
            subprocess.CalledProcessError,
            subprocess.TimeoutExpired,
            OSError,
        ) as error:
            result = None
            raw = getattr(error, "output", "") or ""
            record.update(
                returncode=getattr(error, "returncode", None),
                error=type(error).__name__,
                output=raw.decode(errors="replace") if isinstance(raw, bytes) else raw,
            )
        record["elapsedSeconds"] = self.clock() - start
        self.report["commands"].append(record)
        self._save()
        return result

    def snapshot(self, phase, deadline=None):
        commands = {
            "airplane_mode_on": ("settings", "get", "global", "airplane_mode_on"),
            "wifi_on": ("settings", "get", "global", "wifi_on"),
            "mobile_data": ("settings", "get", "global", "mobile_data"),
            "wifi": ("dumpsys", "wifi"),
            "wifi_status": ("cmd", "wifi", "status"),
            "phone": ("dumpsys", "telephony.registry"),
            "connectivity": ("dumpsys", "connectivity"),
            "routes4": ("ip", "-4", "route", "show", "table", "all"),
            "routes6": ("ip", "-6", "route", "show", "table", "all"),
        }
        sample = {}
        for key, args in commands.items():
            remaining = (
                COMMAND_SECONDS
                if deadline is None
                else min(COMMAND_SECONDS, deadline - self.clock())
            )
            sample[key] = (
                self._read("shell", *args, timeout=remaining) if remaining > 0 else None
            )
        sample["settings"] = {
            key: (sample.pop(key) or "").strip()
            for key in ("airplane_mode_on", "wifi_on", "mobile_data")
        }
        reasons = offline_reasons(sample)
        summary = {
            "phase": phase,
            "seconds": self.clock(),
            "settings": sample["settings"],
            "reasons": reasons,
        }
        self.report["samples"].append(summary)
        self._save()
        return summary

    def disable(self):
        self.report["image"] = {
            key: (self._read("shell", "getprop", prop) or "").strip()
            for key, prop in (
                ("fingerprint", "ro.build.fingerprint"),
                ("sdk", "ro.build.version.sdk"),
                ("abi", "ro.product.cpu.abi"),
                ("incremental", "ro.build.version.incremental"),
            )
        }
        self.snapshot("initial")
        if (
            self.report["image"]["sdk"] != "34"
            or self.report["image"]["abi"] != "x86_64"
            or not self.report["image"]["fingerprint"]
        ):
            raise ValueError("Radio probe requires identified API 34 image")
        mutations = [
            self._read("shell", *parts)
            for parts in (
                ("cmd", "connectivity", "airplane-mode", "enable"),
                ("svc", "wifi", "disable"),
                ("svc", "data", "disable"),
            )
        ]
        deadline = self.clock() + SETTLE_SECONDS
        self.report["settleDeadlineSeconds"] = deadline
        self._save()
        previous = None
        while self.clock() < deadline:
            sample = self.snapshot("settling", deadline)
            if any(value is None for value in mutations):
                raise ValueError("Radio disable command failed; inspect network.json")
            if not sample["reasons"] and self.clock() < deadline:
                if (
                    previous is not None
                    and sample["seconds"] - previous >= SAMPLE_INTERVAL_SECONDS
                ):
                    self.report["beforeVerified"] = True
                    self._save()
                    return sample
                previous = sample["seconds"]
            else:
                previous = None
            self.sleep(min(SAMPLE_INTERVAL_SECONDS, max(0, deadline - self.clock())))
        raise ValueError(
            "Emulator offline state did not stabilize; inspect network.json"
        )

    def verify_after(self):
        sample = self.snapshot("after-instrumentation")
        if sample["reasons"]:
            raise ValueError(
                "Offline state lost during instrumentation; inspect network.json"
            )
        self.report["afterVerified"] = True
        self._save()
        return sample

    def diagnostics(self):
        # These failures are recorded, never allowed to mask the original test failure.
        for parts in (
            ("shell", "ip", "-o", "link"),
            ("shell", "ip", "-o", "address"),
            ("logcat", "-d", "-t", "2000"),
        ):
            self._read(*parts)
