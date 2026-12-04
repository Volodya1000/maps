# Synthetic indexed-search acceptance (review before execution)

This harness has **not completed positive Android search verification**. It never changes the
application at `a6072d6e9e7e43b3c2d53463195e53643eb3ec49` (#79), #82 or main.
The workflow checks out that full app SHA separately and builds its normal
`MainActivity`, composition root, map, production SQLite reader and route planner.
Only this fixture build includes `SearchInstrumentation.cs` through an external
MSBuild target; that target rejects the production application identity. It uses
the repository's unchanged analyzer configuration for the external source file.

`fixture.osm` is ordinary invented test data near (1°, 1°), with a mapped town,
road and building address: `Fixtureville Birch Street 8A`, source `way/20`.
`prepare.py` invokes the pinned production importer without `--download`. It
requires a clean app checkout, checks SQLite integrity/capability and records the
database hash. It adds only a test contract asset; the existing package format,
licenses and app attribution are unchanged. The raw database is 45,056 bytes in
the local preparation. The locally signed APK is 70,055,770 bytes: the standard
locked build retains all four ABIs. A single-RID restore was rejected by the
existing locks (NU1004); no lockfiles or production packaging were changed. The
normal locked restore was restored afterward. No real location is prescribed.

The dedicated ID is `by.cablerouteplanner.fixture.search79`. The APK is signed
with an ephemeral test key, never a release key. The runner refuses physical
serials and non-emulators; its only package mutation is reinstalling that exact
fixture ID. It checks APK signature, app ID, absence of INTERNET permission,
bundled SQLite integrity/index capability, and disabled emulator radios before
starting instrumentation. Location permission is neither requested nor granted.

The probe launches the real Android activity, waits for the actual attached map,
checks the installed runtime database hash and index, seeds two real waypoints
and calculates a real route. It opens the real bound search button, changes the
bound query TextBox, and executes the actual result button command. It requires
the known mapped result, changed camera, geometry/marker highlight and containment
in the final tall viewport. It compares complete waypoint/route snapshots before
and after, including identities, all route geometry and selected route. Without
GPS, distance must remain hidden. It returns a PNG captured before the activity
is closed, plus a structured proof. This exercises device entry point and bound
controls; **it is not touch hit-testing, physical-phone or country acceptance**.

The runner rejects startup-only/mismatched proofs and non-success instrumentation
codes. Success evidence includes signed APK byte count/SHA-256, signing certificate,
source SHA, installed DB SHA/capabilities, emulator Android/ABI, query time including
UI/debounce, route/waypoint hashes, final camera, PNG and its hash. An x86_64
emulator success would not explain or resolve the owner's #78 phone failure.
There are no country downloads, retries or public releases in this route. CI
uploads evidence only, not APKs or signing keys.

## Review gate and exact next action

The approved harness ran in CI; [run 47334375105](https://github.com/Volodya1000/maps/actions/runs/47334375105) stopped at the radio gate before instrumentation.
The current radio diagnostic delta has not been pushed or dispatched. Review it first, including
`Fixture.targets`, the full instrumentation and both permission/identity checks.
The explicit boolean `android_search_fixture` is a manual-only mode in the
already registered `ci.yml`; it runs a separate acceptance job. In that mode the
ordinary jobs are not selected. All normal push/PR gates are unchanged; this
mode must never be cited as green #79 CI, and its output says
`productionAcceptance: false`. It is independent of #82's correctness review.

After separate review, finish ordinary applicable checks and commit/push the
isolated branch (no PR-open event is needed just to dispatch the registered
workflow). Pin and verify its remote SHA, then dispatch **once**:

```sh
gh workflow run ci.yml --repo Volodya1000/maps \
  --ref codex/android-search-fixture-20261204 -f android_search_fixture=true
```

Verify the run's exact harness SHA and pinned application SHA. Read `proof.json`
and `selected-address.png` from `indexed-search-fixture-evidence`; a skipped,
failed or missing probe is NOT VERIFIED. If GitHub rejects branch-only new inputs,
stop and review the minimal registration change separately; do not fall back to a
country workflow or alter #79. Do not ask the owner to install another APK.

For local **reviewed** execution with a clean pinned app checkout and an already
running authorized emulator, use the same commands as the workflow: create a
temporary key; set `ANDROID_SIGNING_KEYSTORE`, `ANDROID_HOME`, JDK/.NET paths;
run `python -m tools.AndroidSearchFixture.build --app <checkout> --output <empty>`
and `python -m tools.AndroidSearchFixture.run --apk <empty>/fixture.apk --output
<new-empty-evidence-directory>`. Build artifacts stay outside Git.

## Local checks

```sh
uv run --locked python -m unittest discover -s tests/tooling -p test_android_search_fixture.py
uv run --locked python tools/check.py lint
```

There is no emulator/system image in this workspace. Local compilation and host
SQLite search are preparation evidence only; no positive Android search,
installed-runtime index, focus screenshot or physical-device result is claimed.

## Radio evidence gate (local review delta)

Baseline: `79c8f8f287be5afd46180ddecfca37c111dbe3cd`; pinned application and
`SearchInstrumentation.cs` remain unchanged. The previous run did not retain the
three settings values or operational dumps at the failure, so its cause is
unknown. Persisted Wi-Fi state and asynchronous shutdown are hypotheses only.

`radio.py` records the image fingerprint, SDK/ABI/incremental build, initial
settings and actual service states, then runs the same three disable commands
once. It writes every command, UTC time, monotonic start/duration, exit/error and
partial output to `network.json` after each command. The installed host system
image's `source.properties` is preserved when available. Initial observations
and every settling sample remain in the report, including failed attempts.

The gate requires two complete, successful offline samples at least one second
apart within a 30-second settling deadline. Every adb query has a five-second
maximum, shortened to the remaining settling budget; sleep also shares that
budget. Image/initial observations, the three mutation commands and final
failure diagnostics have their own five-second per-command bounds outside the
settling window. No command is repeatedly used to force a transition.

Passing requires all of these together:

- Airplane setting 1, mobile-data setting 0 and persisted Wi-Fi setting 0 or 3.
  None of those values is accepted as operational proof on its own.
- Actual `dumpsys wifi` state **disabled**, plus disabled shell Wi-Fi status.
  Disabling/enabling, contradictory, missing or unrecognized text fails closed.
- Every reported phone slot's data state disconnected (0), and radio power off
  (0). Historical telephony logs are excluded from the current-state section.
- ConnectivityService reports no default network and an explicitly empty current
  network section. Non-default networks also block acceptance.
- Successful IPv4 and IPv6 route dumps across **all** tables have no forwarding
  route except explicitly recognized loopback entries: loopback destination,
  mandatory `dev lo`, and completely consumed, unique known attribute/value pairs.
  Local/broadcast types alone grant no exemption; even non-forwarding types are
  rejected unless they match the supported loopback forms. No exemption is based on interface names such as
  `eth0`, `veth0`, `tun0` or `rmnet*`. Link/address dumps and logcat are collected
  in `finally`; failed diagnostic commands are recorded without masking the
  original gate/probe error. No DNS, ping, HTTP or other packet probe is sent.

The exact address, runtime database hash/index, focus/highlight, screenshot and
unchanged route/waypoints still pass through the original `validate_proof` and
unchanged instrumentation. Radio/network state is checked again after the probe;
network recovery prevents writing a successful `proof.json`.

Source contracts consulted (no upstream implementation copied):
[Android 14 ActiveModeWarden](https://android.googlesource.com/platform/packages/modules/Wifi/+/refs/heads/android14-release/service/java/com/android/server/wifi/ActiveModeWarden.java),
observed blob `ef410993bb15a1c37cc24a2e6ae8f9b0bd609771`, distinguishes transient
Wi-Fi states; [WifiShellCommand](https://android.googlesource.com/platform/packages/modules/Wifi/+/refs/heads/android14-release/service/java/com/android/server/wifi/WifiShellCommand.java),
blob `ad50e0a6d80a5dfc965e0fc7d9aec3990efbabdd`, has a less specific binary status.
[TelephonyManager](https://android.googlesource.com/platform/frameworks/base/+/b1f54cf1071a50c53f7a0f5c862bc56915c5f4f6/telephony/java/android/telephony/TelephonyManager.java)
defines the off/disconnected constants.
[ConnectivityService dump](https://android.googlesource.com/platform/packages/modules/Connectivity/+/refs/heads/main/service/src/com/android/server/ConnectivityService.java),
observed blob `c870edc94f59c1e722b478dab9aa138c0df17ddf`, documents the textual
network sections; that source is not a claim of compatibility with the CI image.

Local tests use clearly synthetic dumps, not captured emulator evidence. Against
old settings-only admission, the first eight tests produced 20 failing subcases;
all 19 focused tests pass with the revised gate. They include unfinished shutdown,
active default/non-default/virtual networks, multiple phone slots, missing or
truncated evidence, delayed stable observations, an exhausted shared deadline,
command failures, preserved timeout output and network recovery after the probe.

There is no emulator binary or API-34 system image installed locally. An initial
`adb devices` attempt could not start its daemon because the default Android home
was read-only; no radio mutation or APK install was attempted. Direct retrieval
of tagged AOSP sources was also blocked by the local network (403); indexed
public source views supported design only. No artifact access was bypassed.
Consequently no real radio-only check or new signed build/run was performed.
The strict text contracts and treatment of emulator management routes still need
verification against the exact image after independent review. Unknown formats
or persistent forwarding management routes remain a diagnostic failure, never
an implicit exemption or evidence of offline acceptance.

### Route admission review correction

Review of blob `f1baf546309b9a1a2bbf5c398391ab7001d1fc43` reproduced three
false admissions: a broadcast route on `eth0`, a loopback address followed by an
unknown suffix, and a truncated `dev` attribute. Each failed its new negative
control at BOTH the complete pre-instrumentation and post-instrumentation gates
before correction (six failures, 18 discovered tests). The fixed gate rejects
all three and preserves their exact raw output in `network.json`; no settling,
command trace, application, instrumentation or workflow behavior is changed.

The narrow route recognizer accepts empty dumps or lines with an implicit
unicast, `local`, or IPv4 host `broadcast` type, a loopback destination, and one
mandatory `dev lo` attribute. Optional attributes are recognized explicitly:
`table local|255`, `proto kernel|2`, `scope host|link|254|253`, a same-family
loopback `src`, a decimal uint32 `metric`, and IPv6-only `pref low|medium|high`.
Attribute order may vary; duplicates, unknown keys/values, missing values and
unconsumed tokens fail closed. `unreachable`, `throw`, `prohibit` and `blackhole`
are not automatically exempt. This is a deliberately limited set, not a general
route parser; unrecognized valid forms still require review before admission.

Positive full-gate controls include ordinary loopback IPv4 local/broadcast and
IPv6 routes. This real format variant was observed with **local Linux host**
`ip utility, iproute2-6.15.0, libbpf 1.5.0`, using `ip -4 route show table all`
and `ip -6 route show table all` (only loopback rows retained):

```text
local 127.0.0.0/8 dev lo table local proto kernel scope host src 127.0.0.1
local 127.0.0.1 dev lo table local proto kernel scope host src 127.0.0.1
broadcast 127.255.255.255 dev lo table local proto kernel scope link src 127.0.0.1
local ::1 dev lo table local proto kernel metric 0 pref medium
```

These route strings support the host-iproute2 positive fixture. All other mocked
radio responses remain synthetic, and none of these are CI/emulator dumps.
The sparse route control remains explicitly synthetic. No Android image or new
CI run was used, so compatibility with the exact Android image is still unverified.
