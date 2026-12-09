using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Styles;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class CityMapPanTests
{
    [AvaloniaTheory]
    [InlineData(false, 0.5)]
    [InlineData(true, 0.5)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public async Task StreetCaptionsKeepWorldPositionsAcrossPanAndReload(bool vertical, double resolution)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (-4000, -4000), (4000, 4000)) with { Name = "Длинная улица" };
        using SqliteGeodataFixture fixture = new([road], null,
            bounds: new GeoBounds(26.9, 53.9, 27.1, 54.1));
        MapAnnotationFeatureProvider provider = new(fixture.Repository);
        NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(0, 0));
        double halfSpan = resolution * 700;
        double pan = resolution * 60;
        MRect firstBox = new(center.X - halfSpan, center.Y - halfSpan, center.X + halfSpan, center.Y + halfSpan);
        MRect secondBox = new(firstBox.MinX + (vertical ? 0 : pan), firstBox.MinY + (vertical ? pan : 0),
            firstBox.MaxX + (vertical ? 0 : pan), firstBox.MaxY + (vertical ? pan : 0));
        Dictionary<string, MPoint> first = await StreetAnchors(provider, firstBox, resolution);
        Dictionary<string, MPoint> second = await StreetAnchors(provider, secondBox, resolution);
        Assert.True(first.Count >= 2, "A long street needs repeated, geographically fixed captions.");
        string[] shared = first.Keys.Intersect(second.Keys, StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(shared);
        foreach (string key in shared)
        {
            Assert.Equal(first[key], second[key]);
        }
        string visibleKey = shared.MinBy(key => Math.Abs(first[key].X - center.X) + Math.Abs(first[key].Y - center.Y))!;
        IFeature beforeCaption = Assert.Single(await provider.GetFeaturesAsync(new FetchInfo(new MSection(firstBox, resolution))),
            feature => feature[MapAnnotationLayer.LabelKeyField] as string == visibleKey);
        IFeature afterCaption = Assert.Single(await provider.GetFeaturesAsync(new FetchInfo(new MSection(secondBox, resolution))),
            feature => feature[MapAnnotationLayer.LabelKeyField] as string == visibleKey);
        using MemoryLayer beforeLayer = new() { Features = [beforeCaption], Style = null };
        using MemoryLayer afterLayer = new() { Features = [afterCaption], Style = null };
        Viewport camera = new(center.X, center.Y, resolution, 0, 640, 480);
        using SKBitmap beforePixels = MapAnnotationRenderingTests.Render(camera, beforeLayer);
        using SKBitmap afterPixels = MapAnnotationRenderingTests.Render(camera with
        {
            CenterX = center.X + (vertical ? 0 : pan),
            CenterY = center.Y + (vertical ? pan : 0)
        }, afterLayer);
        SKRectI beforeBounds = InkBounds(beforePixels);
        SKRectI afterBounds = InkBounds(afterPixels);
        Assert.Equal(vertical ? 0 : -60, afterBounds.Left - beforeBounds.Left);
        Assert.Equal(vertical ? 60 : 0, afterBounds.Top - beforeBounds.Top);
        Dictionary<string, MPoint> reloaded = await StreetAnchors(new(fixture.Repository), firstBox, resolution);
        Assert.Equal(first.OrderBy(pair => pair.Key, StringComparer.Ordinal), reloaded.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [AvaloniaFact]
    public async Task StreetAnchorDoesNotMoveWhenPanFetchesAnotherConnectedSegment()
    {
        MapFeature first = TestData.Line(1, TerrainKind.Road, (-400, 0), (0, 0)) with { Name = "Общая улица" };
        MapFeature second = TestData.Line(2, TerrainKind.Road, (0, 0), (400, 0)) with { Name = first.Name };
        using SqliteGeodataFixture fixture = new(first, second);
        MapAnnotationFeatureProvider provider = new(fixture.Repository);
        NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(0, 0));
        Dictionary<string, MPoint> before = await StreetAnchors(provider,
            new(center.X - 100, center.Y - 30, center.X - 20, center.Y + 30));
        Dictionary<string, MPoint> after = await StreetAnchors(provider,
            new(center.X - 80, center.Y - 30, center.X + 20, center.Y + 30));
        string key = Assert.Single(before).Key;
        Assert.Equal(before[key], after[key]);
    }

    [AvaloniaFact]
    public void StreetPlaqueHasSolidRectangularPixelsIncludingSpacesAndCorners()
    {
        IFeature caption = Assert.Single(CityMapAnnotations.Streets(
            [TestData.Line(1, TerrainKind.Road, (0, 0), (200, 0)) with { Name = "улица Тестовая" }], default));
        MPoint anchor = caption.Extent!.Centroid;
        using MemoryLayer layer = new() { Features = [caption], Style = null };
        using SKBitmap bitmap = MapAnnotationRenderingTests.Render(new(anchor.X, anchor.Y, 2, 0, 320, 120), layer);
        SKRectI bounds = InkBounds(bitmap);
        Assert.True(bounds.Width > 60);
        for (int y = bounds.Top + 1; y < bounds.Bottom - 1; y++)
        {
            for (int x = bounds.Left + 1; x < bounds.Right - 1; x++)
            {
                Assert.True(bitmap.GetPixel(x, y).Alpha >= 200, "The plaque must fill spaces between letters too.");
            }
        }
        SKColor corner = bitmap.GetPixel(bounds.Left + 1, bounds.Top + 1);
        Assert.True(corner.Red > 200 && corner.Green > 200 && corner.Blue > 200 && corner.Alpha >= 200);
        using MemoryStream png = new();
        bitmap.Encode(png, SKEncodedImageFormat.Png, 100);
        MapAnnotationRenderingTests.SaveEvidence("street-rectangle.png", png.ToArray());
    }

    [AvaloniaFact]
    public void MetroUsesUnboxedRedSignAndNameToItsRight()
    {
        IFeature station = Assert.Single(CityMapAnnotations.Stations([new(1, "Каменная Горка", TestData.P(0, 0))]));
        MPoint anchor = station.Extent!.Centroid;
        Viewport viewport = new(anchor.X, anchor.Y, 2, 0, 400, 160);
        using MemoryLayer sign = new() { Features = [new PointFeature(anchor) { Styles = station.Styles.OfType<SymbolStyle>().Cast<IStyle>().ToArray() }], Style = null };
        using MemoryLayer name = new() { Features = [new PointFeature(anchor) { Styles = station.Styles.OfType<LabelStyle>().Cast<IStyle>().ToArray() }], Style = null };
        using SKBitmap signPixels = MapAnnotationRenderingTests.Render(viewport, sign);
        using SKBitmap namePixels = MapAnnotationRenderingTests.Render(viewport, name);
        SKRectI signBounds = InkBounds(signPixels);
        SKRectI nameBounds = InkBounds(namePixels);
        Assert.True(nameBounds.Left > signBounds.Right + 2);
        Assert.InRange((nameBounds.Top + nameBounds.Bottom) / 2 - (signBounds.Top + signBounds.Bottom) / 2, -2, 2);
        Assert.Contains(signPixels.Pixels, pixel => pixel.Red > 180 && pixel.Green < 100 && pixel.Alpha > 200);
        Assert.Equal(0, signPixels.GetPixel(200, signBounds.Top + 2).Alpha);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void SideAlignedStationNameSuppressesTextAtItsScreenPosition(double rotation)
    {
        MetroStation station = new(1, "Каменная Горка", TestData.P(0, 0));
        IFeature metro = Assert.Single(CityMapAnnotations.Stations([station]));
        MPoint anchor = metro.Extent!.Centroid;
        // The street's world offset rotates onto the station's right-hand name.
        Viewport camera = new(anchor.X, anchor.Y, 2, rotation, 640, 480);
        PointFeature street = new(camera.ScreenToWorld(390, 240));
        street[MapAnnotationLayer.LabelKeyField] = "street/screen-collision";
        street.Styles.Add(MapsuiStyleFactory.MapLabel("Улица", Color.Black, new Brush(Color.White), new Offset(0, 0), 4));
        using MapAnnotationLayer layer = new() { CurrentRotation = () => rotation };
        layer.SetFeatures([metro, street]);
        IFeature[] laidOut = layer.GetFeatures(new MRect(anchor.X - 500, anchor.Y - 500, anchor.X + 500, anchor.Y + 500), 2).ToArray();
        Assert.Equal(station.Name, Assert.Single(laidOut.SelectMany(feature => feature.Styles.OfType<LabelStyle>()
            .Select(label => label.GetLabelText(feature)))));
    }

    [AvaloniaTheory]
    [InlineData(0.99, 1)]
    [InlineData(1.99, 2)]
    [InlineData(3.99, 4)]
    [InlineData(4, 2)]
    public async Task ZoomBoundaryDoesNotRenderCaptionsFromPreviousSpacingBand(double previousResolution, double resolution)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (-4000, 0), (4000, 0)) with { Name = "Длинная улица" };
        using SqliteGeodataFixture fixture = new([road], null,
            bounds: new GeoBounds(26.9, 53.9, 27.1, 54.1));
        MapAnnotationFeatureProvider provider = new(fixture.Repository);
        NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(0, 0));
        MRect box = new(center.X - 2000, center.Y - 100, center.X + 2000, center.Y + 100);
        IFeature[] previous = (await provider.GetFeaturesAsync(new FetchInfo(new MSection(box, previousResolution)))).ToArray();
        IFeature[] current = (await provider.GetFeaturesAsync(new FetchInfo(new MSection(box, resolution)))).ToArray();
        HashSet<string> currentKeys = current.Select(feature => feature[MapAnnotationLayer.LabelKeyField]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        using MapAnnotationLayer layer = new();
        layer.SetFeatures([.. previous, .. current]);
        List<string> renderedKeys = [];
        foreach (IFeature feature in layer.GetFeatures(box, resolution))
        {
            MPoint anchor = feature.Extent!.Centroid;
            using MemoryLayer isolated = new() { Features = [feature], Style = null };
            using SKBitmap pixels = MapAnnotationRenderingTests.Render(new(anchor.X, anchor.Y, resolution, 0, 640, 120), isolated);
            if (pixels.Pixels.Any(pixel => pixel.Alpha > 0))
            {
                renderedKeys.Add((string)feature[MapAnnotationLayer.LabelKeyField]!);
            }
        }
        Assert.NotEmpty(renderedKeys);
        Assert.All(renderedKeys, key => Assert.Contains(key, currentKeys));
    }

    private static async Task<Dictionary<string, MPoint>> StreetAnchors(MapAnnotationFeatureProvider provider, MRect box, double resolution = 2) =>
        (await provider.GetFeaturesAsync(new FetchInfo(new MSection(box, resolution))))
        .Where(feature => feature[MapAnnotationLayer.LabelKeyField] is string key && key.StartsWith("street/", StringComparison.Ordinal))
        .ToDictionary(feature => (string)feature[MapAnnotationLayer.LabelKeyField]!, feature => feature.Extent!.Centroid, StringComparer.Ordinal);

    private static SKRectI InkBounds(SKBitmap bitmap)
    {
        (int X, int Y)[] ink = Enumerable.Range(0, bitmap.Height)
            .SelectMany(y => Enumerable.Range(0, bitmap.Width).Where(x => bitmap.GetPixel(x, y).Alpha > 0).Select(x => (x, y))).ToArray();
        Assert.NotEmpty(ink);
        return new(ink.Min(pixel => pixel.X), ink.Min(pixel => pixel.Y), ink.Max(pixel => pixel.X) + 1, ink.Max(pixel => pixel.Y) + 1);
    }
}
