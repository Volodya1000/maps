using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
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
    private const double BackgroundPaddingPixels = 3;
    private const double LabelSpacingPixels = 2;
    internal const string OrderField = "map_annotation_order";
    internal const string LabelKeyField = "map_label_key";
    internal const string SymbolKeyField = "map_symbol_key";
    internal const string SymbolRadiusPixelsField = "map_symbol_radius_pixels";
    internal const string CacheAnchorField = "map_label_cache_anchor";
    private readonly ConcurrentDictionary<string, MPoint> _anchors = new(StringComparer.Ordinal);
    private readonly Func<double>? _rotation;
    private IFeature[]? _features;

    public MapAnnotationLayer(Func<double>? rotation = null) : base("Подписи и знаки карты")
    {
        _rotation = rotation;
        Style = null;
    }

    public override IEnumerable<IFeature> GetFeatures(MRect box, double resolution) =>
        Layout(StableLabels(_features ?? base.GetFeatures(box, resolution)), resolution, _rotation?.Invoke() ?? 0);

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

    internal static IEnumerable<IFeature> Layout(IEnumerable<IFeature> features, double resolution, double rotation = 0)
    {
        List<(MPoint Center, double Radius)> occupied = [];
        List<(MPoint Center, double Radius)> occupiedSymbols = [];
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
                (MPoint center, double radius) = LabelFootprint(label, feature, viewport.WorldToScreen(anchor.X, anchor.Y));
                if (occupied.Any(other => Math.Sqrt(Math.Pow(center.X - other.Center.X, 2)
                    + Math.Pow(center.Y - other.Center.Y, 2)) < radius + other.Radius))
                {
                    continue;
                }
                occupied.Add((center, radius));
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

    private static (MPoint Center, double Radius) LabelFootprint(LabelStyle label, IFeature feature, MPoint screenAnchor)
    {
        using SKTypeface typeface = LabelStyleRenderer.CreateTypeFace(label.Font);
        using SKPaint paint = new() { Typeface = typeface, TextSize = (float)label.Font.Size };
        SKRect bounds = new();
        paint.MeasureText(label.GetLabelText(feature), ref bounds);
        double offsetX = label.Offset.IsRelative ? bounds.Width * label.Offset.X : label.Offset.X;
        double offsetY = label.Offset.IsRelative ? bounds.Height * label.Offset.Y : label.Offset.Y;
        double padding = BackgroundPaddingPixels + LabelSpacingPixels + (label.Halo?.Width ?? 0);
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
        // A circle still conservatively contains the complete text rectangle.
        return (center, Math.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight));
    }
}
