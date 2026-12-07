using System.Globalization;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.LinearReferencing;
using NetTopologySuite.Operation.Linemerge;
using NetTopologySuite.Operation.Union;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class CityMapAnnotations
{
    internal const double MetroSymbolMaxResolution = 20;
    internal const double MetroLabelMaxResolution = 8;
    internal const double StreetLabelMaxResolution = 4;
    // Circumscribed radius of the 24px symbol plus a small separation.
    private const double MetroSymbolRadiusPixels = 18;
    private const double MinimumStreetLengthMapUnits = 80;
    private static readonly Lazy<int> MetroBitmap = new(() =>
    {
        using Stream resource = typeof(CityMapAnnotations).Assembly
            .GetManifestResourceStream("CableRoutePlanner.UI.Assets.metro.svg")
            ?? throw new InvalidOperationException("Metro symbol is missing.");
        MemoryStream bitmap = new();
        resource.CopyTo(bitmap);
        bitmap.Position = 0;
        return BitmapRegistry.Instance.Register(bitmap);
    });

    internal static IEnumerable<IFeature> Stations(IEnumerable<MetroStation> stations)
    {
        foreach (MetroStation station in stations.DistinctBy(station => station.OsmId).OrderBy(station => station.OsmId))
        {
            Coordinate anchor = MapsuiMapAdapter.Project(station.Coordinate);
            PointFeature marker = new(new MPoint(anchor.X, anchor.Y));
            string key = "metro/" + station.OsmId.ToString(CultureInfo.InvariantCulture);
            marker[MapAnnotationLayer.SymbolKeyField] = key;
            marker[MapAnnotationLayer.SymbolRadiusPixelsField] = MetroSymbolRadiusPixels;
            marker[MapAnnotationLayer.LabelKeyField] = key;
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Image,
                BitmapId = MetroBitmap.Value,
                RotateWithMap = false,
                MaxVisible = MetroSymbolMaxResolution
            });
            marker.Styles.Add(MapsuiStyleFactory.MapLabel(station.Name, new Color(112, 22, 33),
                new Brush(new Color(255, 255, 255, 220)), new Offset(0, 23), MetroLabelMaxResolution));
            yield return marker;
        }
    }

    internal static IEnumerable<IFeature> Streets(IEnumerable<MapFeature> features, CancellationToken cancellationToken, MRect? extent = null)
    {
        WKBReader reader = new();
        MercatorTransformer transform = new();
        Geometry? clip = extent is null ? null : new GeometryFactory().ToGeometry(
            new Envelope(extent.MinX, extent.MaxX, extent.MinY, extent.MaxY));
        // One caption per street name in the fetched area, anchored on the
        // longest connected line. OSM often splits a street at every junction.
        foreach (IGrouping<string, MapFeature> street in features
            .Where(feature => feature.Kind == TerrainKind.Road && !string.IsNullOrWhiteSpace(feature.Name))
            .GroupBy(feature => feature.Name.Trim(), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry[] lines = street.Select(feature => transform.Transform(reader.Read(feature.Wkb)))
                .Where(geometry => geometry is LineString or MultiLineString)
                .Select(geometry => clip is null ? geometry : geometry.Intersection(clip))
                .Where(geometry => !geometry.IsEmpty).ToArray();
            if (lines.Length == 0)
            {
                continue;
            }
            LineMerger merger = new();
            merger.Add(UnaryUnionOp.Union(lines));
            LineString? line = merger.GetMergedLineStrings().OfType<LineString>().OrderByDescending(candidate => candidate.Length)
                .ThenBy(candidate => candidate.EnvelopeInternal.MinX).ThenBy(candidate => candidate.EnvelopeInternal.MinY).FirstOrDefault();
            if (line is null || line.Length < MinimumStreetLengthMapUnits)
            {
                continue;
            }
            GeometryFeature label = new(new Point(new LengthIndexedLine(line).ExtractPoint(line.Length / 2)));
            label[MapAnnotationLayer.LabelKeyField] = "street/" + street.Key;
            LabelStyle style = MapsuiStyleFactory.MapLabel(street.Key, new Color(76, 75, 70),
                new Brush(Color.Transparent), new Offset(0, 0), StreetLabelMaxResolution);
            style.Font.Size = 11;
            style.Halo = new Pen(Color.White, 2);
            label.Styles.Add(style);
            yield return label;
        }
    }
}
