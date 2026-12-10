using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using System.Reactive.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Mapsui.Layers;
using Mapsui.Extensions;
using Mapsui.Styles;
using Mapsui;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ConceptualCrossingUiTests
{
    [AvaloniaTheory]
    [InlineData(366, 620)]
    [InlineData(412, 860)]
    [InlineData(1100, 780)]
    public async Task SelectedProposalShowsCompactSignAndMastDetailsInRouteStatistics(int width, int height)
    {
        MapFeature ring = ConceptualCrossingTests.Ring();
        MapFeature forest = TestData.Polygon(2, TerrainKind.Forest, 65, 65, 215, 215);
        PlanningSession session = new(ConceptualCrossingTests.Planner(ring, forest), TestData.AllowAllValidator);
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(), session,
            new MapAreaLoader(ConceptualCrossingTests.Repository(ring, forest)), new MemorySettings(), new MemoryClipboard());
        await session.AddAsync(TestData.P(140, 140), default);
        await session.AddAsync(TestData.P(300, 140), default);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        try
        {
            Border handle = view.FindControl<Border>("SheetHandleButton")!;
            if (handle.IsVisible)
            {
                handle.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                HeadlessTouch.Present();
            }
            await vm.BuildRoutes.Execute();
            await HeadlessTouch.UntilAsync(() => vm.HasRoute, "Proposal did not reach the shared map view.");
            Assert.True(vm.SelectedRoute!.IsConceptual);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", Assert.Single(vm.RouteChoices).Name);
            Assert.Empty(vm.Elevation!.RouteName);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", vm.Status);
            Assert.Contains("Воздушный переход (две мачты по 9 м) × 1", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("2D", Assert.Single(vm.RouteChoices).LengthText, StringComparison.Ordinal);
            TextBlock metrics = view.FindControl<TextBlock>("RouteMetrics")!;
            Assert.Equal(vm.MetricsText, metrics.Text);
            string[] cardText = Assert.IsType<StackPanel>(metrics.Parent).GetVisualDescendants()
                .OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            Assert.DoesNotContain(cardText, text => text.Contains("проектный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Проектный воздушный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Инженерная оценка и согласование", StringComparison.Ordinal));
            HeadlessTouch.Present();
            Layer annotations = Assert.Single(map.Map.Layers.OfType<Layer>());
            Viewport viewport = map.Map.Navigator.Viewport;
            Mapsui.IFeature[] markers = annotations.GetFeatures(viewport.ToExtent(), viewport.Resolution).ToArray();
            IFeature sign = Assert.Single(CrossingSigns(markers));
            if (handle.IsVisible)
            {
                MapOverlayControlsView overlay = view.FindControl<MapOverlayControlsView>("MapOverlay")!;
                MPoint anchor = viewport.WorldToScreen(sign.Extent!.Centroid.X, sign.Extent.Centroid.Y);
                Assert.InRange(anchor.Y, overlay.ToolbarBottom, viewport.Height);
            }
            Assert.DoesNotContain(markers, feature => feature.Styles.OfType<LabelStyle>()
                .Any(label => label.GetLabelText(feature)?.StartsWith("Воздушный переход", StringComparison.Ordinal) == true));
            vm.SelectedRoute = null;
            HeadlessTouch.Present();
            Assert.DoesNotContain("две мачты", metrics.Text, StringComparison.Ordinal);
            Assert.Empty(CrossingSigns(annotations.GetFeatures(map.Map.Navigator.Viewport.ToExtent(), 1)));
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
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(317)]
    public async Task CrossingSignKeepsItsSizeAndStaysBesideTheSpanDuringZoomRotationAndPan(double rotation)
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(ConceptualCrossingTests.Ring())
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        using MapAnnotationLayer annotations = new() { CurrentRotation = () => rotation };
        annotations.SetFeatures([]);
        annotations.SetConceptualRoute(route);
        NetTopologySuite.Geometries.Coordinate coordinate = MapsuiMapAdapter.Project(route.ConceptualCrossings![0].Location);
        MPoint anchor = new(coordinate.X, coordinate.Y);
        Viewport centered = new(anchor.X, anchor.Y, 1, rotation, 200, 160);
        IFeature crossing = Assert.Single(CrossingSigns(annotations.GetFeatures(centered.ToExtent(), 1)));
        SymbolStyle icon = Assert.Single(crossing.Styles.OfType<SymbolStyle>(), style => !style.RotateWithMap);
        SymbolStyle span = Assert.Single(crossing.Styles.OfType<SymbolStyle>(), style => style.RotateWithMap);
        using MemoryLayer iconLayer = new() { Features = [new PointFeature(anchor) { Styles = [icon] }], Style = null };
        using MemoryLayer spanLayer = new() { Features = [new PointFeature(anchor) { Styles = [span] }], Style = null };
        using SKBitmap iconImage = MapAnnotationRenderingTests.Render(centered, iconLayer);
        SKRectI bounds = InkBounds(iconImage);
        Assert.InRange(bounds.Width, 20, 24);
        Assert.InRange(bounds.Height, 20, 24);
        Assert.Contains(iconImage.Pixels, IsPurple);
        Assert.Contains(iconImage.Pixels, IsGray);
        using SKBitmap masts = MapAnnotationRenderingTests.Render(centered, spanLayer);
        SKColor[] mastPixels = masts.Pixels;
        Assert.DoesNotContain(iconImage.Pixels.Where((pixel, index) => pixel.Alpha > 10 && mastPixels[index].Alpha > 10), _ => true);

        using SKBitmap reference = MapAnnotationRenderingTests.Render(centered, annotations);
        SKRectI signBounds = InkBounds(reference);
        foreach (double resolution in new[] { 0.25, 1, 5, 20 })
        {
            Viewport viewport = centered with { Resolution = resolution };
            IFeature sign = Assert.Single(CrossingSigns(annotations.GetFeatures(viewport.ToExtent(), resolution)));
            Assert.Equal(anchor, sign.Extent!.Centroid);
            using SKBitmap zoomed = MapAnnotationRenderingTests.Render(viewport, annotations);
            Assert.Equal(reference.Pixels, zoomed.Pixels);

            Viewport panned = viewport with { CenterX = anchor.X + 30 * resolution, CenterY = anchor.Y - 20 * resolution };
            using SKBitmap moved = MapAnnotationRenderingTests.Render(panned, annotations);
            MPoint screen = panned.WorldToScreen(anchor.X, anchor.Y);
            SKRectI movedBounds = InkBounds(moved);
            Assert.InRange(movedBounds.Left - (screen.X - centered.Width / 2 + signBounds.Left), -1, 1);
            Assert.InRange(movedBounds.Top - (screen.Y - centered.Height / 2 + signBounds.Top), -1, 1);
        }
    }

    [AvaloniaFact]
    public async Task ZoomSeparatesNearbySignsWithoutHidingEitherSpan()
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(ConceptualCrossingTests.Ring())
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        ConceptualRoadCrossing first = Assert.Single(route.ConceptualCrossings!);
        ConceptualRoadCrossing nearby = first with { Location = new GeoCoordinate(first.Location.Latitude, first.Location.Longitude + 0.0001) };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures([]);
        layer.SetConceptualRoute(route with { ConceptualCrossings = [first, nearby] });
        MRect box = new(0, 0, 1, 1);
        IFeature[] overview = layer.GetFeatures(box, 2).ToArray();
        Assert.Single(CrossingSigns(overview));
        Assert.Equal(2, overview.Count(feature => feature.Styles.OfType<SymbolStyle>().Any(style => style.RotateWithMap)));
        Assert.Equal(2, CrossingSigns(layer.GetFeatures(box, 0.25)).Count());
        layer.SetConceptualRoute(null);
        Assert.Empty(layer.GetFeatures(box, 2));
    }

    [AvaloniaFact]
    public async Task BentRouteShowsEachSpanAlongItsOwnLegWithAMidpointSign()
    {
        MapFeature first = TestData.Line(1, TerrainKind.Road, (180, 0), (180, 700));
        MapFeature second = TestData.Line(2, TerrainKind.Road, (0, 220), (700, 220));
        GeoCoordinate[] points = [TestData.P(100, 140), TestData.P(260, 140), TestData.P(260, 300)];
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(first, second)
            .PlanAsync(points, TestData.Options, default));
        Viewport viewport = new();
        using MapAnnotationLayer layer = new(() => viewport);
        layer.SetConceptualRoute(route);
        layer.SetFeatures([]);
        ConceptualRoadCrossing[] crossings = route.ConceptualCrossings!.ToArray();
        Assert.Equal(2, crossings.Length);
        foreach (ConceptualRoadCrossing crossing in crossings)
        {
            NetTopologySuite.Geometries.Coordinate point = MapsuiMapAdapter.Project(crossing.Location);
            viewport = new(point.X, point.Y, 0.25, 45, 392, 250);
            MPoint anchor = new(point.X, point.Y);
            IFeature[] features = layer.GetFeatures(viewport.ToExtent(), viewport.Resolution)
                .Where(feature => feature.Extent!.Centroid.Equals(anchor)).ToArray();
            SymbolStyle mast = Assert.Single(features.SelectMany(feature => feature.Styles.OfType<SymbolStyle>()),
                style => style.RotateWithMap);
            Assert.InRange(Math.Abs(mast.SymbolRotation - (crossing.Witness.RoadId == 1 ? 0 : -90)), 0, 0.01);
            Assert.Single(CrossingSigns(features));
        }
    }

    [AvaloniaFact]
    public async Task PhoneOverviewKeepsAllFiveCrossingsOnTheMinskRoute()
    {
        using SavedRouteDirectory directory = new();
        using ServiceProvider services = TestApplication.CreateServices(TestData.RealData,
            Path.Combine(directory.DirectoryPath, "settings.json"), new MemoryClipboard());
        MapViewModel vm = services.GetRequiredService<MapViewModel>();
        ShellView shell = services.GetRequiredService<ShellView>();
        shell.ViewModel = services.GetRequiredService<ShellViewModel>();
        Window window = new() { Content = shell, Width = 366, Height = 730 };
        window.Show();
        try
        {
            await HeadlessTouch.UntilAsync(() => shell.GetVisualDescendants().OfType<MapView>().Any(), "The phone map did not open.");
            Border handle = Assert.Single(shell.GetVisualDescendants().OfType<MapView>()).FindControl<Border>("SheetHandleButton")!;
            handle.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            HeadlessTouch.Present();
            GeoCoordinate[] points = [new(53.943572, 27.502946), new(53.944128, 27.502737), new(53.945134, 27.504046),
                new(53.945272, 27.503032), new(53.946302, 27.503480)];
            foreach (GeoCoordinate point in points)
            {
                await vm.AddPoint.Execute(point);
            }
            await vm.BuildRoutes.Execute();
            Assert.Equal(5, vm.SelectedRoute!.Metrics.ProposedOverheadCrossings);
            Mapsui.UI.Avalonia.MapControl map = shell.GetVisualDescendants().OfType<Mapsui.UI.Avalonia.MapControl>().Single();
            MapAnnotationLayer layer = map.Map.Layers.OfType<MapAnnotationLayer>().Single();
            HeadlessTouch.Present();
            Viewport display = map.Map.Navigator.Viewport;
            MRect screen = new(0, 0, display.Width, display.Height);
            IFeature[] signs = CrossingSigns(layer.GetFeatures(display.ToExtent(), display.Resolution)).ToArray();
            Assert.Equal(5, signs.Length);
            foreach (ConceptualRoadCrossing crossing in vm.SelectedRoute.ConceptualCrossings!)
            {
                NetTopologySuite.Geometries.Coordinate point = MapsuiMapAdapter.Project(crossing.Location);
                IFeature sign = Assert.Single(signs, feature => feature.Extent!.Centroid.Equals(new MPoint(point.X, point.Y)));
                MPoint pixel = display.WorldToScreen(point.X, point.Y);
                Assert.True(screen.Contains(pixel));
                Assert.Contains(sign.Styles.OfType<SymbolStyle>(), style => style.RotateWithMap);
            }
            Assert.Contains("Воздушный переход (две мачты по 9 м) × 5", vm.MetricsText, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<IFeature> CrossingSigns(IEnumerable<IFeature> features) => features.Where(feature =>
        feature.Styles.OfType<SymbolStyle>().Any(symbol => symbol.SymbolType == SymbolType.Image && !symbol.RotateWithMap));

    private static bool IsPurple(SKColor pixel) => pixel.Alpha > 200 && pixel.Red > pixel.Green + 20 && pixel.Blue > pixel.Green + 30;

    private static bool IsGray(SKColor pixel) => pixel.Alpha > 200 && pixel.Red is > 70 and < 180
        && Math.Abs(pixel.Red - pixel.Green) < 15 && Math.Abs(pixel.Red - pixel.Blue) < 15;

    private static SKRectI InkBounds(SKBitmap bitmap)
    {
        List<(int X, int Y)> pixels = [];
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha > 0)
                {
                    pixels.Add((x, y));
                }
            }
        }
        Assert.NotEmpty(pixels);
        return new(pixels.Min(pixel => pixel.X), pixels.Min(pixel => pixel.Y),
            pixels.Max(pixel => pixel.X) + 1, pixels.Max(pixel => pixel.Y) + 1);
    }

    public enum ClientAction
    {
        NewCalculation,
        ReopenSaved,
        SelectVariant
    }

    public enum ObsoleteCopy
    {
        CandidateName,
        DuplicateMetric,
        ApprovalNotice
    }

    [AvaloniaTheory]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.ApprovalNotice)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.ApprovalNotice)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.ApprovalNotice)]
    public async Task ConceptualClientActionsExcludeEachObsoleteTextAndPreserveSavedModel(ClientAction action, ObsoleteCopy obsolete)
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.DirectoryPath, "routes.json");
        JsonSavedRouteStore store = new(path);
        MapFeature ring = ConceptualCrossingTests.Ring();
        PlanningSession session = new(ConceptualCrossingTests.Planner(ring), TestData.AllowAllValidator);
        MapAreaLoader loader = new(ConceptualCrossingTests.Repository(ring));
        using MapViewModel vm = new(new NavigationHost(), session, loader,
            new RouteCalculationService(session, new MemorySettings(), () => loader.Info.Bounds), new MemoryClipboard(), savedRoutes: store);
        await vm.AddPoint.Execute(TestData.P(140, 140));
        await vm.AddPoint.Execute(TestData.P(300, 140));
        await vm.BuildRoutes.Execute();
        RouteAlternative original = Assert.Single(vm.Alternatives);
        Assert.Contains("проектный кандидат", original.Name, StringComparison.Ordinal);
        await vm.SaveRoute.Execute();
        SavedRoute saved = Assert.Single(store.List());
        string persisted = File.ReadAllText(path);
        if (action == ClientAction.ReopenSaved)
        {
            await vm.ClearPoints.Execute();
            Assert.True(vm.OpenSavedRoute(saved.Id));
        }
        else if (action == ClientAction.SelectVariant)
        {
            vm.SelectedRoute = null;
            await vm.ChooseRoute.Execute(original.Id);
        }
        string forbidden = obsolete switch
        {
            ObsoleteCopy.CandidateName => "проектный кандидат",
            ObsoleteCopy.DuplicateMetric => "Проектный воздушный кандидат",
            ObsoleteCopy.ApprovalNotice => "Инженерная оценка и согласование не выполнены",
            _ => throw new ArgumentOutOfRangeException(nameof(obsolete))
        };
        string[] statusText = [vm.Status, vm.MetricsText, vm.Elevation!.RouteName];
        string clientText = string.Join(Environment.NewLine, statusText.Concat(vm.RouteChoices.Select(choice => choice.Name)));
        Assert.DoesNotContain(forbidden, clientText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Воздушный переход (две мачты по 9 м)", vm.Status);
        Assert.Equal("Воздушный переход (две мачты по 9 м)", Assert.Single(vm.RouteChoices).Name);
        Assert.Contains("Воздушный переход (две мачты по 9 м) × 1", vm.MetricsText, StringComparison.Ordinal);
        Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
        Assert.True(vm.SelectedRoute!.IsConceptual);
        Assert.Equal(original.Name, vm.SelectedRoute.Name);
        Assert.Equal(original.Metrics, vm.SelectedRoute.Metrics);
        Assert.Equal(original.Name, Assert.Single(store.Read(saved.Id).Alternatives).Name);
        Assert.Equal(persisted, File.ReadAllText(path));
    }
}
