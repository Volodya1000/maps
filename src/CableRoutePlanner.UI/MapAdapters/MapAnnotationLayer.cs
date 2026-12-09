using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.LinearReferencing;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Rendering.Skia;
using Mapsui.Styles;
using SkiaSharp;
using System.Collections.Concurrent;

namespace CableRoutePlanner.UI.MapAdapters;

// A vector layer shared by all geographic point annotations. Selection is
// evaluated at render resolution, so zooming can restore a suppressed label
// without refetching data or mutating the provider's cached features.
internal sealed class MapAnnotationLayer : Layer
{
    // Mapsui draws three pixels of background. Keep two more pixels between labels.
    internal const double LabelPaddingPixels = 5;
    internal const string OrderField = "map_annotation_order";
    internal const string LabelKeyField = "map_label_key";
    internal const string SymbolKeyField = "map_symbol_key";
    internal const string SymbolRadiusPixelsField = "map_symbol_radius_pixels";
    internal const string CacheAnchorField = "map_label_cache_anchor";
    private readonly ConcurrentDictionary<string, MPoint> _anchors = new(StringComparer.Ordinal);
    private IFeature[]? _features;

    private const string CrossingCardField = "map_crossing_card";
    private IFeature[] _conceptualFeatures = [];
    private MPoint[] _conceptualAnchors = [];
    private static readonly Lazy<int> ConceptualSymbolId = new(() =>
    {
        using Stream resource = typeof(MapAnnotationLayer).Assembly.GetManifestResourceStream(
            "CableRoutePlanner.UI.Assets.conceptual-overhead.svg")
            ?? throw new InvalidOperationException("Conceptual crossing symbol resource is missing.");
        MemoryStream bitmap = new();
        resource.CopyTo(bitmap);
        bitmap.Position = 0;
        return BitmapRegistry.Instance.Register(bitmap);
    });

    private readonly Func<Viewport>? _viewport;
    private MPoint[] _waypoints = [];

    internal double CoveredTop { get; set; }

    internal Func<DataPackageInfo>? CurrentPackage { get; set; }
    internal Func<double>? CurrentRotation { get; set; }

    public MapAnnotationLayer(Func<Viewport>? viewport = null) : base("Подписи и знаки карты")
    {
        _viewport = viewport;
        Style = null;
    }

    public override IEnumerable<IFeature> GetFeatures(MRect box, double resolution)
    {
        Viewport current = _viewport?.Invoke() ?? new Viewport { Rotation = CurrentRotation?.Invoke() ?? 0 };
        Viewport viewport = current with { Resolution = resolution };
        IEnumerable<IFeature> features = _conceptualFeatures.Concat(_features ?? base.GetFeatures(box, resolution));
        return Layout(StableLabels(features, resolution, viewport.Rotation), viewport);
    }

    internal void SetConceptualRoute(RouteAlternative? route)
    {
        _conceptualFeatures = route is { ConceptualCrossings.Count: > 0 } ? CrossingFeatures(route) : [];
        _conceptualAnchors = _conceptualFeatures.Where(feature => feature[CrossingCardField] is true)
            .Select(feature => feature.Extent!.Centroid).ToArray();
        DataHasChanged();
    }

