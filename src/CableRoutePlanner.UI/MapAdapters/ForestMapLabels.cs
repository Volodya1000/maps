using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using System.Globalization;

namespace CableRoutePlanner.UI.MapAdapters;

// Presentation only: original polygons retain holes; clipping never changes stored data.
internal static class ForestMapLabels
{
    private const int AnchorSearchDirections = 8;
    internal const string PlacementField = "forest_label_placement";
    internal sealed record Placement(double ClearanceMetres, Geometry GeographicArea, DataPackageInfo? Package)
    {
        internal bool CoversFootprint(MPoint anchor, double radiusMetres)
        {
            (double west, double south) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X - radiusMetres, anchor.Y - radiusMetres);
            (double east, double north) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X + radiusMetres, anchor.Y + radiusMetres);
            // Mercator is monotonic in each axis: this exact inverse rectangle
            // contains the whole rotated glyph footprint, even on sloping edges.
            return GeographicArea.Covers(GeographicArea.Factory.ToGeometry(new Envelope(west, east, south, north)));
        }
    }

    internal static IEnumerable<IFeature> Prepare(IEnumerable<MapFeature> features, DataPackageInfo? package,
        CancellationToken cancellationToken)
    {
        WKBReader reader = new();
        MercatorTransformer transform = new();
        Geometry? geographicCoverage = package is null ? null : CoverageGeometry(package);
        Geometry? coverage = geographicCoverage is null ? null : transform.Transform(geographicCoverage);
        foreach (MapFeature feature in features.Where(feature => feature.Kind == TerrainKind.Forest))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? text = feature.ForestAttributes?.LeafType switch
            {
                ForestLeafType.Broadleaved => "Лиственный лес",
                ForestLeafType.Needleleaved => "Хвойный лес",
                ForestLeafType.Mixed => "Смешанный лес",
                _ => null
            };
            if (text is null)
            {
                continue;
            }
            Geometry source = reader.Read(feature.Wkb);
            if (source is not (Polygon or MultiPolygon))
            {
                continue;
            }
            Geometry geometry = transform.Transform(source);
            Geometry geographicArea = geographicCoverage is null ? source : source.Intersection(geographicCoverage);
            Geometry clipped = coverage is null ? geometry
                : transform.Transform(geographicArea).Intersection(geometry).Intersection(coverage);
            // One stable anchor per source forest, on its largest covered polygon.
            Polygon? area = Enumerable.Range(0, clipped.NumGeometries).Select(clipped.GetGeometryN)
                .OfType<Polygon>().OrderByDescending(polygon => polygon.Area).FirstOrDefault();
            if (area is null || area.IsEmpty)
            {
                continue;
            }
            (Point anchor, double clearance) = RefineAnchor(area, geographicArea);
            (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X, anchor.Y);
            if (package is not null && !package.Contains(new(latitude, longitude)))
            {
                continue;
            }
            GeometryFeature label = new(anchor);
            label[MapAnnotationLayer.LabelKeyField] = $"forest/{feature.Id.ToString(CultureInfo.InvariantCulture)}";
            label[PlacementField] = new Placement(clearance, geographicArea, package);
            label.Styles.Add(MapsuiStyleFactory.MapLabel(text, new Color(57, 90, 48),
                new Brush(new Color(255, 255, 255, 160)), new Offset(0, 0), MapsuiStyleFactory.CrossingSymbolMaxResolution));
            yield return label;
        }
    }

    private static (Point Anchor, double Clearance) RefineAnchor(Polygon area, Geometry geographicArea)
    {
        Point original = area.InteriorPoint;
        Geometry boundary = area.Boundary;
        double originalClearance = boundary.Distance(original);
        Point best = original;
        double bestClearance = originalClearance;
        Placement originalPlacement = new(originalClearance, geographicArea, null);
        // Search only within the original boundary clearance. This keeps the
        // anchor nearby and bounds the possible clearance gain to a factor of two.
        for (int direction = 0; direction < AnchorSearchDirections; direction++)
        {
            double angle = Math.Tau * direction / AnchorSearchDirections;
            Point candidate = new(original.X + Math.Cos(angle) * originalClearance,
                original.Y + Math.Sin(angle) * originalClearance);
            if (!area.Covers(candidate))
            {
                continue;
            }
            double clearance = boundary.Distance(candidate);
            if (clearance > bestClearance
                // Retain every previously fitting footprint at the new anchor,
                // including geographic sloping edges and holes.
                && originalPlacement.CoversFootprint(new MPoint(candidate.X, candidate.Y), originalClearance))
            {
                best = candidate;
                bestClearance = clearance;
            }
        }
        return (best, bestClearance);
    }

    private static Geometry CoverageGeometry(DataPackageInfo package)
    {
        GeoBounds bounds = package.Bounds;
        Polygon rectangle = new(new LinearRing([
            new(bounds.West, bounds.South), new(bounds.East, bounds.South), new(bounds.East, bounds.North),
            new(bounds.West, bounds.North), new(bounds.West, bounds.South)]));
        return package.Coverage is { } coverage
            ? rectangle.Intersection(new Polygon(new LinearRing(coverage.Boundary
                .Select(coordinate => new Coordinate(coordinate.Longitude, coordinate.Latitude)).ToArray())))
            : rectangle;
    }
}
