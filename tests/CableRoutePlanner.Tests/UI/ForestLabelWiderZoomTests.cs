using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;
using Xunit;
using Point = Avalonia.Point;

namespace CableRoutePlanner.Tests;

public sealed class ForestLabelWiderZoomTests
{
    private static readonly bool[] ExpectedVisibility = [true, true, true, false, false];
    [AvaloniaTheory]
    [InlineData(true, 390)]
    [InlineData(false, 1100)]
    public async Task SameForestRemainsVisibleThroughTwoMoreOrdinaryZoomOutSteps(bool touchInput, double width)
    {
        SqliteGeodataRepository data = new(TestData.RealData);
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(), TestData.AllowAllValidator), new MapAreaLoader(data),
            new MemorySettings(), new MemoryClipboard());
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds, data)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = 850 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            (double x, double y) = Mapsui.Projections.SphericalMercator.FromLonLat(27.489507275328325, 53.953600500002686);
            map.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), 0.5971642834779323, 0);
            MapAnnotationLayer layer = Assert.Single(map.Map.Layers.OfType<MapAnnotationLayer>());
            MRect extent = new(x - 1700, y - 1700, x + 1700, y + 1700);
            _ = await MapAnnotationRenderingTests.LoadOverlayAsync(layer, new(new MSection(extent, 0.6)));
            await HeadlessTouch.UntilAsync(() => layer.GetFeatures(extent, 0.5971642834779323)
                .Any(feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24"),
                "The source forest annotation was not loaded.");
            Button zoomOut = view.FindControl<MapOverlayControlsView>("MapOverlay")!.FindControl<Button>("ZoomOutButton")!;
            using HeadlessTouch touch = new(window);
            List<bool> visible = [];
            for (int step = 0; step <= 4; step++)
            {
                double resolution = 0.5971642834779323 * Math.Pow(2, step);
                await HeadlessTouch.UntilAsync(() => step == 4 ? map.Map.Navigator.Viewport.Resolution > 5
                    : Math.Abs(map.Map.Navigator.Viewport.Resolution - resolution) < 0.001,
                    "The ordinary zoom-out button did not reach its next map scale.");
                // Desktop reaches the existing package-fit camera limit on the
                // last click. Both viewports must reach beyond label visibility.
                if (step == 4)
                {
                    Assert.InRange(map.Map.Navigator.Viewport.Resolution, 5.001, 9.555);
                }
                // Wait for the activated real map, tile completions and layout before capturing.
                for (int frame = 0; frame < 8; frame++)
                {
                    HeadlessTouch.Present();
                    await Task.Delay(20);
                }
                IFeature[] labels = layer.GetFeatures(extent, map.Map.Navigator.Viewport.Resolution).ToArray();
                IFeature? known = labels.SingleOrDefault(feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24");
                if (known is null)
                {
                    visible.Add(false);
                }
                else
                {
                    using Mapsui.Layers.MemoryLayer isolated = new() { Features = [known], Style = null };
                    using SKBitmap rendered = MapAnnotationRenderingTests.Render(map.Map.Navigator.Viewport, isolated);
                    visible.Add(rendered.Pixels.Count(pixel => pixel.Alpha > 0) > 100);
                }
                Assert.DoesNotContain(labels, feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/180");
                if (step == 4)
                {
                    break;
                }
                Point target = await touch.TargetAsync(zoomOut);
                if (touchInput)
                {
                    touch.Send(RawPointerEventType.TouchBegin, target);
                    touch.Send(RawPointerEventType.TouchEnd, target);
                }
                else
                {
                    window.MouseDown(target, MouseButton.Left);
                    window.MouseUp(target, MouseButton.Left);
                }
            }
            Assert.Equal(ExpectedVisibility, visible);
            map.Map.Navigator.CenterOnAndZoomTo(new MPoint(x + 40, y + 30), 2.388657133911729, 0);
            await HeadlessTouch.UntilAsync(() => layer.GetFeatures(extent, 2.388657133911729)
                .Any(feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24"
                    && ForestLabelTests.Texts([feature]).Contains("Лиственный лес", StringComparer.Ordinal)),
                "The forest caption did not reload after leaving the overview scale.");
            IFeature panned = Assert.Single(layer.GetFeatures(extent, 2.388657133911729),
                feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24");
            Assert.Equal("Лиственный лес", Assert.Single(ForestLabelTests.Texts([panned])));
            map.Map.Navigator.CenterOn(new MPoint(x, y));
            await HeadlessTouch.UntilAsync(() => layer.GetFeatures(extent, 2.388657133911729)
                .Any(feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24"
                    && ForestLabelTests.Texts([feature]).Contains("Лиственный лес", StringComparer.Ordinal)),
                "The forest caption did not remain available after the return pan.");
            IFeature returned = Assert.Single(layer.GetFeatures(extent, 2.388657133911729),
                feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/24");
            Assert.Equal(panned.Extent, returned.Extent);
            Assert.Null(view.FindControl<CheckBox>("ForestInspectionToggle"));
            Assert.Empty(vm.Points);
            Assert.Empty(vm.Alternatives);
        }
        finally
        {
            window.Close();
        }
    }
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(317)]
    public async Task WiderRealCaptionNeverPaintsOutsideItsForestOrHoleWhenRotated(double rotation)
    {
        SqliteGeodataRepository data = new(TestData.RealData);
        IReadOnlyList<MapFeature> sources = await data.QueryMapAsync(data.Info.Bounds, 2.4, default);
        MapFeature forest = sources.Single(feature => feature.Id == 24);
        Geometry geographic = new WKBReader().Read(forest.Wkb);
        Geometry projected = new MercatorTransformer().Transform(geographic);
        using MapAnnotationLayer layer = new() { CurrentRotation = () => rotation };
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest], default, data.Info));
        IFeature label = Assert.Single(layer.GetFeatures(new MRect(0, 0, 1, 1), 2.388657133911729));
        MPoint anchor = label.Extent!.Centroid;
        Viewport viewport = new(anchor.X, anchor.Y, 2.388657133911729, rotation, 320, 160);
        using Mapsui.Layers.MemoryLayer rendered = new() { Features = [label], Style = null };
        using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport, rendered);
        int ink = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha == 0)
                {
                    continue;
                }
                ink++;
                MPoint world = viewport.ScreenToWorld(x, y);
                (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(world.X, world.Y);
                Assert.True(projected.Covers(new NetTopologySuite.Geometries.Point(world.X, world.Y)));
                Assert.True(geographic.Covers(new NetTopologySuite.Geometries.Point(longitude, latitude)));
                Assert.True(data.Info.Contains(new(latitude, longitude)));
            }
        }
        if (rotation == 0)
        {
            Assert.True(ink > 100);
            Assert.Equal("Лиственный лес", Assert.Single(ForestLabelTests.Texts([label])));
        }
    }

    [AvaloniaFact]
    public void NeighbouringKnownForestsStaySeparatedUnknownSilentAndPanDoesNotDuplicateThem()
    {
        MapFeature broad = TestData.Polygon(1, TerrainKind.Forest, 0, 0, 600, 400) with
        { ForestAttributes = new(ForestLeafType.Broadleaved, "synthetic/1") };
        MapFeature mixed = TestData.Polygon(2, TerrainKind.Forest, 450, 0, 1050, 400) with
        { ForestAttributes = new(ForestLeafType.Mixed, "synthetic/2") };
        MapFeature needle = TestData.Polygon(3, TerrainKind.Forest, 900, 0, 1500, 400) with
        { ForestAttributes = new(ForestLeafType.Needleleaved, "synthetic/3") };
        MapFeature overlapping = broad with { Id = 5, ForestAttributes = new(ForestLeafType.Mixed, "synthetic/5") };
        MapFeature unknown = TestData.Polygon(4, TerrainKind.Forest, 0, 500, 1500, 1000);
        using MapAnnotationLayer layer = new();
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([broad, mixed, needle, unknown, broad, mixed, needle, overlapping], default));
        IFeature[] labels = layer.GetFeatures(new MRect(0, 0, 1, 1), 2.388657133911729)
            .Where(feature => ForestLabelTests.Texts([feature]).Length > 0).ToArray();
        Assert.Equal(3, labels.Length);
        Assert.Equal(3, labels.Select(feature => feature[MapAnnotationLayer.LabelKeyField]).Distinct().Count());
        Assert.DoesNotContain(labels, feature => feature[MapAnnotationLayer.LabelKeyField] as string == "forest/4");
        Viewport viewport = new(labels[1].Extent!.Centroid.X, labels[1].Extent!.Centroid.Y, 2.388657133911729, 0, 1100, 400);
        HashSet<int> occupied = [];
        foreach (IFeature label in labels)
        {
            using Mapsui.Layers.MemoryLayer isolated = new() { Features = [label], Style = null };
            using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport, isolated);
            int[] pixels = bitmap.Pixels.Select((color, index) => (color, index))
                .Where(pixel => pixel.color.Alpha > 0).Select(pixel => pixel.index).ToArray();
            Assert.True(pixels.Length > 100);
            Assert.All(pixels, pixel => Assert.True(occupied.Add(pixel)));
        }
        IFeature[] panned = layer.GetFeatures(new MRect(1, 1, 2, 2), 2.388657133911729)
            .Where(feature => ForestLabelTests.Texts([feature]).Length > 0).ToArray();
        Assert.Equal(labels.Select(feature => feature.Extent), panned.Select(feature => feature.Extent));
        foreach (IFeature label in layer.GetFeatures(new MRect(0, 0, 1, 1), 9.554628535646916))
        {
            using Mapsui.Layers.MemoryLayer isolated = new() { Features = [label], Style = null };
            using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport with { Resolution = 9.554628535646916 }, isolated);
            Assert.DoesNotContain(bitmap.Pixels, color => color.Alpha > 0);
        }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(317)]
    public void OppositeSlopingCoverageCannotPlaceCaptionAcrossItsProjectedEdge(double rotation)
    {
        GeoCoverage coverage = new([new(0, 0), new(60, 10), new(60, 0), new(0, 0)]);
        DataPackageInfo package = new("synthetic-above-diagonal", new(0, 0, 10, 60), "test", false, "test", coverage);
        Geometry source = new WKTReader().Read("POLYGON ((5 35.26072224297303,5.004491576420598 35.26072224297303,5.004491576420598 35.27172406435551,5 35.27172406435551,5 35.26072224297303))");
        Geometry projectedSource = new MercatorTransformer().Transform(source);
        Polygon geographicMask = new(new LinearRing(coverage.Boundary
            .Select(coordinate => new Coordinate(coordinate.Longitude, coordinate.Latitude)).ToArray()));
        Geometry projectedMask = new MercatorTransformer().Transform(geographicMask);
        MapFeature forest = new(1, TerrainKind.Forest, new WKBWriter().Write(source), "synthetic")
        { ForestAttributes = new(ForestLeafType.Broadleaved, "synthetic/1") };
        using MapAnnotationLayer layer = new() { CurrentRotation = () => rotation };
        layer.SetFeatures(MapsuiMapAdapter.PrepareAnnotations([forest], default, package));
        foreach (double resolution in new[] { 1.1943285669558645, 2.388657133911729 })
        {
            IFeature label = Assert.Single(layer.GetFeatures(new MRect(0, 0, 1, 1), resolution));
            MPoint anchor = label.Extent!.Centroid;
            Viewport viewport = new(anchor.X, anchor.Y, resolution, rotation, 320, 160);
            using Mapsui.Layers.MemoryLayer rendered = new() { Features = [label], Style = null };
            using SKBitmap bitmap = MapAnnotationRenderingTests.Render(viewport, rendered);
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    if (bitmap.GetPixel(x, y).Alpha == 0)
                    {
                        continue;
                    }
                    MPoint world = viewport.ScreenToWorld(x, y);
                    Assert.True(projectedSource.Covers(new NetTopologySuite.Geometries.Point(world.X, world.Y)));
                    Assert.True(projectedMask.Covers(new NetTopologySuite.Geometries.Point(world.X, world.Y)));
                    (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(world.X, world.Y);
                    Assert.True(source.Covers(new NetTopologySuite.Geometries.Point(longitude, latitude)));
                    Assert.True(package.Contains(new(latitude, longitude)));
                }
            }
        }
    }

}
