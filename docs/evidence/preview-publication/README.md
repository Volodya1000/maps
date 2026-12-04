# Regional preview publication

Base: current main `8cf77fd75f8253858acbe6bdc3621390a4313eb5`. This isolated fix contains no search/routing changes and is linked to draft #79; #79 remains at `a6072d6e9e7e43b3c2d53463195e53643eb3ec49`.

## Diagnosis

Authorized second-attempt Linux job144649081242 in #79 run47214692325 checked merge tree `0efa83e398ff28806a1073316efe0b52e036e84d` (a6072d6 into unchanged main8cf77fd). It failed only `RotatedRegionalMosaicKeepsCentreDetailedAndReusesABoundedSetOfImages`: expected6, actual11 at MapPreviewTests.cs:70;1143/1144 tests passed. Parent reported the first attempt failed `RegionalOverviewReachesScreenWhileDetailIsStillLoading`: expected2, actual3. No CI rerun was requested here. Windows/data/quality/terrain passed; Android skipped.

Both original tests, OfflineRasterLayer and RegionalPreviewProvider are byte-identical on #79 and main. Seven original preview tests passed one local main baseline run; that alone does not classify a flake or prove the UI correct.

Pinned Mapsui4.1.9 source: commit [54156cf63af82d102c9a877aca4d7af547e0338a](https://github.com/Mapsui/Mapsui/tree/54156cf63af82d102c9a877aca4d7af547e0338a). Its [FeatureFetchDispatcher](https://github.com/Mapsui/Mapsui/blob/54156cf63af82d102c9a877aca4d7af547e0338a/Mapsui/Fetcher/FeatureFetchDispatcher.cs) finishes worker responses by separately clearing and repopulating a ConcurrentStack. Completion does not reject an older viewport response. [Layer.GetFeatures](https://github.com/Mapsui/Mapsui/blob/54156cf63af82d102c9a877aca4d7af547e0338a/Mapsui/Layers/Layer.cs) returns that stack's current contents. An overlap can expose old/mixed pages; concurrent clear/push can also duplicate a response. The two reported CI counts are consistent with this race, but their exact interleaving was not captured locally.

## Deterministic product regression

`LateRegionalOverviewCannotReplaceTheNewerViewportPage` drives the real Mapsui/Avalonia control, repository interface, preview provider, raster layer and Skia renderer. Task gates hold an old western response, complete the newer eastern response, then release the old response. Detail remains pending. The current center must stay SteelBlue regional detail; the ForestGreen country backdrop is insufficient after a valid newer page was shown.

On unchanged main plus this test: **RED**, expected `#ff4682b4`, actual `#ff228b22`. No sleeps/retries/private-cache inspection. This is a visible product regression, independently of the original cache-count assertions.

Correction: the provider publishes one immutable dictionary/page, with serialized identity reuse and a monotonically increasing request generation. Older completions do not publish. OfflineRasterLayer selects the visible regional images from that atomic page, rather than Mapsui's worker-populated cache. Mapsui still drives the existing asynchronous fetch/notification path. Explicit cache clear also clears the published page and invalidates already-started responses; the regression sequence verifies the country backdrop remains. Last-page retention, country coverage,31-image regional cap, rotation clipping, cancellation/lifetime and terrain/routing behavior remain unchanged.

[Source-bound paired results](results.json) repeat the exact final test on unchanged main (1 executed /1 assertion failure) and corrected sources (30 focused /30 passed), with protected source/test hashes. After correction: all **8 preview tests PASS**, including the new pixel regression and every original pixel/count/rotation/cache-identity/disposal assertion unchanged. This is not a claim that a repeated CI attempt was made green; independent exact-head CI remains necessary. Official Avalonia Docs MCP was unavailable; no AXAML, bindings, gestures or styles change.

## Validation and limits

The existing lint/desktop gates and Android pre-push apply. Desktop includes the full suite, coverage85% line/80% branch and Linux network audit. Actual results and exact head/CI are recorded in the PR. No gate/timeout/expectation is relaxed. No country build, merge, release or device claim.

A later small positive indexed Android acceptance can use normal CI on an integrated search head: generate a tiny synthetic package with the actual address pipeline, verify its SQLite search tables/indexes and a known fixture address with shipped Verify, then publish/sign Android with `-p:GeodataDirectory=<fixture package>` using the existing preview signing and permission checks. A fresh emulator install must exercise the UI search, select that verified result, assert focus/highlight and unchanged route state, and save screen/log evidence while offline. This needs an acceptance test beyond startup-only android_smoke.py; it does not need a country package or owner download. No such build was created on this step.