    private static IFeature[] CrossingFeatures(RouteAlternative route)
    {
        LineString line = new(route.Geometry.Select(MapsuiMapAdapter.Project).ToArray());
        LocationIndexedLine indexed = new(line);
        List<IFeature> features = [];
        foreach (ConceptualRoadCrossing crossing in route.ConceptualCrossings!)
        {
            Coordinate location = MapsuiMapAdapter.Project(crossing.Location);
            MPoint anchor = new(location.X, location.Y);
            LineSegment segment = indexed.Project(location).GetSegment(line);
            PointFeature marker = new(anchor);
            marker[OrderField] = -1;
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Image,
                BitmapId = ConceptualSymbolId.Value,
                RotateWithMap = true,
                SymbolRotation = -segment.Angle * 180 / Math.PI
            });
            PointFeature card = new(anchor);
            card[OrderField] = -1;
            card[CrossingCardField] = true;
            card.Styles.Add(ConceptualCrossingCardSymbol.CreateStyle());
            features.Add(marker);
            features.Add(card);
        }
        return features.ToArray();
    }

    internal void SetFeatures(IFeature[] features)
    {
        _anchors.Clear();
        _features = features;
        DataHasChanged();
    }

    private IEnumerable<IFeature> StableLabels(IEnumerable<IFeature> features, double resolution, double rotation)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        HashSet<string> symbolKeys = new(StringComparer.Ordinal);
        foreach (IFeature feature in features.OrderBy(feature => feature[OrderField] is int order ? order : int.MaxValue))
        {
            if (feature[ForestMapLabels.PlacementField] is ForestMapLabels.Placement placement
                && CurrentPackage is { } current && !ReferenceEquals(current(), placement.Package))
            {
                continue;
            }
            if (feature.Extent is not { } extent)
            {
                continue;
            }
            PointFeature symbols = new(extent.Centroid)
            {
                Styles = feature.Styles.Where(style => style is not LabelStyle).ToArray()
            };
            foreach (string field in feature.Fields)
            {
                symbols[field] = feature[field];
            }
            // Overlapping fetch completions can leave repeated objects in the Mapsui cache.
            if (symbols.Styles.Count > 0 && (feature[SymbolKeyField] is not string symbolKey || symbolKeys.Add(symbolKey)))
            {
                yield return symbols;
            }
            foreach (LabelStyle label in feature.Styles.OfType<LabelStyle>())
            {
                string? key = feature[LabelKeyField] as string;
                if (key is null || !keys.Add(key))
                {
                    continue;
                }
                // An expanding/rotating fetch may return another entrance first.
                // Retain the network's original world anchor for this map session.
                MPoint anchor = feature[ForestMapLabels.PlacementField] is ForestMapLabels.Placement forest
                    ? forest.SelectAnchor(resolution, rotation)
                    : feature[CacheAnchorField] is true ? _anchors.GetOrAdd(key, extent.Centroid) : extent.Centroid;
                PointFeature point = new(anchor) { Styles = new IStyle[] { label } };
                foreach (string field in feature.Fields)
                {
                    point[field] = feature[field];
                }
                yield return point;
            }
        }
    }

    internal void SetWaypoints(IEnumerable<MPoint> points) => _waypoints = points.ToArray();

    private IEnumerable<IFeature> Layout(IEnumerable<IFeature> features, Viewport viewport)
    {
        List<(MPoint Center, double Radius)> occupiedSymbols = [];
        List<(MPoint Center, double Radius, double HalfWidth, double HalfHeight, bool Forest)> occupied = [];
        Dictionary<(string? Text, string? Family, double Size, bool Bold, bool Italic), SKRect> measurements = [];
        double resolution = viewport.Resolution;
        double rotation = viewport.Rotation;
        MRect? screen = viewport.Width > 0 && viewport.Height > 0 ? new(0, Math.Min(CoveredTop, viewport.Height), viewport.Width, viewport.Height) : null;
        List<MRect> protectedSymbols = [];
        if (_conceptualAnchors.Length > 0)
        {
            protectedSymbols.AddRange(_conceptualAnchors.Select(anchor => ConceptualCrossingCardSymbol.MastBoundsAt(
                viewport.WorldToScreen(anchor.X, anchor.Y))));
            foreach (MPoint point in _waypoints)
            {
                MPoint pin = viewport.WorldToScreen(point.X, point.Y);
                const double pinRadiusPixels = 14;
                protectedSymbols.Add(new(pin.X - pinRadiusPixels, pin.Y - pinRadiusPixels,
                    pin.X + pinRadiusPixels, pin.Y + pinRadiusPixels));
            }
        }
        Dictionary<MPoint, MPoint> column = CoveredTop > 0
            ? ConceptualCrossingCardSymbol.ArrangeColumn(_conceptualAnchors.Select(anchor =>
                viewport.WorldToScreen(anchor.X, anchor.Y)).ToArray(), screen, protectedSymbols) : [];
        foreach ((MPoint pixel, MPoint center) in column)
        {
            MPoint start = viewport.ScreenToWorld(pixel.X, pixel.Y);
            MPoint edge = ConceptualCrossingCardSymbol.LeftEdge(center);
            MPoint end = viewport.ScreenToWorld(edge.X, edge.Y);
            GeometryFeature leader = new(new LineString([new Coordinate(start.X, start.Y), new Coordinate(end.X, end.Y)]));
            leader.Styles.Add(new VectorStyle { Line = new Pen(new Color(153, 127, 171), 1) });
            yield return leader;
        }
        foreach (IFeature feature in features)
        {
            if (feature.Extent is not { } extent)
            {
                continue;
            }
            MPoint anchor = extent.Centroid;
            List<IStyle> styles = [];
            foreach (IStyle style in feature.Styles)
            {
                if (style is SymbolStyle && feature[CrossingCardField] is true)
                {
                    MPoint pixel = viewport.WorldToScreen(anchor.X, anchor.Y);
                    if (column.TryGetValue(pixel, out MPoint? cardCenter))
                    {
                        styles.Add(ConceptualCrossingCardSymbol.CreateStyle(new Offset(cardCenter.X - pixel.X, pixel.Y - cardCenter.Y)));
                    }
                    else if (ConceptualCrossingCardSymbol.Place(pixel, screen, protectedSymbols) is { } card)
                    {
                        styles.Add(card);
                    }
                    continue;
                }
                if (style is SymbolStyle symbol && feature[SymbolRadiusPixelsField] is double symbolRadius
                    && symbol.Enabled && resolution >= symbol.MinVisible && resolution <= symbol.MaxVisible)
                {
                    if (occupiedSymbols.Any(other => Math.Sqrt(Math.Pow(anchor.X - other.Center.X, 2)
                        + Math.Pow(anchor.Y - other.Center.Y, 2)) < (symbolRadius + other.Radius) * resolution))
                    {
                        continue;
                    }
                    occupiedSymbols.Add((anchor, symbolRadius));
                }
                if (style is not LabelStyle label || !label.Enabled || !label.CollisionDetection
                    || resolution < label.MinVisible || resolution > label.MaxVisible)
                {
                    styles.Add(style);
                    continue;
                }
                ForestMapLabels.Placement? placement = feature[ForestMapLabels.PlacementField] as ForestMapLabels.Placement;
                if (placement is not null && !placement.Fits(anchor, resolution, rotation))
                {
                    continue;
                }
                MPoint screenAnchor = viewport.WorldToScreen(anchor.X, anchor.Y);
                (MPoint center, double halfWidth, double halfHeight) = placement is null
                    ? LabelFootprint(label, feature, screenAnchor, measurements)
                    : (screenAnchor, placement.HalfWidthPixels, placement.HalfHeightPixels);
                if (protectedSymbols.Count > 0)
                {
                    MRect labelBounds = new(center.X - halfWidth, center.Y - halfHeight, center.X + halfWidth, center.Y + halfHeight);
                    if (protectedSymbols.Any(labelBounds.Intersects))
                    {
                        continue;
                    }
                }
                double radius = Math.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight);
                if (occupied.Any(other =>
                {
                    if (placement is null && !other.Forest)
                    {
                        return Math.Sqrt(Math.Pow(center.X - other.Center.X, 2) + Math.Pow(center.Y - other.Center.Y, 2))
                            < radius + other.Radius;
                    }
                    // Forest captions use their real horizontal screen rectangle.
                    // A nearby bridge above/below it need not hide a fitting caption.
                    return Math.Abs(center.X - other.Center.X) < halfWidth + other.HalfWidth
                        && Math.Abs(center.Y - other.Center.Y) < halfHeight + other.HalfHeight;
                }))
                {
                    continue;
                }
                occupied.Add((center, radius, halfWidth, halfHeight, placement is not null));
                styles.Add(style);
            }
            // Keep cached labels available for the next frame and zoom level.
            PointFeature copy = new(anchor) { Styles = styles };
            foreach (string field in feature.Fields)
            {
                copy[field] = feature[field];
            }
            yield return copy;
        }
    }

    private static (MPoint Center, double HalfWidth, double HalfHeight) LabelFootprint(LabelStyle label, IFeature feature, MPoint screenAnchor,
        Dictionary<(string? Text, string? Family, double Size, bool Bold, bool Italic), SKRect> measurements)
    {
        (string? Text, string? Family, double Size, bool Bold, bool Italic) key =
            (label.GetLabelText(feature), label.Font.FontFamily, label.Font.Size, label.Font.Bold, label.Font.Italic);
        if (!measurements.TryGetValue(key, out SKRect bounds))
        {
            using SKTypeface typeface = LabelStyleRenderer.CreateTypeFace(label.Font);
            using SKPaint paint = new() { Typeface = typeface, TextSize = (float)label.Font.Size };
            paint.MeasureText(key.Text, ref bounds);
            measurements.Add(key, bounds);
        }
        double offsetX = label.Offset.IsRelative ? bounds.Width * label.Offset.X : label.Offset.X;
        double offsetY = label.Offset.IsRelative ? bounds.Height * label.Offset.Y : label.Offset.Y;
        double padding = LabelPaddingPixels + (label.Halo?.Width ?? 0);
        double alignmentX = label.HorizontalAlignment switch
        {
            LabelStyle.HorizontalAlignmentEnum.Left => bounds.Width / 2,
            LabelStyle.HorizontalAlignmentEnum.Right => -bounds.Width / 2,
            _ => 0
        };
        double alignmentY = label.VerticalAlignment switch
        {
            LabelStyle.VerticalAlignmentEnum.Top => bounds.Height / 2,
            LabelStyle.VerticalAlignmentEnum.Bottom => -bounds.Height / 2,
            _ => 0
        };
        MPoint center = new(screenAnchor.X + offsetX + alignmentX, screenAnchor.Y + offsetY + alignmentY);
        double halfWidth = bounds.Width / 2 + padding;
        double halfHeight = bounds.Height / 2 + padding;
        // Test the actual screen position, including side-aligned station names.
        return (center, halfWidth, halfHeight);
    }
}
