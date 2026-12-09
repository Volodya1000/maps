using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    // The released v1/v2/v3 packages retain street names but no station nodes.
    // Ship the small, reproducible station extract from their checksum-locked
    // OSM source, just as we ship the legacy country's coverage boundary.
    private static readonly Lazy<MetroStation[]> MetroStations = new(() =>
    {
        using Stream stream = typeof(SqliteGeodataRepository).Assembly
            .GetManifestResourceStream("CableRoutePlanner.Persistence.BelarusMetro.json")
            ?? throw new InvalidOperationException("Embedded subway stations are missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("stations").EnumerateArray().Select(station =>
            new MetroStation(station.GetProperty("osm_id").GetInt64(), station.GetProperty("name").GetString()!,
                new GeoCoordinate(station.GetProperty("latitude").GetDouble(),
                    station.GetProperty("longitude").GetDouble()))).ToArray();
    });

    public Task<IReadOnlyList<MetroStation>> QueryMetroStationsAsync(
        GeoBounds bounds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MetroStation>>(MetroStations.Value
            .Where(station => bounds.Contains(station.Coordinate) && Info.Contains(station.Coordinate)).ToArray());
    }
}
