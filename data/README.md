# Extract coverage

`belarus-coverage.json` stores the closed ring of the Geofabrik Belarus extract polygon in `[longitude, latitude]` order. It describes available extract coverage, not a surveyed or legal border. It is small package metadata, not the map database.

Source: <https://download.geofabrik.de/europe/belarus.poly>, retrieved 2026-10-29. Original `.poly` SHA-256: `426f5d237d2ac7fe48b28b3ad34b7a0949c429fd90801b3b91cf7de31df596d2`. The 369 coordinates are preserved without simplification. OpenStreetMap/Geofabrik attribution and ODbL apply, as for the existing map package; see the map notices in `samples/real-geodata-fixtures/minsk/licenses/`.

Persistence embeds this ring for existing `region_id=belarus` packages whose manifests contain only a rectangular envelope. A manifest can explicitly provide `coverage_boundary`, an array in the same format, which takes precedence. Other legacy packages retain their rectangular coverage. No runtime download or map reinstallation is required.

## Subway station extract

`belarus-metro.json` contains the 36 named operating subway station nodes from the same **belarus-261030** OSM/Geofabrik PBF pinned in `tools/GeodataPreparation/belarus.lock.json`. Source SHA-256: `4463a38a3b68819c46fd9f89fc286a8f98afec480aff48d5240222254e45ec01`. Each record preserves its OSM node ID, source coordinates, Russian name (falling back to `name`), and explicit subway classification tags. Railway stations without an explicit subway tag, entrances, halts and inactive stations are excluded. Names and coordinates are not taken from a schematic metro diagram.

Reproduce with the locked preparation environment:

```sh
uv run --locked --project tools/GeodataPreparation python tools/GeodataPreparation/export_metro.py --pbf artifacts/source/belarus.osm.pbf --output data/belarus-metro.json
```

The exporter verifies the PBF checksum before reading. OSM contributors, ODbL 1.0 and the existing package notices/licenses apply. The small extract is embedded by Persistence because released SQLite v1/v2/v3 packages omit station nodes; queries restrict it to both the requested viewport and the open package's coverage. No database schema, runtime network access or routing terrain changes are required. This is a pinned cartographic snapshot, not a live station directory; update it alongside the source lock when refreshing data. The red square M is an original generic subway symbol, not an operator logo.
