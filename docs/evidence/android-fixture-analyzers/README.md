# Nested Android fixture analyzer-config correction

Harness base: `562b08510b2f904d2c0853904530042bee2f22dd`.
Pinned application: `a6072d6e9e7e43b3c2d53463195e53643eb3ec49`.
This is a local build-only correction; no workflow has been dispatched for it.

The first hosted failure was CS8700 in [job 144744383765](https://github.com/Volodya1000/maps/actions/runs/47244569720/job/144744383765).
It reproduces with fresh detached worktrees at `<harness>` and `<harness>/app`,
matching the nested checkout used by the unchanged workflow. The actual Android
`CoreCompile` inputs contain both the discovered `<harness>/.editorconfig` and
the explicitly included `<harness>/tools/AndroidSearchFixture/../../.editorconfig`.
They resolve to the same file/directory. The other inputs are the pinned app's
root config and its generated MSBuild editorconfig.

The fix removes only the explicit include. The .NET 8 SDK discovers configs
from directories above every `Compile` item, including the external
`SearchInstrumentation.cs`. The same three unique config files remain; no
config, rule, analyzer assembly, compiler flag or source inclusion is removed.
`build.py` still checks that the harness and pinned app configs are byte-identical.
The app identity and fixture contract guards are unchanged.

## Same-layout local evidence

With .NET 8.0.427, Android platform/build tools 34 and JDK 17, run the existing
`python -m tools.AndroidSearchFixture.build --app app --output <fresh-output>`
with an ephemeral fixture key and the normal SDK/JDK environment. Both original
and corrected builds use this exact entry point, locked restore, production
synthetic-data preparation and normal signed publish. No RID, analyzer or
durability options are changed. [results.json](results.json) records the inputs.

| Probe | Result |
| --- | --- |
| `nested_original_publish` | Exit 1, CS8700; four config items, three unique files |
| `nested_fixed_publish` | Exit 0; three config items, three unique files |
| `external_source_policy_negative` | Exit 1, IDE0008 at external source line 232 |
| `restored_source_compile` | Exit 0, zero warnings/errors |

For the negative control only, the external `Require` method used
`var policyCondition = condition; if (!policyCondition)` instead of using the
parameter directly. The unchanged repository `IDE0008` policy rejected `var` as
an error. The source was then restored byte-for-byte and the same compile passed.
These controls use `dotnet build app/src/CableRoutePlanner.Android -c Release
--no-restore -t:Compile` with the same fixture identity, target import and generated
package properties used by publish. No temporary source change is in this patch.

A scratch `CustomBeforeMicrosoftCommonTargets` import used a
`BeforeTargets="CoreCompile"` target to write `@(EditorConfigFiles)` identities
and full paths, `@(Compile)`, `@(Analyzer)` and enforcement properties. It only
observes inputs; it does not change them. The compile items, analyzer assembly
list and policy properties match before/after. Neither that diagnostic import nor
raw logs, keys, APKs or generated outputs are included in the review patch.
Complete scratch evidence remains in `artifacts/analyzer-config-repro/` locally.

The pinned application working tree remains clean, and the instrumentation,
workflow, signing process and fixture data are unchanged. A successful local
signed build does not establish runtime acceptance. Independent patch review is
required before any push or replacement emulator run.
