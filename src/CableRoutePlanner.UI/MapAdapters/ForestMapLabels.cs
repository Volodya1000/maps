using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Geometries.Prepared;
using Mapsui.Rendering.Skia;
using SkiaSharp;
using System.Globalization;

namespace CableRoutePlanner.UI.MapAdapters;

// Presentation only: original polygons retain holes; clipping never changes stored data.
internal static class ForestMapLabels
{
    private const int AnchorGridSize = 8;
    private const int AnchorRefinementSteps = 4;
    private const int FitSearchSteps = 8;
    internal const string PlacementField = "forest_label_placement";

    internal sealed record Placement(Geometry GeographicArea, Geometry ProjectedArea, DataPackageInfo? Package,
        double HalfWidthPixels, double HalfHeightPixels, MPoint DetailAnchor, MPoint OverviewAnchor)
    {
        private readonly IPreparedGeometry _prepared = PreparedGeometryFactory.Prepare(GeographicArea);
        private readonly IPreparedGeometry _projected = PreparedGeometryFactory.Prepare(ProjectedArea);

        internal bool CoversFootprint(MPoint anchor, double halfWidthMetres, double halfHeightMetres)
        {
            if (!_projected.Covers(ProjectedArea.Factory.ToGeometry(new Envelope(anchor.X - halfWidthMetres,
                anchor.X + halfWidthMetres, anchor.Y - halfHeightMetres, anchor.Y + halfHeightMetres))))
            {
                return false;
            }
            (double west, double south) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X - halfWidthMetres, anchor.Y - halfHeightMetres);
            (double east, double north) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X + halfWidthMetres, anchor.Y + halfHeightMetres);
            // Exact inverse bounding rectangle contains every rotated glyph pixel.
            return _prepared.Covers(GeographicArea.Factory.ToGeometry(new Envelope(west, east, south, north)));
        }

        internal MPoint SelectAnchor(double resolution, double rotation) =>
            Fits(DetailAnchor, resolution, rotation) ? DetailAnchor : OverviewAnchor;

        internal bool Fits(MPoint anchor, double resolution, double rotation)
        {
            double angle = rotation * Math.PI / 180;
            double cosine = Math.Abs(Math.Cos(angle));
            double sine = Math.Abs(Math.Sin(angle));
            return CoversFootprint(anchor, (cosine * HalfWidthPixels + sine * HalfHeightPixels) * resolution,
                (sine * HalfWidthPixels + cosine * HalfHeightPixels) * resolution);
        }
    }

    internal static IEnumerable<IFeature> Prepare(IEnumerable<MapFeature> features, DataPackageInfo? package,
        CancellationToken cancellationToken)
    {
        Dictionary<string, (LabelStyle Style, double HalfWidth, double HalfHeight)> captions = new(StringComparer.Ordinal);
        WKBReader reader = new();
        MercatorTransformer transform = new();
        Geometry? geographicCoverage = package is null ? null : CoverageGeometry(package);
        Geometry? coverage = geographicCoverage is null ? null : transform.Transform(geographicCoverage);
        foreach (MapFeature feature in features.Where(feature => feature.Kind is TerrainKind.Forest or TerrainKind.DenseForest or TerrainKind.OpenCanopyForest))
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
            // Keep both candidates on the source forest's largest covered polygon.
            Polygon? area = Enumerable.Range(0, clipped.NumGeometries).Select(clipped.GetGeometryN)
                .OfType<Polygon>().OrderByDescending(polygon => polygon.Area).FirstOrDefault();
            if (area is null || area.IsEmpty)
            {
                continue;
            }
            if (!captions.TryGetValue(text, out (LabelStyle Style, double HalfWidth, double HalfHeight) caption))
            {
                caption = Caption(text);
                captions.Add(text, caption);
            }
            Point detail = area.InteriorPoint;
            Placement placement = new(geographicArea, clipped, package, caption.HalfWidth, caption.HalfHeight,
                new MPoint(detail.X, detail.Y), new MPoint(detail.X, detail.Y));
            Point anchor = RefineAnchor(area, placement, cancellationToken);
            (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(anchor.X, anchor.Y);
            if (package is not null && !package.Contains(new(latitude, longitude)))
            {
                continue;
            }
            placement = placement with { OverviewAnchor = new MPoint(anchor.X, anchor.Y) };
            // Cache queries must find either stable candidate. The shared layer
            // selects one point before rendering, so this never draws a line.
            GeometryFeature label = new(new MultiPoint([detail, anchor]));
            label[MapAnnotationLayer.LabelKeyField] = $"forest/{feature.Id.ToString(CultureInfo.InvariantCulture)}";
            label[PlacementField] = placement;
            label.Styles.Add(caption.Style);
            yield return label;
        }
    }

    private static (LabelStyle Style, double HalfWidth, double HalfHeight) Caption(string text)
    {
        LabelStyle style = MapsuiStyleFactory.MapLabel(text, new Color(57, 90, 48),
            new Brush(new Color(255, 255, 255, 160)), new Offset(0, 0), MapsuiStyleFactory.CrossingSymbolMaxResolution);
        using SKTypeface typeface = LabelStyleRenderer.CreateTypeFace(style.Font);
        using SKPaint paint = new() { Typeface = typeface, TextSize = (float)style.Font.Size };
        SKRect em = new();
        paint.MeasureText("M", ref em);
        // Mapsui MaxWidth uses measured M widths. Wrap between the two words,
        // retaining the original Russian text and the readable 12px font.
        style.MaxWidth = paint.MeasureText(text[..text.IndexOf(' ', StringComparison.Ordinal)] + " ") / em.Width;
        style.WordWrap = LabelStyle.LineBreakMode.WordWrap;
        SKRect bounds = new();
        paint.MeasureText(text, ref bounds);
        // Wrapped lines include the trailing space measured by Mapsui.
        // The second baseline is one FontSpacing below the first. Include its
        // background padding (three pixels) and spacing (two pixels) on every side.
        double width = text.Split(' ').Max(word => paint.MeasureText(word + " "));
        return (style, width / 2 + MapAnnotationLayer.LabelPaddingPixels,
            (bounds.Height + paint.FontSpacing) / 2 + MapAnnotationLayer.LabelPaddingPixels);
    }

    private static Point RefineAnchor(Polygon area, Placement placement, CancellationToken cancellationToken)
    {
        Point best = area.InteriorPoint;
        double bestFit = FitResolution(best);
        Envelope envelope = area.EnvelopeInternal;
        double stepX = envelope.Width / AnchorGridSize;
        double stepY = envelope.Height / AnchorGridSize;
        // Bounded preparation-time search, independent of viewport/pan. One
        // stable overview candidate, chosen for the actual two-line rectangle.
        for (int row = 0; row < AnchorGridSize; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int column = 0; column < AnchorGridSize; column++)
            {
                Consider(new Point(envelope.MinX + (column + 0.5) * stepX, envelope.MinY + (row + 0.5) * stepY));
            }
        }
        for (int refinement = 0; refinement < AnchorRefinementSteps; refinement++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Point center = best;
            stepX /= 2;
            stepY /= 2;
            for (int row = -1; row <= 1; row++)
            {
                for (int column = -1; column <= 1; column++)
                {
                    Consider(new Point(center.X + column * stepX, center.Y + row * stepY));
                }
            }
        }
        return best;

        void Consider(Point point)
        {
            if (!area.Covers(point) || !placement.Fits(new MPoint(point.X, point.Y), bestFit, 0))
            {
                return;
            }
            double fit = FitResolution(point);
            if (fit > bestFit)
            {
                best = point;
                bestFit = fit;
            }
        }

        double FitResolution(Point point)
        {
            double lower = 0;
            double upper = MapsuiStyleFactory.CrossingSymbolMaxResolution;
            MPoint anchor = new(point.X, point.Y);
            for (int probe = 0; probe < FitSearchSteps; probe++)
            {
                double middle = (lower + upper) / 2;
                if (placement.Fits(anchor, middle, 0))
                {
                    lower = middle;
                }
                else
                {
                    upper = middle;
                }
            }
            return lower;
        }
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
