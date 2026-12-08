# Offline city labels

Historical map-only crops `desktop-overview.png` and `desktop-detail.png` show the first version of PR #84, before the pan and styling correction. They were captured from the ordinary Linux Desktop entry point (`CableRoutePlanner.Desktop.dll`), using a real central Minsk slice of the checksum-verified released Belarus SQLite v2 package, with no map server. The app completed `CRP_OFFLINE_MAP_READY`; wheel zoom and panning were exercised. The city slice and complete map are not committed.

`city-2-0.png`, `city-2-90.png` and `city-4-45.png` show the corrected version: rectangular street plaques and an unboxed red metro sign with its name to the right. These are repeatable 640×480 Mapsui renders through the real SQLite reader and the adapter's terrain source plus shared annotation layer, using the small sourced [fixture](../../../tests/CableRoutePlanner.Tests/Fixtures/CityMap/README.md). They show map resolutions 2 and 4 EPSG:3857 units/pixel, with 0°, 90° and 45° camera rotation. They verify the map rendering path; they are not Android device screenshots.

Reproduce the renderer captures:

```sh
UNDERPASS_EVIDENCE_DIR="$PWD/artifacts/city-evidence" dotnet test tests/CableRoutePlanner.Tests -c Release --filter 'FullyQualifiedName~CityMapAnnotationTests|FullyQualifiedName~CityMapPanTests'
```

The icons stay visible through resolution 20, with a 36px separation for nearby metro signs; zooming in restores suppressed signs. Station names stay visible through 8, and street captions through 4. Collision layout measures the actual screen center of each label, including alignment and offset, at the live camera rotation. Some nearby captions are intentionally omitted.

Street anchors use fixed world cells rather than the changing viewport midpoint. A cell spans 512 pixels at its integer zoom level (1024 EPSG:3857 units at resolution 2); its size changes only at powers of two in resolution. The provider fetches complete cells so that fetching another OSM segment at a viewport edge cannot move an existing anchor. Segments with the same street name merge inside each cell, and the longest connected section supplies its midpoint. A long street receives repeated captions with distinct cell keys. Labels from an old zoom band do not render alongside the new band. Disconnected streets with the same name inside one cell can still share one caption. Street text remains horizontal.

### Reference and regression evidence

Reviewed OsmAnd's [TextRenderer.java](https://github.com/osmandapp/OsmAnd/blob/9284fb1670a14c70d5bdfd3854f715eccc7329e8/OsmAnd/src/net/osmand/plus/render/TextRenderer.java) (`calculatePathToRotate`, `findTextIntersection`) and its native [MapObjectsSymbolsProvider_P.cpp](https://github.com/osmandapp/OsmAnd-core/blob/ffd22a2fc49b94f284fed2d01dd70bfd35e6b13f/src/Map/MapObjectsSymbolsProvider_P.cpp#L702) (`computePinPoints`). The native provider derives repeated positions from the geographic `path31`, zoom and pixel spacing; the Java renderer handles path fitting and text intersections. This implementation adapts geographic anchoring and repetition to the existing Mapsui point-label layer using complete world cells. It does not copy OsmAnd code or introduce its renderer.

The user's Yandex screenshot informed the compact red metro sign and side-aligned neutral station name. The sign is original. The station extract has no verified line numbers or entrance numbers, so these are not invented or duplicated on underpass markers.

| Requirement | Evidence |
| --- | --- |
| Horizontal/vertical pan and repeated loading retain world positions; pixels move with the map | `StreetCaptionsKeepWorldPositionsAcrossPanAndReload` at resolutions 0.5, 2, 4, both axes |
| Another connected segment becoming visible cannot move a caption | `StreetAnchorDoesNotMoveWhenPanFetchesAnotherConnectedSegment` through real SQLite queries |
| Long streets repeat, rather than following the viewport center | `StreetCaptionsKeepWorldPositionsAcrossPanAndReload`, `LongRoadCaptionStaysInItsWorldCellInsteadOfFollowingViewportCenter` |
| Cached captions from an old spacing band do not appear at a zoom boundary | `ZoomBoundaryDoesNotRenderCaptionsFromPreviousSpacingBand` at 1, 2, 4 and when zooming back |
| A solid rectangular plaque fills spaces and corners | `StreetPlaqueHasSolidRectangularPixelsIncludingSpacesAndCorners` |
| Red metro sign, no enclosing square, station name to its right | `MetroUsesUnboxedRedSignAndNameToItsRight` |
| Side-aligned name collision follows camera rotation | `SideAlignedStationNameSuppressesTextAtItsScreenPosition` at 0°, 90°, 180°, 270° |

Before the correction, all five initial regression cases failed on `3f8a1a9`: both pan/repetition cases, segment-fetch movement (30 projected units), rectangular pixels, and metro layout. The before/after TRX files are runtime artifacts, not committed map data.

Stations are the 36 explicitly mapped operating subway nodes of the pinned OSM snapshot. Entrances receive no station-name copies; ordinary railway, tram and light rail do not acquire an M. The symbol is an original generic M. The extracted positions and names, source checksum, license and regeneration command are documented in [data/README.md](../../../data/README.md).

SQLite schemas 1, 2 and 3 are covered without schema migration; station queries respect the package's coverage and requested viewport. Street names use the package's existing `Road` name fields. No search/address index, routing rule, source attribution UI or other POI category is added.

Android verification and the downloadable APK must be read from the PR's exact-commit Actions run. This Cloud computer has no `/dev/kvm`; physical-device/pinch gesture acceptance and Windows launch are not established by the renderer tests.

`NearbyMetroSignsSeparateOnZoomWithoutStackingAtInterchanges`: on the initial feature commit `5dda738`, the exact focused test failed at resolution 20 (two signs instead of one); the correction passes at 20 (one), 1 (both restored) and 20.01 (none rendered). Selection runs in the existing annotation layout at render resolution, without removing cached stations.
