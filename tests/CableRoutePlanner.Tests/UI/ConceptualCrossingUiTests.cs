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
    public async Task SelectedSyntheticProposalShowsDistinctMarkerLegendAndSeparateStatistics(int width, int height)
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
            Assert.Contains("Воздушных переходов: 1", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("2D", Assert.Single(vm.RouteChoices).LengthText, StringComparison.Ordinal);
            Assert.DoesNotContain("Воздушный переход", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Мачта 9 м", vm.MetricsText, StringComparison.Ordinal);
            TextBlock legend = view.FindControl<TextBlock>("ConceptualCrossingLegend")!;
            Assert.True(legend.IsVisible);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", legend.Text);
            string[] cardText = Assert.IsType<StackPanel>(legend.Parent).GetVisualDescendants()
                .OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            Assert.DoesNotContain(cardText, text => text.Contains("проектный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Проектный воздушный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Инженерная оценка и согласование", StringComparison.Ordinal));
            HeadlessTouch.Present();
            Layer annotations = Assert.Single(map.Map.Layers.OfType<Layer>());
            Viewport viewport = map.Map.Navigator.Viewport;
            Mapsui.IFeature[] markers = annotations.GetFeatures(viewport.ToExtent(), viewport.Resolution).ToArray();
            Assert.Contains(markers, feature => feature.Styles.OfType<SymbolStyle>().Any(style => style.SymbolType == SymbolType.Image));
            IFeature card = Assert.Single(Cards(markers));
            if (handle.IsVisible)
            {
                Border toolbar = view.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("map-toolbar", StringComparer.Ordinal));
                double toolbarBottom = toolbar.TranslatePoint(new Avalonia.Point(0, toolbar.Bounds.Height), map)!.Value.Y;
                MPoint anchor = viewport.WorldToScreen(card.Extent!.Centroid.X, card.Extent.Centroid.Y);
                double centerY = anchor.Y - Assert.Single(card.Styles.OfType<SymbolStyle>()).SymbolOffset.Y;
                Assert.InRange(centerY - 30, toolbarBottom, viewport.Height - 60);
            }
            Assert.DoesNotContain(markers, feature => feature.Styles.OfType<LabelStyle>()
                .Any(label => label.GetLabelText(feature)?.StartsWith("Воздушный переход", StringComparison.Ordinal) == true));
            vm.SelectedRoute = null;
            HeadlessTouch.Present();
            Assert.False(legend.IsVisible);
            Assert.Empty(Cards(annotations.GetFeatures(map.Map.Navigator.Viewport.ToExtent(), 1)));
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
    public async Task CrossingCardStaysHorizontalBelowMastsDuringZoomRotationAndPan(double rotation)
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(ConceptualCrossingTests.Ring())
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        using MapAnnotationLayer annotations = new();
        annotations.SetFeatures([]);
        annotations.SetConceptualRoute(route);
        NetTopologySuite.Geometries.Coordinate coordinate = MapsuiMapAdapter.Project(route.ConceptualCrossings![0].Location);
        MPoint anchor = new(coordinate.X, coordinate.Y);
        IFeature[] features = annotations.GetFeatures(new MRect(0, 0, 1, 1), 1).ToArray();
        IFeature card = Assert.Single(Cards(features));
        IFeature mast = Assert.Single(features, feature => feature.Styles.OfType<SymbolStyle>()
            .Any(symbol => symbol.RotateWithMap));
        using MemoryLayer cardLayer = new() { Features = [card], Style = null };
        using MemoryLayer mastLayer = new() { Features = [mast], Style = null };
        Viewport centered = new(anchor.X, anchor.Y, 1, 0, 500, 360);
        using SKBitmap reference = MapAnnotationRenderingTests.Render(centered, cardLayer);
        using SKData snapshot = reference.Encode(SKEncodedImageFormat.Png, 100);
        MapAnnotationRenderingTests.SaveEvidence($"overhead-card-reference-{rotation}.png", snapshot.ToArray());
        SKRectI referenceBounds = InkBounds(reference);
        Assert.InRange(referenceBounds.Width, 220, 260);
        Assert.InRange(referenceBounds.Height, 54, 64);
        // Both text rows and the small road/mast silhouette must actually render.
        Assert.True(CountPixels(reference, new SKRectI(193, 223, 299, 237), IsPurple) > 20);
        Assert.True(CountPixels(reference, new SKRectI(193, 244, 320, 263), IsGray) > 20);
        Assert.True(CountPixels(reference, new SKRectI(137, 220, 183, 268), IsPurple) > 40);
        Assert.True(CountPixels(reference, new SKRectI(137, 220, 183, 268), IsGray) > 30);

        foreach (double resolution in new[] { 0.25, 1, 5, 20 })
        {
            IFeature currentCard = Assert.Single(Cards(annotations.GetFeatures(new MRect(0, 0, 1, 1), resolution)));
            Assert.Equal(anchor, currentCard.Extent!.Centroid);
            Viewport viewport = centered with { Resolution = resolution, Rotation = rotation };
            using SKBitmap turned = MapAnnotationRenderingTests.Render(viewport, cardLayer);
            Assert.Equal(reference.Pixels, turned.Pixels);
            using SKBitmap masts = MapAnnotationRenderingTests.Render(viewport, mastLayer);
            Assert.True(InkBounds(masts).Bottom + 4 <= referenceBounds.Top);
            SKColor[] mastPixels = masts.Pixels;
            Assert.DoesNotContain(turned.Pixels.Where((pixel, index) => pixel.Alpha > 10 && mastPixels[index].Alpha > 10), _ => true);

            Viewport panned = viewport with { CenterX = anchor.X + 30 * resolution, CenterY = anchor.Y - 20 * resolution };
            using SKBitmap moved = MapAnnotationRenderingTests.Render(panned, cardLayer);
            MPoint screen = panned.WorldToScreen(anchor.X, anchor.Y);
            SKRectI movedBounds = InkBounds(moved);
            Assert.InRange(movedBounds.Left - (screen.X - 250 + referenceBounds.Left), -1, 1);
            Assert.InRange(movedBounds.Top - (screen.Y - 180 + referenceBounds.Top), -1, 1);
            // Fractional screen anchors may add one antialiased edge pixel.
            Assert.InRange(movedBounds.Width - referenceBounds.Width, -1, 1);
            Assert.InRange(movedBounds.Height - referenceBounds.Height, -1, 1);
        }
        using MemoryStream png = new Mapsui.Rendering.Skia.MapRenderer().RenderToBitmapStream(
            centered with { Rotation = rotation }, [mastLayer, cardLayer], MapsuiStyleFactory.MapBackground);
        MapAnnotationRenderingTests.SaveEvidence($"overhead-card-{rotation}.png", png.ToArray());
    }

    [AvaloniaFact]
    public async Task MultipleCrossingCardsRecoverAfterZoomAndClearWithSelectedRoute()
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(ConceptualCrossingTests.Ring())
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        ConceptualRoadCrossing first = Assert.Single(route.ConceptualCrossings!);
        ConceptualRoadCrossing second = first with { Location = TestData.P(700, 140) };
        route = route with { ConceptualCrossings = [first, second] };
        using MapAnnotationLayer layer = new();
        layer.SetFeatures([]);
        layer.SetConceptualRoute(route);
        MRect box = new(0, 0, 1, 1);
        IFeature[] separate = Cards(layer.GetFeatures(box, 1)).ToArray();
        Assert.Equal(2, separate.Length);
        Assert.All(route.ConceptualCrossings, crossing =>
        {
            NetTopologySuite.Geometries.Coordinate coordinate = MapsuiMapAdapter.Project(crossing.Location);
            Assert.Contains(separate, card => card.Extent!.Centroid.Equals(new MPoint(coordinate.X, coordinate.Y)));
        });
        // Neither card may cover the other crossing's masts when zoomed out.
        SymbolStyle[] closeCards = Cards(layer.GetFeatures(box, 20))
            .Select(feature => Assert.Single(feature.Styles.OfType<SymbolStyle>())).ToArray();
        Assert.Equal(2, closeCards.Length);
        Assert.True(closeCards[0].SymbolOffset.Y * closeCards[1].SymbolOffset.Y < 0);
        Assert.Equal(2, layer.GetFeatures(box, 20).Count(feature => feature.Styles.OfType<SymbolStyle>().Any(symbol => symbol.RotateWithMap)));
        Assert.Equal(2, Cards(layer.GetFeatures(box, 1)).Count());
        layer.SetConceptualRoute(null);
        Assert.Empty(layer.GetFeatures(box, 1).SelectMany(feature => feature.Styles));
    }

    [AvaloniaFact]
    public async Task BentRouteShowsEachMastAlongItsOwnLegAndCardInThePhoneViewport()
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
            Assert.Single(Cards(features));
        }
    }

    [AvaloniaFact]
    public async Task PhoneOverviewShowsFiveSeparateCardsAfterBuildingTheMinskRoute()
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
            MRect[] CardBounds()
            {
                Viewport viewport = map.Map.Navigator.Viewport;
                return Cards(layer.GetFeatures(viewport.ToExtent(), viewport.Resolution)).Select(feature =>
                {
                    MPoint anchor = viewport.WorldToScreen(feature.Extent!.Centroid.X, feature.Extent.Centroid.Y);
                    Offset offset = Assert.Single(feature.Styles.OfType<SymbolStyle>()).SymbolOffset;
                    double x = anchor.X + offset.X, y = anchor.Y - offset.Y;
                    return new MRect(x - 123, y - 30, x + 123, y + 30);
                }).OrderBy(box => box.MinY).ToArray();
            }
            await HeadlessTouch.UntilAsync(() => CardBounds().Length == 5, "Five crossing cards must be visible on the phone map.");
            MRect[] cards = CardBounds();
            Viewport display = map.Map.Navigator.Viewport;
            MRect screen = new(0, 0, display.Width, display.Height);
            Assert.All(cards, card => Assert.True(screen.Contains(card)));
            Assert.All(cards.Zip(cards.Skip(1)), pair => Assert.False(pair.First.Intersects(pair.Second)));
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<IFeature> Cards(IEnumerable<IFeature> features) => features.Where(feature =>
        feature.Styles.OfType<SymbolStyle>().Any(symbol => symbol.SymbolType == SymbolType.Image && !symbol.RotateWithMap));

    private static bool IsPurple(SKColor pixel) => pixel.Alpha > 200 && pixel.Red > pixel.Green + 20 && pixel.Blue > pixel.Green + 30;

    private static bool IsGray(SKColor pixel) => pixel.Alpha > 200 && pixel.Red is > 70 and < 180
        && Math.Abs(pixel.Red - pixel.Green) < 15 && Math.Abs(pixel.Red - pixel.Blue) < 15;

    private static int CountPixels(SKBitmap bitmap, SKRectI box, Func<SKColor, bool> match) =>
        Enumerable.Range(box.Top, box.Height).Sum(y => Enumerable.Range(box.Left, box.Width).Count(x => match(bitmap.GetPixel(x, y))));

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
        Assert.Contains("Воздушных переходов: 1", vm.MetricsText, StringComparison.Ordinal);
        Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
        Assert.True(vm.SelectedRoute!.IsConceptual);
        Assert.Equal(original.Name, vm.SelectedRoute.Name);
        Assert.Equal(original.Metrics, vm.SelectedRoute.Metrics);
        Assert.Equal(original.Name, Assert.Single(store.Read(saved.Id).Alternatives).Name);
        Assert.Equal(persisted, File.ReadAllText(path));
    }
}
