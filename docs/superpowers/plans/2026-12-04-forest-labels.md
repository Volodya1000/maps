# Forest labels in draft #81

The owner's revised UI contract replaces optional inspection with default geographic labels. Reuse MapAnnotationLayer (stable keys, render-time collision suppression, horizontal text) at the existing detailed annotation scale, at most 5 projected metres per pixel. QueryMapAsync already reads original source geometry/attributes at this scale (display LOD begins above 10), so no persistence or route changes are needed.

Clip each recognized forest polygon to the package bounds and coverage mask for presentation only. Use the largest resulting polygon's interior point, retaining holes. Measure its distance to the boundary; hide text unless its conservative rotation-independent screen footprint fits inside. Keep a single stable source-id key, with lower priority than existing settlement/crossing labels. Unknown, unsupported and legacy values emit nothing. Recheck package identity after asynchronous reading and at render time, including already queued/cached results.

- [x] RED: three known source types fail before implementation; unknown partitions pass.
- [x] Remove only forest checkbox/card, VM state and interception API; keep ordinary AddMode/gestures.
- [x] Test source/multipolygon placement, holes, actual glyph pixels at rotations, scales, deduplication, mouse/touch default UX, legacy SQLite and coverage/package-switch races.
- [x] Create four-square synthetic SQLite demo and capture actual default MapView at phone/desktop sizes.
- [ ] Run normal gates, independent review, signed small demo APK, push existing draft and verify exact-head CI.

No national builds, new real map examples, density/spacing guesses, routing or attribution changes, or merge. Android device/emulator and Windows GUI claims require execution on those platforms; Linux headless captures prove only the shared view/renderer.
