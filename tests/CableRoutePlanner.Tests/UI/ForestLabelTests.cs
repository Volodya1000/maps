using Mapsui.Extensions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;
using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Styles;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ForestLabelTests
{
    [AvaloniaTheory]
    [InlineData(ForestLeafType.Broadleaved, "Лиственный лес")]
    [InlineData(ForestLeafType.Needleleaved, "Хвойный лес")]
    [InlineData(ForestLeafType.Mixed, "Смешанный лес")]
    [InlineData(ForestLeafType.Unknown, null)]
    [InlineData((ForestLeafType)99, null)]
    [InlineData(null, null)]
    public void SourceTypesProduceOnlyRecognizedRussianLabels(ForestLeafType? type, string? expected)
    {
        MapFeature forest = TestData.Polygon(1, TerrainKind.Forest, 0, 0, 600, 600) with
        { ForestAttributes = type is { } value ? new(value, "way/1") : null };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest, forest], default));
        string[] labels = Texts(layer.GetFeatures(new MRect(0, 0, 1, 1), 1));
        Assert.Equal(expected is null ? [] : new[] { expected }, labels);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(317)]
    public void MultipolygonLabelAndEveryRenderedPixelStayInLargestIslandOutsideHole(double rotation)
    {
        WKBReader reader = new();
        Polygon outer = (Polygon)reader.Read(TestData.Polygon(1, TerrainKind.Forest, 0, 0, 1000, 1000).Wkb);
        Polygon hole = (Polygon)reader.Read(TestData.Polygon(1, TerrainKind.Forest, 300, 300, 700, 700).Wkb);
        Polygon island = (Polygon)reader.Read(TestData.Polygon(1, TerrainKind.Forest, 1200, 0, 1400, 200).Wkb);
        Polygon ring = new(new LinearRing(outer.ExteriorRing.Coordinates), [new LinearRing(hole.ExteriorRing.Coordinates)]);
        MultiPolygon geometry = new([ring, island]);
        MapFeature forest = new(1, TerrainKind.Forest, new WKBWriter().Write(geometry), "")
        { ForestAttributes = new(ForestLeafType.Mixed, "relation/1") };
        using MapAnnotationLayer labels = new();
        labels.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest, forest], default));
        labels.CurrentRotation = () => rotation;
        IFeature label = Assert.Single(labels.GetFeatures(new MRect(0, 0, 1, 1), 1), feature => Texts([feature]).Length > 0);
        Geometry projected = new MercatorTransformer().Transform(ring);
        MPoint anchor = label.Extent!.Centroid;
        Assert.True(projected.Covers(new NetTopologySuite.Geometries.Point(anchor.X, anchor.Y)));
        Viewport viewport = new(anchor.X, anchor.Y, 1, rotation, 320, 160);
        using MemoryLayer rendered = new() { Features = [label], Style = null };
        using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport, rendered);
        int ink = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha > 0)
                {
                    ink++;
                    MPoint world = viewport.ScreenToWorld(x, y);
                    Assert.True(projected.Covers(new NetTopologySuite.Geometries.Point(world.X, world.Y)));
                }
            }
        }
        Assert.True(ink > 100);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(317)]
    public void DiagonalCoverageUsesAuthoritativeGeographicEdgesForEveryGlyphPixel(double rotation)
    {
        GeoCoverage coverage = new([new(0, 0), new(60, 10), new(0, 10), new(0, 0)]);
        DataPackageInfo package = new("synthetic-diagonal", new(0, 0, 10, 60), "test", false, "test", coverage);
        Geometry source = new WKTReader().Read("POLYGON ((4.99 29.989,5.01 29.989,5.01 30.009,4.99 30.009,4.99 29.989))");
        MapFeature forest = new(1, TerrainKind.Forest, new WKBWriter().Write(source), "")
        { ForestAttributes = new(ForestLeafType.Mixed, "synthetic/1") };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest], default, package));
        layer.CurrentRotation = () => rotation;
        IFeature label = Assert.Single(layer.GetFeatures(new MRect(0, 0, 1, 1), 1), feature => Texts([feature]).Length > 0);
        MPoint anchor = label.Extent!.Centroid;
        Viewport viewport = new(anchor.X, anchor.Y, 1, rotation, 320, 160);
        using MemoryLayer rendered = new() { Features = [label], Style = null };
        using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport, rendered);
        int ink = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha > 0)
                {
                    ink++;
                    MPoint world = viewport.ScreenToWorld(x, y);
                    (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(world.X, world.Y);
                    Assert.True(package.Contains(new(latitude, longitude)));
                    Assert.True(source.Covers(new NetTopologySuite.Geometries.Point(longitude, latitude)));
                }
            }
        }
        Assert.True(ink > 100);
    }

    [AvaloniaFact]
    public void ZoomRestoresFittingLabelsAndPanDoesNotDuplicateOrMoveTheirAnchors()
    {
        MapFeature forest = TestData.Polygon(1, TerrainKind.Forest, 0, 0, 160, 160) with
        { ForestAttributes = new(ForestLeafType.Broadleaved, "way/1") };
        MapFeature nearby = TestData.Polygon(2, TerrainKind.Forest, 140, 0, 300, 160) with
        { ForestAttributes = new(ForestLeafType.Mixed, "way/2") };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest, nearby, forest], default));
        MRect box = new(0, 0, 1, 1);
        Assert.Empty(Texts(layer.GetFeatures(box, 5))); // Both text footprints are too wide for their forests.
        IFeature[] close = layer.GetFeatures(box, 0.1).Where(feature => Texts([feature]).Length > 0).ToArray();
        Assert.Equal(2, close.Length);
        Assert.Equal(close.Select(feature => feature.Extent), layer.GetFeatures(new MRect(1, 1, 2, 2), 0.1)
            .Where(feature => Texts([feature]).Length > 0).Select(feature => feature.Extent));
        IFeature large = MapsuiMapAdapter.PrepareAnnotations([forest], default)[0];
        MPoint center = large.Extent!.Centroid;
        using MemoryLayer rendered = new() { Features = [large], Style = null };
        using SKBitmap coarse = MapAnnotationRenderingTests.Render(new Viewport(center.X, center.Y, 5.01, 0, 320, 160), rendered);
        Assert.DoesNotContain(coarse.Pixels, pixel => pixel.Alpha > 0);
        Assert.Equal(2, Texts(layer.GetFeatures(box, 0.1)).Length);
    }

    internal static string[] Texts(IEnumerable<IFeature> features) => features.SelectMany(feature =>
        feature.Styles.OfType<LabelStyle>().Where(label => label.Enabled)
            .Select(label => label.GetLabelText(feature)!)).ToArray();
}
