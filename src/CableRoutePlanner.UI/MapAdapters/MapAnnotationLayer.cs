using Mapsui;
using Mapsui.Layers;
using Mapsui.Rendering.Skia;
using Mapsui.Styles;
using SkiaSharp;
using System.Collections.Concurrent;
using CableRoutePlanner.Domain;
using Mapsui.Extensions;
using NetTopologySuite.Geometries;
using NetTopologySuite.LinearReferencing;

namespace CableRoutePlanner.UI.MapAdapters;

// A vector layer shared by all geographic point annotations. Selection is
// evaluated at render resolution, so zooming can restore a suppressed label
// without refetching data or mutating the provider's cached features.
internal sealed class MapAnnotationLayer : Layer
{
    private const double BackgroundPaddingPixels = 3;
    private const double LabelSpacingPixels = 2;
    internal const string OrderField = "map_annotation_order";
    internal const string LabelKeyField = "map_label_key";
    internal const string SymbolKeyField = "map_symbol_key";
    internal const string CacheAnchorField = "map_label_cache_anchor";
    private const string CollisionRadiusField = "map_annotation_collision_radius";
    private readonly ConcurrentDictionary<string, MPoint> _anchors = new(StringComparer.Ordinal);
    private IFeature[]? _features;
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

    public MapAnnotationLayer(Func<Viewport>? viewport = null) : base("Подписи и знаки карты")
    {
        _viewport = viewport;
        Style = null;
    }

    public override IEnumerable<IFeature> GetFeatures(MRect box, double resolution) =>
        Layout(StableLabels(_conceptualFeatures.Concat(_features ?? base.GetFeatures(box, resolution))), resolution);

    internal void SetConceptualRoute(RouteAlternative? route)
    {
        _conceptualFeatures = route is { ConceptualCrossings.Count: > 0 } ? CrossingFeatures(route) : [];
        _conceptualAnchors = _conceptualFeatures.Where(feature => feature[CollisionRadiusField] is double)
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
            card[CollisionRadiusField] = ConceptualCrossingCardSymbol.CollisionRadiusPixels;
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

    private IEnumerable<IFeature> StableLabels(IEnumerable<IFeature> features)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        HashSet<string> symbolKeys = new(StringComparer.Ordinal);
        foreach (IFeature feature in features.OrderBy(feature => feature[OrderField] is int order ? order : int.MaxValue))
        {
            if (feature.Extent is not { } extent)
            {
                continue;
            }
            PointFeature symbols = new(extent.Centroid)
            {
                Styles = feature.Styles.Where(style => style is not LabelStyle).ToArray()
            };
            if (feature[CollisionRadiusField] is double collisionRadius)
            {
                symbols[CollisionRadiusField] = collisionRadius;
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
                MPoint anchor = feature[CacheAnchorField] is true
                    ? _anchors.GetOrAdd(key, extent.Centroid)
                    : extent.Centroid;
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

    private IEnumerable<IFeature> Layout(IEnumerable<IFeature> features, double resolution)
    {
        Viewport viewport = (_viewport?.Invoke() ?? new Viewport()) with { Resolution = resolution };
        MRect? screen = viewport.Width > 0 && viewport.Height > 0 ? new(0, 0, viewport.Width, viewport.Height) : null;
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
        List<(MPoint Center, double Radius)> occupied = [];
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
                double? collisionRadius = style switch
                {
                    LabelStyle label when label.Enabled && label.CollisionDetection
                        && resolution >= label.MinVisible && resolution <= label.MaxVisible => RadiusPixels(label, feature),
                    SymbolStyle symbol when symbol.Enabled && feature[CollisionRadiusField] is double radius
                        && resolution >= symbol.MinVisible && resolution <= symbol.MaxVisible => radius,
                    _ => null
                };
                if (collisionRadius is not { } radiusPixels)
                {
                    styles.Add(style);
                    continue;
                }
                IStyle visible = style;
                if (style is SymbolStyle)
                {
                    MPoint pixel = viewport.WorldToScreen(anchor.X, anchor.Y);
                    SymbolStyle? placed = ConceptualCrossingCardSymbol.Place(pixel, screen, protectedSymbols);
                    if (placed is null)
                    {
                        continue;
                    }
                    visible = placed;
                }
                else if (occupied.Any(other => Math.Sqrt(Math.Pow(anchor.X - other.Center.X, 2)
                    + Math.Pow(anchor.Y - other.Center.Y, 2)) < (radiusPixels + other.Radius) * resolution))
                {
                    continue;
                }
                occupied.Add((anchor, radiusPixels));
                styles.Add(visible);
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

    private static double RadiusPixels(LabelStyle label, IFeature feature)
    {
        using SKTypeface typeface = LabelStyleRenderer.CreateTypeFace(label.Font);
        using SKPaint paint = new() { Typeface = typeface, TextSize = (float)label.Font.Size };
        SKRect bounds = new();
        paint.MeasureText(label.GetLabelText(feature), ref bounds);
        double offsetX = label.Offset.IsRelative ? bounds.Width * label.Offset.X : label.Offset.X;
        double offsetY = label.Offset.IsRelative ? bounds.Height * label.Offset.Y : label.Offset.Y;
        double padding = BackgroundPaddingPixels + LabelSpacingPixels + (label.Halo?.Width ?? 0);
        double halfWidth = bounds.Width / 2 + Math.Abs(offsetX) + padding;
        double halfHeight = bounds.Height / 2 + Math.Abs(offsetY) + padding;
        // Circumscribed circles prevent overlap at every angle without changing
        // priority as the map rotates; close labels may be hidden conservatively.
        return Math.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight);
    }
}
