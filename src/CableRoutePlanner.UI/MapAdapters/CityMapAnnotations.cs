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
    private const double MinimumStreetLengthPixels = 40;
    private const double StreetCellSizePixels = 512;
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
            LabelStyle name = MapsuiStyleFactory.MapLabel(station.Name, new Color(55, 58, 61),
                new Brush(new Color(255, 255, 255, 220)), new Offset(18, 0), MetroLabelMaxResolution);
            name.HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Left;
            name.CornerRounding = 0;
            marker.Styles.Add(name);
            yield return marker;
        }
    }

    internal static IEnumerable<IFeature> Streets(IEnumerable<MapFeature> features, CancellationToken cancellationToken,
        MRect? extent = null, double? resolution = null)
    {
        WKBReader reader = new();
        MercatorTransformer transform = new();
        double cellSize = StreetCellSize(resolution ?? 2);
        // Each fixed world cell gets one caption per street name. Fetching the
        // entire cell keeps its geometry and anchor independent of the viewport.
        // Long streets repeat as the camera moves to subsequent cells.
        foreach (IGrouping<string, MapFeature> street in features
            .Where(feature => feature.Kind == TerrainKind.Road && !string.IsNullOrWhiteSpace(feature.Name))
            .GroupBy(feature => feature.Name.Trim(), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry[] lines = street.Select(feature => transform.Transform(reader.Read(feature.Wkb)))
                .Where(geometry => geometry is LineString or MultiLineString)
                .Where(geometry => !geometry.IsEmpty).ToArray();
            if (lines.Length == 0)
            {
                continue;
            }
            Geometry network = UnaryUnionOp.Union(lines);
            Envelope area = network.EnvelopeInternal;
            if (extent is not null)
            {
                area = area.Intersection(new Envelope(extent.MinX, extent.MaxX, extent.MinY, extent.MaxY));
            }
            if (area.IsNull)
            {
                continue;
            }
            for (double x = CellStart(area.MinX, cellSize); x <= area.MaxX; x += cellSize)
            {
                for (double y = CellStart(area.MinY, cellSize); y <= area.MaxY; y += cellSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Geometry cell = network.Factory.ToGeometry(new Envelope(x, x + cellSize, y, y + cellSize));
                    LineMerger merger = new();
                    merger.Add(network.Intersection(cell));
                    LineString? line = merger.GetMergedLineStrings().OfType<LineString>().OrderByDescending(candidate => candidate.Length)
                        .ThenBy(candidate => candidate.EnvelopeInternal.MinX).ThenBy(candidate => candidate.EnvelopeInternal.MinY).FirstOrDefault();
                    if (line is null || line.Length < MinimumStreetLengthPixels * cellSize / StreetCellSizePixels)
                    {
                        continue;
                    }
                    GeometryFeature label = new(new Point(new LengthIndexedLine(line).ExtractPoint(line.Length / 2)));
                    label[MapAnnotationLayer.LabelKeyField] = string.Create(CultureInfo.InvariantCulture, $"street/{street.Key}/{cellSize}/{x}/{y}");
                    LabelStyle style = MapsuiStyleFactory.MapLabel(street.Key, new Color(76, 75, 70),
                        new Brush(new Color(255, 255, 255, 230)), new Offset(0, 0), StreetLabelMaxResolution);
                    style.Font.Size = 11;
                    style.CornerRounding = 0;
                    if (resolution.HasValue)
                    {
                        style.MinVisible = cellSize / StreetCellSizePixels;
                        style.MaxVisible = Math.Min(StreetLabelMaxResolution, Math.BitDecrement(style.MinVisible * 2));
                    }
                    label.Styles.Add(style);
                    yield return label;
                }
            }
        }
    }

    internal static MRect StreetFetchExtent(MRect extent, double resolution)
    {
        double cellSize = StreetCellSize(resolution);
        return new(CellStart(extent.MinX, cellSize), CellStart(extent.MinY, cellSize),
            CellStart(extent.MaxX, cellSize) + cellSize, CellStart(extent.MaxY, cellSize) + cellSize);
    }

    private static double StreetCellSize(double resolution)
    {
        double visibleResolution = double.IsFinite(resolution) && resolution > 0
            ? Math.Min(resolution, StreetLabelMaxResolution) : 2;
        return StreetCellSizePixels * Math.Pow(2, Math.Floor(Math.Log2(visibleResolution)));
    }

    private static double CellStart(double coordinate, double cellSize) => Math.Floor(coordinate / cellSize) * cellSize;
}
