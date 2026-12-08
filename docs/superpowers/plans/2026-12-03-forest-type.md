# Historical plan (superseded UI)

The owner replaced the inspection UX with default forest labels; see [current plan](2026-12-04-forest-labels.md). Data/schema decisions below remain applicable; toggle/card tasks describe the earlier revision.

# Forest type implementation plan

Goal: expose actual recognized OSM leaf type in map inspection, independently of road drafts.

The authorized scope is display-only. Store optional compact enum values (broadleaved, needleleaved, mixed) in a forest_attributes table linked to original features/source_id; declare forest_attributes_version=1 without changing base schema versions. Legacy, absent and unsupported values read as unknown. Inspect original source polygons, including holes, rather than display LOD or raster pixels. Main lacks the draft road inspection UI, so add an explicit forest inspection toggle and small card without changing ordinary waypoint taps. Existing GUI attribution and package notices remain as-is.

- [x] Add failing synthetic polygon/multipolygon and missing/unsupported importer cases; implement shared normalization/table for bounded and country converters and cache inputs.
- [x] Add reader contract tests for typed values, traceable source, v1/v2/v3 legacy, invalid declared capability; implement optional reader and Verify inspection output.
- [x] Add shared mouse/touch map UI tests for toggle, polygon/hole selection, Russian values, unknown, legacy; implement optional inspection callback and card.
- [x] Verify metadata does not alter route geometry/cost, cache keys include all converter dependencies from parallel drafts, and measure only the existing small fixture size delta.
- [ ] Run normal lint/desktop/data and available Android checks; review diff, capture synthetic phone-sized screenshots if supported, create a separate draft PR and report exact head/CI and platform limits.

Limitations: density/spacing are unavailable; neither type nor canopy produces estimates. No new datasets, country workflow dispatch, route changes or merge.
