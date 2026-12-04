# Radio-only diagnostic (local review preparation)

Base: `31e997bd4d12abd360261f57ea169d531c9fa622`. Nothing has been published or
dispatched for this mode. The inaccessible previous artifact is not read again.

The new manual `ci.yml` input is `android_radio_diagnostics=true`, default false.
It selects a separate job and skips application builds through the existing job
dependency gate. Normal push/PR/default-manual verification remains selected as
before. Fixture acceptance remains a separate mode. Selecting BOTH manual modes
fails before checkout/SDK setup; it cannot build an APK. Diagnostic concurrency
is run/attempt-specific and cannot cancel another verification run.

The diagnostic job checks out harness code only, prepares Python/JDK/Android SDK
and KVM, then installs/boots `system-images;android-34;google_apis;x86_64` on
ubuntu-22.04 with the same emulator options as the existing fixture. It invokes
unchanged `RadioGate(device, output).disable()` once, with its existing default
arguments, predicates and 30-second settling budget. There is no app checkout,
.NET, signing, geodata generation, APK build/install, instrumentation, country
workflow, release, or artifact download/upload in this job.

The previous fixture pinned API/target/ABI, not the emulator binary or system
image revision. This mode repeats that profile and stable SDK channel; it cannot
claim byte-identical reproduction of an unknown previous image revision. No
missing metadata is guessed. Actual Android compatibility remains unverified.

All SDK, AVD, emulator and adb output is captured privately. Fresh gate output and
boot logs live only in a new temporary directory, deleted when the process exits
normally or through its exception boundary. No raw artifact is exported. The CLI
has no old-report input or APK argument. Public stdout and GITHUB_STEP_SUMMARY
receive only a newly constructed JSON object with:

- offline verified/unverified classification and `application_acceptance: false`;
- whitelisted airplane/Wi-Fi/mobile setting and operational state labels;
- fixed check/category labels, executable names and numeric return codes.

Addresses, interface names, SSIDs, device/build identifiers, command arguments,
raw dumps, environment values, exception strings and tokens are never copied
into that object. Unknown signals remain failure. A missing last-sample command
is marked missing, not replaced with an older successful observation. Operational
checks reuse the unchanged predicate rather than trusting an empty reason list.
Recognized categories distinguish active routes/networks, unsupported route forms,
missing current-state sections/fields, command errors and timeouts. These labels
make a future image mismatch reproducible without publishing the raw input.
Setup/boot failure also emits a fixed classification and nonzero exit code.
Standard GitHub setup metadata is outside the probe's collected data; no probe
or emulator subprocess output is streamed into the job log.

SDK install is capped at 300 seconds, AVD creation at 60, and boot observation at
300 plus bounded in-flight commands. The radio gate's own budgets are unchanged.
The job has a 15-minute outer limit. This replaces neither a search scenario nor
its offline/focus/route criteria. A diagnostic success proves no app behavior.

Local tests use synthetic service reports and mocked SDK/emulator processes only.
They check redaction, incomplete/stale/unknown evidence, fixed error categories,
one gate invocation, refusal of existing devices, private output capture and
temporary-data cleanup. No emulator, APK build or network transition was executed
locally. Repository lint/actionlint remain the ordinary configuration checks.

After independent review, the intended request would set ONLY
`android_radio_diagnostics=true` on the exact reviewed ref, with fixture mode
left false. Do not dispatch it as part of this preparation.
