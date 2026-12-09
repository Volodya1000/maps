using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Fetcher;
using Mapsui.Styles;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class CityMapAnnotationTests
{
    private static readonly System.Text.Json.JsonSerializerOptions FixtureJson = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
    [AvaloniaFact]
    public void JoinedAndRepeatedRoadSegmentsProduceOneCaptionOnTheStreet()
    {
        MapFeature first = TestData.Line(1, TerrainKind.Road, (0, 0), (100, 0)) with { Name = "улица Тестовая" };
        MapFeature second = TestData.Line(2, TerrainKind.Road, (100, 0), (200, 0)) with { Name = first.Name };
        MapFeature railway = first with { Id = 3, Kind = TerrainKind.Railway, Name = "Железная дорога" };
        IFeature caption = Assert.Single(CityMapAnnotations.Streets([second, first, first, railway], default));
        Assert.Equal(first.Name, Assert.Single(caption.Styles.OfType<LabelStyle>()).GetLabelText(caption));
        NetTopologySuite.Geometries.Coordinate expected = MapsuiMapAdapter.Project(TestData.P(100, 0));
        Assert.Equal(expected.X, caption.Extent!.Centroid.X, 5);
        Assert.Equal(expected.Y, caption.Extent.Centroid.Y, 5);
        Assert.Empty(CityMapAnnotations.Streets([first with { Name = " " }], default));
        Assert.Empty(CityMapAnnotations.Streets([TestData.Line(4, TerrainKind.Road, (0, 0), (1, 0)) with { Name = "Короткая" }], default));
    }

    [AvaloniaFact]
    public void LongRoadCaptionStaysInItsWorldCellInsteadOfFollowingViewportCenter()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (0, 0), (10000, 0)) with { Name = "Длинная улица" };
        NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(200, 0));
        MRect visible = new(center.X - 100, center.Y - 50, center.X + 100, center.Y + 50);
        IFeature caption = Assert.Single(CityMapAnnotations.Streets([road], default, visible));
        MRect moved = new(visible.MinX + 20, visible.MinY, visible.MaxX + 20, visible.MaxY);
        IFeature afterPan = Assert.Single(CityMapAnnotations.Streets([road], default, moved));
        Assert.Equal(caption.Extent, afterPan.Extent);
        Assert.InRange(caption.Extent!.Centroid.X, center.X - 1024, center.X + 1024);
        Assert.Equal(center.Y, caption.Extent.Centroid.Y, 5);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void MetroGlyphAndCityCaptionsRemainUprightAtEveryRotation(double rotation)
    {
        MetroStation station = new(1, "Площадь Победы", TestData.P(0, 0));
        IFeature[] features = CityMapAnnotations.Stations([station, station]).ToArray();
        Assert.Single(features);
        MPoint anchor = features[0].Extent!.Centroid;
        using MemoryLayer layer = new() { Features = features, Style = null };
        Viewport viewport = new(anchor.X, anchor.Y, 2, 0, 400, 160);
        using SKBitmap reference = MapAnnotationRenderingTests.Render(viewport, layer);
        using SKBitmap rotated = MapAnnotationRenderingTests.Render(viewport with { Rotation = rotation }, layer);
        Assert.Contains(reference.Pixels, pixel => pixel.Red > 150 && pixel.Green < 100 && pixel.Alpha > 200);
        Assert.Equal(reference.Pixels, rotated.Pixels);
        IFeature street = Assert.Single(CityMapAnnotations.Streets(
            [TestData.Line(1, TerrainKind.Road, (-100, 0), (100, 0)) with { Name = "проспект Независимости" }], default));
        using MemoryLayer streets = new() { Features = [street], Style = null };
        using SKBitmap streetReference = MapAnnotationRenderingTests.Render(viewport, streets);
        using SKBitmap streetRotated = MapAnnotationRenderingTests.Render(viewport with { Rotation = rotation }, streets);
        Assert.Contains(streetReference.Pixels, pixel => pixel.Alpha > 200);
        Assert.Equal(streetReference.Pixels, streetRotated.Pixels);
    }

    [AvaloniaTheory]
    [InlineData(4, true, true, true)]
    [InlineData(4.01, false, true, true)]
    [InlineData(8, false, true, true)]
    [InlineData(8.01, false, false, true)]
    [InlineData(20, false, false, true)]
    [InlineData(20.01, false, false, false)]
    public void CityAnnotationsRespectZoomBoundariesInPixels(double resolution, bool street, bool name, bool symbol)
    {
        MetroStation station = new(1, "Площадь Победы", TestData.P(0, 0));
        IFeature metro = Assert.Single(CityMapAnnotations.Stations([station]));
        IFeature road = Assert.Single(CityMapAnnotations.Streets(
            [TestData.Line(1, TerrainKind.Road, (-100, 0), (100, 0)) with { Name = "проспект Независимости" }], default));
        Assert.Equal(street, HasInk(road, road.Styles, resolution));
        Assert.Equal(name, HasInk(metro, metro.Styles.OfType<LabelStyle>(), resolution));
        Assert.Equal(symbol, HasInk(metro, metro.Styles.OfType<SymbolStyle>(), resolution));
    }

    [AvaloniaTheory]
    [InlineData(20, 1)]
    [InlineData(1, 2)]
    [InlineData(20.01, 0)]
    public void NearbyMetroSignsSeparateOnZoomWithoutStackingAtInterchanges(double resolution, int expectedSigns)
    {
        MetroStation first = new(1, "Первая", TestData.P(0, 0));
        MetroStation second = new(2, "Вторая", TestData.P(100, 0));
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([], default, stations: [first, second]));
        IFeature[] features = layer.GetFeatures(new MRect(0, 0, 1, 1), resolution).ToArray();
        Assert.Equal(expectedSigns, features.Count(feature => feature.Styles.OfType<SymbolStyle>().Any()
            && HasInk(feature, feature.Styles.OfType<SymbolStyle>(), resolution)));
    }

    [AvaloniaFact]
    public void StationNameTakesPriorityOverCollidingStreetCaption()
    {
        MetroStation station = new(1, "Площадь Победы", TestData.P(0, 0));
        MapFeature road = TestData.Line(1, TerrainKind.Road, (-100, 0), (100, 0)) with { Name = "проспект Независимости" };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([road], default, stations: [station]));
        string?[] texts = layer.GetFeatures(new MRect(0, 0, 1, 1), 2)
            .SelectMany(feature => feature.Styles.OfType<LabelStyle>().Select(label => label.GetLabelText(feature))).ToArray();
        Assert.Equal(new[] { station.Name }, texts);
    }

    [AvaloniaTheory]
    [InlineData(2, 0)]
    [InlineData(2, 90)]
    [InlineData(4, 45)]
    [InlineData(8, 180)]
    [InlineData(16, 270)]
    public async Task RealLegacyOfflineMapLoadsMetroAndStreetOverlay(double resolution, double rotation)
    {
        MapFeature[] context = System.Text.Json.JsonSerializer.Deserialize<MapFeature[]>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "CityMap", "victory-square.json")), FixtureJson)!;
        using SqliteGeodataFixture fixture = new(context, null,
            bounds: new GeoBounds(27.55, 53.89, 27.60, 53.93), schemaVersion: 1);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, fixture.Repository.Info.Bounds, fixture.Repository);
        MetroStation station = Assert.Single(await fixture.Repository.QueryMetroStationsAsync(
            new GeoBounds(27.571, 53.906, 27.58, 53.911), default));
        NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(station.Coordinate);
        MRect extent = new(center.X - 800, center.Y - 800, center.X + 800, center.Y + 800);
        MapAnnotationLayer overlay = Assert.Single(control.Map.Layers.OfType<MapAnnotationLayer>());
        IFeature[] annotations = await MapAnnotationRenderingTests.LoadOverlayAsync(overlay,
            new FetchInfo(new MSection(extent, resolution)));
        IFeature[] stationNames = annotations.Where(feature => feature.Styles.OfType<LabelStyle>()
            .Any(label => label.GetLabelText(feature) == station.Name)).ToArray();
        if (resolution <= CityMapAnnotations.MetroLabelMaxResolution)
        {
            Assert.Single(stationNames);
        }
        Assert.Single(annotations, feature => feature.Styles.OfType<SymbolStyle>().Any()
            && feature.Extent!.Centroid.Equals(new MPoint(center.X, center.Y)));
        IFeature[] streetCaptions = annotations.Where(feature => feature[MapAnnotationLayer.LabelKeyField] is string key
            && key.StartsWith("street/", StringComparison.Ordinal) && HasInk(feature, feature.Styles, resolution)).ToArray();
        string?[] streetNames = annotations.Where(feature => feature[MapAnnotationLayer.LabelKeyField] is string key
            && key.StartsWith("street/", StringComparison.Ordinal)).SelectMany(feature => feature.Styles.OfType<LabelStyle>()
            .Where(label => label.GetLabelText(feature) != station.Name && HasInk(feature, [label], resolution))
            .Select(label => label.GetLabelText(feature))).ToArray();
        if (resolution <= CityMapAnnotations.StreetLabelMaxResolution)
        {
            Assert.NotEmpty(streetNames);
            Assert.Equal(streetCaptions.Length, streetCaptions.Select(feature => feature[MapAnnotationLayer.LabelKeyField]).Distinct().Count());
        }
        else
        {
            Assert.Empty(streetNames);
        }
        Mapsui.Tiling.Layers.TileLayer raster = Assert.Single(control.Map.Layers.OfType<Mapsui.Tiling.Layers.TileLayer>());
        Layer source = Assert.IsType<Layer>(((ISourceLayer)raster).SourceLayer);
        IFeature[] ground = (await source.DataSource!.GetFeaturesAsync(new FetchInfo(new MSection(extent, resolution)))).ToArray();
        Assert.DoesNotContain(ground, feature => feature.Styles.OfType<LabelStyle>().Any());
        using MemoryLayer terrain = new() { Features = ground, Style = null };
        using MemoryLayer labels = new() { Features = annotations, Style = null };
        using MemoryStream png = new Mapsui.Rendering.Skia.MapRenderer().RenderToBitmapStream(
            new Viewport(center.X, center.Y, resolution, rotation, 640, 480), [terrain, labels], MapsuiStyleFactory.MapBackground);
        MapAnnotationRenderingTests.SaveEvidence($"city-{resolution}-{rotation}.png", png.ToArray());
    }

    private static bool HasInk(IFeature feature, IEnumerable<IStyle> styles, double resolution)
    {
        MPoint anchor = feature.Extent!.Centroid;
        PointFeature isolated = new(anchor) { Styles = styles.ToArray() };
        using MemoryLayer layer = new() { Features = [isolated], Style = null };
        using SKBitmap bitmap = MapAnnotationRenderingTests.Render(new Viewport(anchor.X, anchor.Y, resolution, 0, 400, 160), layer);
        return bitmap.Pixels.Any(pixel => pixel.Alpha > 0);
    }
}
