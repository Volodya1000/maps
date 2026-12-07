# Separate synthetic app functional acceptance (review before hosted execution)

Diagnostic patch base: `874e8658b894c4eb7b9dff9479bca4d60c93f269`.

A single local capability check found the saved 70,055,770-byte fixture, with its
recorded SHA-256 still matching, but no emulator executable, API-34 Google APIs
x86_64 image or `/dev/kvm`. No local emulator run, image installation, APK transfer
or distribution was attempted. The fallback is one ordinary synthetic build on
the already exercised ubuntu-22.04 hosted runner, subject to independent review.
It does not depend on any inaccessible archive or old APK.

The new manual input is `android_search_functional=true`, default false. It
selects a separate job. Both older manual flags must remain false; combinations
fail before checkout/build. Ordinary verification, strict fixture acceptance and
radio diagnostics retain their behavior when the new input is false. Diagnostic
and functional runs have distinct run/attempt concurrency groups and cannot
cancel ordinary verification. This is NOT a replacement green standard CI gate.

The job checks out the exact app SHA
`a6072d6e9e7e43b3c2d53463195e53643eb3ec49`, invokes unchanged `build.py` once,
and uses the same synthetic OSM, locked .NET/Android recipe, isolated identity,
ephemeral signing and API-34/google_apis/x86_64 emulator profile. It rebuilds a NEW
APK and reports its actual hash and signer; it never calls it the saved APK.
There is no country download/package, release, APK/key upload or artifact upload.

`functional.py` is a separate runner. Existing `run.py`, `radio.py` and their
strict predicates remain byte-identical. The C# probe's actions, assertions,
timeouts and success proof remain unchanged; cancellation now returns only a
fixed checkpoint and allowlisted exception category. No radio setting is changed
or claimed by this runner. It performs:

1. Build-receipt app/identity/hash/byte-count validation, current harness SHA and
   critical source-hash verification, then actual `apksigner verify` and merged
   APK permission/identity inspection with `aapt`. INTERNET must be absent.
2. Packaged SQLite hash/integrity, capability values, reverse index and known
   mapped house checks. The source/query must match the fixed synthetic contract.
3. Emulator/qemu/API/ABI guards, installation of only the fixed fixture identity,
   and ordinary `adb pull` of its installed base APK. Its bytes must hash to the
   verified signed input. A denied read fails; there is no root/run-as workaround.
4. No granted INTERNET or GPS location permission, then exactly the existing
   instrumentation command. A zero adb exit is not accepted as proof: the final
   result code and unique complete result fields are required.
5. Reused, unchanged `validate_proof`: exact known address, installed runtime DB
   hash/capability, tall-viewport highlight and unchanged waypoint/route snapshot.
   The unchanged C# probe also checks the actual installed reverse index, final
   screen containment, map focus and no GPS distance. PNG presence/hash is checked.

Every functional report says `strict_device_offline: not_proven`, including
success and failure. It also says physical-device, country and production
acceptance are false. A pass means this synthetic app scenario passed; it does
not establish whole-device offline state or advance the separate strict gate.

The CLI emits a newly constructed structured JSON report to stdout and
GITHUB_STEP_SUMMARY on success/failure. It includes the new APK hash/signer,
reviewed source pin, identity, verification booleans, fixed synthetic query and
source ID, runtime DB/route/screenshot hashes, and a fixed failure stage/kind.
It never prints raw adb/instrumentation output, exceptions, serials, filesystem
paths, environment values, camera coordinates or screenshot base64. Pulled APK
bytes are private temporary data and removed after the run. No result requires
access to a downloadable artifact; the automated proof is in the ordinary log
and summary. It is not a claim of human visual inspection of the screenshot.

Local tests use explicitly synthetic SQLite/ZIP payloads and mocked SDK/adb
commands; they are not signed builds or emulator evidence. Negative controls
cover wrong pin/hash/manifest, missing index/address, installed binary mismatch,
location grants, unverified devices, bad/duplicate instrumentation results,
changed routes, missing focus and public-summary scope/redaction. Before the
parser correction the new controls failed; they now pass through the original
proof validator. No hosted build, emulator or dispatch has been run for this diff.

After separate independent review, a future explicit request would select ONLY
`android_search_functional=true` on the exact reviewed ref. No dispatch is part of
this preparation. Existing whole-device offline failures remain failures.

The diagnostic patch distinguishes the first rejected finish code, missing or
duplicate proof/screenshot, invalid proof JSON/shape, original proof criterion,
and screenshot encoding/PNG signature. The unchanged `validate_proof` remains
the acceptance authority; diagnostic classification runs only after rejection.
All acceptance booleans still remain false until the entire proof passes.
On a single cancelled finish, at most 4096 characters of cancellation proof are
parsed for fixed `probe_checkpoint`/`probe_failure_category` labels. Missing,
malformed, oversized or unrecognized cancellation data becomes `unknown`.
No exception message, stack trace, offending value or raw payload is published.
These labels can locate a future refusal (for example route construction versus
waiting for search results); they do not establish its underlying cause or turn
run 47763543995 into successful acceptance. The patch has not run on Android.
