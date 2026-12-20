# Full Belarus canopy implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Full Belarus downloads include measured forest canopy by default.
**Architecture:** Reuse national CHMv2 preparation in the shared data job; validate
the reconstructed final database for Android and Windows.
**Tech Stack:** GitHub Actions, Python standard library, existing CHMv2 preparation.
**Spec:** docs/superpowers/specs/2026-12-20-full-belarus-canopy-design.md

## Global Constraints

Default include_forest=true; explicit false retains ordinary OSM. Preserve exact
source selection, signatures, licenses, elevations and all existing quality gates.

## Review Focus

Missing canopy despite valid country map; incomplete source inventory; misleading
metadata without actual tables; disabled mode; disk exhaustion with a 4 GB APK.

### Task 1: Validate forest data in final packages

- [x] Add failing tests for requiring canopy in a valid ordinary APK and for
  complete, partial and empty national canopy packages.
- [x] Implement tools/verify_country_canopy.py and optional require_canopy in
  tools/check_apk_map.py and tools/verify_offline_demo.py.
- [x] Run targeted tests, then the repository lint suite. Expected: PASS.

### Task 2: Make shared national preparation include forest by default

- [x] Add include_forest=true to offline-packages and propagate to demo-packages.
- [x] Prepare CHMv2 before elevation; require it in final package checks; retain
  explicit false. Check real forest routes on the APK's extracted database.
- [x] Increase disk/time budgets using the proven forest-country settings;
  remove verified intermediate files before starting the Android emulator.
- [x] Add changelog and update ci-geodata documentation. Run normal hooks.

### Task 3: Review and deliver

- [x] Obtain an independent whole-branch review, address important findings.
- [ ] Push and open a PR; merge through normal protected-branch checks for the
  user's requested main behavior. Dispatch the default full-country workflow.
- [ ] Verify successful jobs, source SHA, canopy evidence, Android launches and
  artifact sizes. Deliver the new APK link and an absolute-path saved report.
