using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui.Projections;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class ForestMapInspector
{
    internal static async Task<CanopySample?> ReadAsync(IGeodataRepository geodata, GeoCoordinate center,
        double resolution, CancellationToken token)
    {
        if (!geodata.Info.Contains(center))
        {
            return null;
        }
        (double x, double y) = SphericalMercator.FromLonLat(center.Longitude, center.Latitude);
        double halfStroke = MapsuiStyleFactory.TerrainLineWidth / 2 * resolution;
        (double west, double south) = SphericalMercator.ToLonLat(x - halfStroke, y - halfStroke);
        (double east, double north) = SphericalMercator.ToLonLat(x + halfStroke, y + halfStroke);
        IReadOnlyList<MapFeature> nearby = await geodata.QueryLandCoverAsync(new(west, south, east, north), token).ConfigureAwait(false);
        Point point = new(center.Longitude, center.Latitude);
        WKBReader reader = new();
        bool forest = false;
        foreach (MapFeature feature in nearby)
        {
            token.ThrowIfCancellationRequested();
            bool woodland = feature.Kind is TerrainKind.DenseForest or TerrainKind.OpenCanopyForest or TerrainKind.Forest;
            if (!woodland && feature.Kind is not (TerrainKind.Field or TerrainKind.Clearing or TerrainKind.Building
                or TerrainKind.Marsh or TerrainKind.Lake or TerrainKind.River or TerrainKind.Road))
            {
                continue;
            }
            Geometry geometry = reader.Read(feature.Wkb);
            bool hit = geometry is LineString or MultiLineString
                ? new MercatorTransformer().Transform(geometry).IsWithinDistance(new Point(x, y),
                    feature.Kind == TerrainKind.Road ? MapsuiStyleFactory.RoadWidth(resolution) * resolution / 2 : halfStroke)
                : geometry.Covers(point);
            if (hit && !woodland)
            {
                return null;
            }
            forest |= hit;
        }
        return forest ? await geodata.ReadCanopyAsync(center, token).ConfigureAwait(false) : null;
    }
}
