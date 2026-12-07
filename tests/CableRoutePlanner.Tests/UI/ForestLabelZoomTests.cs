using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ForestLabelZoomTests
{
    [AvaloniaTheory]
    [InlineData(ForestLeafType.Broadleaved, "Лиственный лес")]
    [InlineData(ForestLeafType.Needleleaved, "Хвойный лес")]
    [InlineData(ForestLeafType.Mixed, "Смешанный лес")]
    public void TaperedForestKeepsItsLabelOneZoomStepOutButNotTwo(ForestLeafType type, string expected)
    {
        MapFeature source = TaperedForest(type);
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([source, source], default));
        MRect box = new(0, 0, 1, 1);
        Assert.Equal(expected, Assert.Single(ForestLabelTests.Texts(layer.GetFeatures(box, 0.3))));
        Assert.Equal(expected, Assert.Single(ForestLabelTests.Texts(layer.GetFeatures(box, 0.6))));
        Assert.Empty(ForestLabelTests.Texts(layer.GetFeatures(box, 1.2)));
        Assert.Equal(expected, Assert.Single(ForestLabelTests.Texts(layer.GetFeatures(box, 0.3))));
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(317)]
    public void EarlierLabelRemainsNearbyStableAndEveryRenderedPixelStaysInsideForest(double rotation)
    {
        MapFeature source = TaperedForest(ForestLeafType.Broadleaved);
        Geometry geometry = new MercatorTransformer().Transform(new WKBReader().Read(source.Wkb));
        NetTopologySuite.Geometries.Point original = geometry.InteriorPoint;
        double originalClearance = geometry.Boundary.Distance(original);
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([source], default));
        IFeature label = Assert.Single(layer.GetFeatures(new MRect(0, 0, 1, 1), 0.6), f => ForestLabelTests.Texts([f]).Length > 0);
        MPoint anchor = label.Extent!.Centroid;
        Assert.InRange(original.Distance(new NetTopologySuite.Geometries.Point(anchor.X, anchor.Y)), 0, originalClearance + 1e-6);
        IFeature panned = Assert.Single(layer.GetFeatures(new MRect(1, 1, 2, 2), 0.6), f => ForestLabelTests.Texts([f]).Length > 0);
        Assert.Equal(label.Extent, panned.Extent);
        Viewport viewport = new(anchor.X, anchor.Y, 0.6, rotation, 320, 160);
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
                    Assert.True(geometry.Covers(new NetTopologySuite.Geometries.Point(world.X, world.Y)));
                }
            }
        }
        Assert.True(ink > 100);
    }

    [AvaloniaFact]
    public async Task ExistingSmallPackageShowsKnownTypeAtModerateZoomAndKeepsUnknownSilent()
    {
        SqliteGeodataRepository repository = new(TestData.RealData);
        IReadOnlyList<MapFeature> sources = await repository.QueryMapAsync(repository.Info.Bounds, 0.6, default);
        Assert.Equal(ForestLeafType.Broadleaved, sources.Single(source => source.Id == 24).ForestAttributes?.LeafType);
        Assert.Null(sources.Single(source => source.Id == 180).ForestAttributes);
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations(sources, default, repository.Info));
        MRect box = new(0, 0, 1, 1);
        IFeature known = Assert.Single(layer.GetFeatures(box, 0.5971642834779323),
            feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24");
        Assert.Equal("Лиственный лес", Assert.Single(ForestLabelTests.Texts([known])));
        Assert.DoesNotContain(layer.GetFeatures(box, 0.5971642834779323),
            feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/180");
        IFeature distant = Assert.Single(layer.GetFeatures(box, 1.1943285669558645),
            feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24");
        Assert.Empty(ForestLabelTests.Texts([distant]));
    }

    internal static MapFeature TaperedForest(ForestLeafType type)
    {
        GeoCoordinate a = TestData.P(0, 0);
        GeoCoordinate b = TestData.P(400, 0);
        GeoCoordinate c = TestData.P(0, 80);
        Polygon geometry = new(new LinearRing([new(a.Longitude, a.Latitude), new(b.Longitude, b.Latitude),
            new(c.Longitude, c.Latitude), new(a.Longitude, a.Latitude)]));
        return new(1, TerrainKind.Forest, new WKBWriter().Write(geometry), "synthetic")
        { ForestAttributes = new(type, "synthetic/forest") };
    }
}
