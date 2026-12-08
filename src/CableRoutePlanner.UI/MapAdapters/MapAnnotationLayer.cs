using CableRoutePlanner.Application;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Extensions;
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
    internal const string CacheAnchorField = "map_label_cache_anchor";
    private readonly ConcurrentDictionary<string, MPoint> _anchors = new(StringComparer.Ordinal);
    private IFeature[]? _features;

    internal Func<DataPackageInfo>? CurrentPackage { get; set; }
    internal Func<double>? CurrentRotation { get; set; }

    public MapAnnotationLayer() : base("Подписи и знаки карты")
    {
        Style = null;
    }

    public override IEnumerable<IFeature> GetFeatures(MRect box, double resolution)
    {
        double rotation = CurrentRotation?.Invoke() ?? 0;
        return Layout(StableLabels(_features ?? base.GetFeatures(box, resolution), resolution, rotation), resolution, rotation);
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

    internal static IEnumerable<IFeature> Layout(IEnumerable<IFeature> features, double resolution, double rotation = 0)
    {
        List<(MPoint Center, double Radius, double HalfWidth, double HalfHeight, bool Forest)> occupied = [];
        Dictionary<(string? Text, string? Family, double Size, bool Bold, bool Italic), SKRect> measurements = [];
        Viewport viewport = new(0, 0, resolution, rotation, 0, 0);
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
                (double halfWidth, double halfHeight) = placement is null ? SizePixels(label, feature, measurements)
                    : (placement.HalfWidthPixels, placement.HalfHeightPixels);
                double radius = Math.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight);
                if (occupied.Any(other =>
                {
                    if (placement is null && !other.Forest)
                    {
                        return Math.Sqrt(Math.Pow(anchor.X - other.Center.X, 2) + Math.Pow(anchor.Y - other.Center.Y, 2))
                            < (radius + other.Radius) * resolution;
                    }
                    // Forest captions use their real horizontal screen rectangle.
                    // A nearby bridge above/below it need not hide a fitting caption.
                    MPoint delta = viewport.WorldToScreen(anchor.X - other.Center.X, anchor.Y - other.Center.Y);
                    return Math.Abs(delta.X) < halfWidth + other.HalfWidth && Math.Abs(delta.Y) < halfHeight + other.HalfHeight;
                }))
                {
                    continue;
                }
                occupied.Add((anchor, radius, halfWidth, halfHeight, placement is not null));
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

    private static (double HalfWidth, double HalfHeight) SizePixels(LabelStyle label, IFeature feature,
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
        return (bounds.Width / 2 + Math.Abs(offsetX) + padding, bounds.Height / 2 + Math.Abs(offsetY) + padding);
    }
}
