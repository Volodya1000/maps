# Offline city labels

Small map-only crops `desktop-overview.png` and `desktop-detail.png` were captured from the ordinary Linux Desktop entry point (`CableRoutePlanner.Desktop.dll`), using a real central Minsk slice of the checksum-verified released Belarus SQLite v2 package, with no map server. The app completed `CRP_OFFLINE_MAP_READY`; wheel zoom and panning were exercised. The crops exclude surrounding UI and retain the map pixels without retouching. The city slice and complete map are not committed.

`city-2-0.png`, `city-2-90.png` and `city-4-45.png` are repeatable 640×480 Mapsui renders through the real SQLite reader and the adapter's terrain source plus shared annotation layer, using the small sourced [fixture](../../../tests/CableRoutePlanner.Tests/Fixtures/CityMap/README.md). They show map resolutions 2 and 4 EPSG:3857 units/pixel, with 0°, 90° and 45° camera rotation. They verify the map rendering path; they are not Android device screenshots.

Reproduce the renderer captures:

```sh
UNDERPASS_EVIDENCE_DIR=artifacts/city-evidence dotnet test tests/CableRoutePlanner.Tests -c Release --filter FullyQualifiedName~CityMapAnnotationTests
```

The icons stay visible through resolution 20, with a 36px separation for nearby metro signs; zooming in restores suppressed signs. Other symbol categories retain their existing behavior. Station names through 8, and street captions through 4. Captions use the existing conservative collision layout, so some nearby streets are intentionally omitted. A single street name is captioned once per fetched area, including when OSM splits it into many segments. Long lines are clipped to the fetch area before choosing the anchor. Disconnected streets sharing a name may share one caption in that area; repeated labels along a long street are outside this first slice.

Stations are the 36 explicitly mapped operating subway nodes of the pinned OSM snapshot. Entrances receive no station-name copies; ordinary railway, tram and light rail do not acquire an M. The symbol is an original generic M. The extracted positions and names, source checksum, license and regeneration command are documented in [data/README.md](../../../data/README.md).

SQLite schemas 1, 2 and 3 are covered without schema migration; station queries respect the package's coverage and requested viewport. Street names use the package's existing `Road` name fields. No search/address index, routing rule, source attribution UI or other POI category is added.

Android verification and the downloadable APK must be read from the PR's exact-commit Actions run. This Cloud computer has no `/dev/kvm`; physical-device/pinch gesture acceptance and Windows launch are not established by the renderer tests.

`NearbyMetroSignsSeparateOnZoomWithoutStackingAtInterchanges`: on the initial feature commit `5dda738`, the exact focused test failed at resolution 20 (two signs instead of one); the correction passes at 20 (one), 1 (both restored) and 20.01 (none rendered). Selection runs in the existing annotation layout at render resolution, without removing cached stations.
