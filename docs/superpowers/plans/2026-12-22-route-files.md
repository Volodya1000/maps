# Route files implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Import and export a single portable JSON document with route inputs and optional frozen results on Windows and Android.

**Architecture:** Application owns the document contract. Persistence validates and serializes versioned JSON using the existing snapshot/elevation schema. ViewModels coordinate the shared file panel and map state; UI supplies native stream-based file pickers.

**Tech Stack:** .NET 8, System.Text.Json, Avalonia 11.3, ReactiveUI, xUnit.

**Spec:** ../specs/2026-12-22-route-files-design.md

## Global constraints

- No GPX, network loading, new repositories, diagnostic suppressions or weakened gates.
- Gas crossing preference is always enabled for imported/rebuilt routes.
- Read/validate before changing working state. Preserve full geometry, alternatives, selection and elevation.
- The example collection remains tracked in main but is not packaged or loaded automatically.

## Review focus

- Unknown versions and missing fields must fail before replacing imported or working routes.
- Frozen results must retain elevation and conceptual crossing semantics.
- Input-only documents must rebuild using document settings, independently of global settings.
- Cancelling a picker must retain current data; late calculations must not replace an opened document.
- Android storage uses streams, not presumed filesystem paths; collections must fit a narrow screen.

### Task 1: Document contract and codec

**Files:** Application/RouteDocument.cs; Persistence/JsonRouteDocumentCodec.cs; tests/Persistence/RouteDocumentTests.cs.

**Interfaces:** IRouteDocumentCodec.ReadAsync(Stream, CancellationToken), WriteAsync(Stream, RouteDocument, CancellationToken); RouteDocument.Entries hold inputs and optional results.

- [ ] Add focused tests for lossless frozen-result roundtrip, input collections, legacy catalog import, invalid members/version and forced gas preference; run to observe failure.
- [ ] Implement bounded versioned parsing and schema validation, reuse saved-result restoration, register codec in Persistence.
- [ ] Run focused tests to PASS.

### Task 2: File actions and map lifecycle

**Files:** ViewModels/Files/RouteFilesViewModel.cs; Map/MapViewModel.cs; Application/RouteCalculationService.cs; tests/ViewModels/RouteFilesTests.cs.

**Interfaces:** IRouteFileService.OpenAsync/SaveAsync supplies documents; map exposes capture/open/rebuild and shared Files panel.

- [ ] Test picker cancellation, failed import, selected collection export, frozen open without calculation and rebuild with captured options.
- [ ] Implement commands with visible errors and one operation at a time, add optional calculation options, share panel in saved-route navigation.
- [ ] Run focused tests and existing saved-route/cancellation tests.

### Task 3: Native UI and acceptance

**Files:** UI/AvaloniaRouteFileService.cs; Views/RouteFilesView.axaml; MapView.axaml; SavedRoutesView.axaml; presentation registration.

- [ ] Implement native open/save picker through IStorageFile streams and compiled bindings for the shared panel.
- [ ] Verify compiled UI, narrow layout, open/rebuild navigation, cancellation and export/import on Windows and Android.
- [ ] Keep the catalog in main, verify a fresh library stays empty until explicit import, write the user guide and changelog fragment.
- [ ] Run tools/check.py lint, desktop, android and applicable hooks; fix all available failures.
- [ ] Review branch, create draft PR with real screenshots, attach it, leave Windows application open and provide sample-file instructions.
