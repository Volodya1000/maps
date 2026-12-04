# Synthetic indexed-search acceptance (review before execution)

This harness is **prepared locally, not device-verified**. It never changes the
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

No modified workflow has been run. Review the local patch first, including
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
