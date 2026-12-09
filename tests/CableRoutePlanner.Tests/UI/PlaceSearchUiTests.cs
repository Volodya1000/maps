using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Limiting;
using Mapsui.Extensions;
using Mapsui.Nts;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class PlaceSearchUiTests
{
    [AvaloniaTheory]
    [InlineData(320, 640)]
    [InlineData(412, 860)]
    [InlineData(800, 420)]
    [InlineData(1280, 850)]
    public async Task TappingSelectedPlaceEditsQueryAndKeepsInformationHiddenUntilSelectionIsCleared(int width, int height)
    {
        using PlaceSearchViewModel search = new(new NamedPlaces());
        MemoryData data = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        using MapViewModel vm = new(new NavigationHost(), session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            await vm.AddPoint.Execute(TestData.P(10, 10)).ToTask();
            MapOverlayControlsView overlay = view.FindControl<MapOverlayControlsView>("MapOverlay")!;
            Border information = overlay.FindControl<Border>("MapInformation")!;
            PlaceSearchView panel = overlay.FindControl<PlaceSearchView>("PlaceSearch")!;
            TextBox query = panel.FindControl<TextBox>("PlaceQuery")!;
            using HeadlessTouch touch = new(window);
            Assert.True(information.IsEffectivelyVisible);
            Avalonia.Point target = await touch.TargetAsync(panel.FindControl<Button>("OpenPlaceSearch")!);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchBegin, target);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchEnd, target);
            Assert.False(information.IsEffectivelyVisible);
            window.KeyTextInput("Минск");
            await search.Completion;
            HeadlessTouch.Present();
            Button result = panel.GetVisualDescendants().OfType<Button>()
                .Single(button => button.CommandParameter is PlaceSearchRow);
            target = await touch.TargetAsync(result);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchBegin, target);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchEnd, target);
            Assert.Equal("Минск", search.SelectedResult!.Name);
            Assert.False(search.IsOpen);
            Assert.False(information.IsEffectivelyVisible);

            target = await touch.TargetAsync(panel.FindControl<Button>("EditPlaceSearch")!);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchBegin, target);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchEnd, target);
            Assert.True(search.IsOpen);
            Assert.Same(query, window.FocusManager!.GetFocusedElement());
            Assert.Equal("Минск", query.SelectedText);
            window.KeyTextInput("Гомель");
            Assert.Equal("Гомель", search.Query);
            await search.Completion;
            HeadlessTouch.Present();
            result = panel.GetVisualDescendants().OfType<Button>()
                .Single(button => button.CommandParameter is PlaceSearchRow);
            target = await touch.TargetAsync(result);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchBegin, target);
            touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchEnd, target);
            Assert.Equal("Гомель", search.SelectedResult!.Name);
            Assert.False(search.IsOpen);
            Assert.False(information.IsEffectivelyVisible);
            Assert.Single(vm.Points);

            await search.ClearSelection.Execute().ToTask();
            HeadlessTouch.Present();
            Assert.True(information.IsEffectivelyVisible);
            await search.Open.Execute().ToTask();
            HeadlessTouch.Present();
            Assert.False(information.IsEffectivelyVisible);
            await search.Close.Execute().ToTask();
            HeadlessTouch.Present();
            Assert.True(information.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(320, 640)]
    [InlineData(412, 860)]
    [InlineData(800, 420)]
    [InlineData(1280, 850)]
    public async Task TypingIntoSearchFindsAndChoosesAPlaceWithoutChangingRoute(int width, int height)
    {
        using PlaceSearchViewModel search = new(new SearchFixture());
        MemoryData data = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        using MapViewModel vm = new(new NavigationHost(), session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            await vm.AddPoint.Execute(TestData.P(10, 10)).ToTask();
            PlaceSearchView panel = view.GetVisualDescendants().OfType<PlaceSearchView>().Single();
            Assert.Same(search, panel.DataContext);
            using HeadlessTouch touch = new(window);
            Button open = panel.FindControl<Button>("OpenPlaceSearch")!;
            Avalonia.Point target = await touch.TargetAsync(open);
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            HeadlessTouch.Present();
            Assert.True(search.IsOpen);
            TextBox query = panel.FindControl<TextBox>("PlaceQuery")!;
            Assert.Same(query, window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("минск");
            HeadlessTouch.Present();
            Assert.False(DataValidationErrors.GetHasErrors(query));
            Assert.Equal("минск", search.Query);
            await search.Completion;
            HeadlessTouch.Present();
            Assert.NotEmpty(search.Results);
            Assert.InRange(panel.Bounds.Height, 1, map.Bounds.Height * 0.45);
            target = await touch.TargetAsync(panel.FindControl<Button>("ClosePlaceSearch")!);
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            HeadlessTouch.Present();
            Assert.False(search.IsOpen);
            Assert.False(query.IsKeyboardFocusWithin);
            Assert.Equal("минск", search.Query);
            Assert.InRange(panel.Bounds.Height, 1, 52);
            target = await touch.TargetAsync(open);
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            await search.Completion;
            HeadlessTouch.Present();
            Assert.Equal("минск", query.Text);
            Button result = panel.GetVisualDescendants().OfType<Button>()
                .First(button => button.CommandParameter is PlaceSearchRow);
            target = await touch.TargetAsync(result);
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            HeadlessTouch.Present();
            Assert.NotNull(search.SelectedResult);
            Assert.False(search.IsOpen);
            Assert.Single(vm.Points);
            Assert.InRange(panel.Bounds.Height, 1, 64);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SearchResultsRemainScrollableWhenTheKeyboardReducesTheMapHeight()
    {
        using PlaceSearchViewModel search = new(new ManyPlaces());
        MemoryData data = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        using MapViewModel vm = new(new NavigationHost(), session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = 412, Height = 860 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            await search.Open.Execute().ToTask();
            PlaceSearchView panel = view.GetVisualDescendants().OfType<PlaceSearchView>().Single();
            window.KeyTextInput("минск");
            await search.Completion;
            window.Height = 400;
            HeadlessTouch.Present();
            Assert.InRange(panel.Bounds.Height, 1, map.Bounds.Height * 0.45);
            ScrollViewer results = panel.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroll => scroll.Content is ItemsControl);
            Assert.True(results.Extent.Height > results.Viewport.Height);
            Button last = panel.GetVisualDescendants().OfType<Button>()
                .Last(button => button.CommandParameter is PlaceSearchRow);
            using HeadlessTouch touch = new(window);
            Avalonia.Point target = await touch.TargetAsync(last);
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            HeadlessTouch.Present();
            Assert.Equal("node/20", search.SelectedResult!.SourceId);
            Assert.False(search.IsOpen);
            Assert.Empty(vm.Points);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(320, 640)]
    [InlineData(412, 860)]
    [InlineData(800, 420)]
    [InlineData(1280, 850)]
    public async Task SearchPanelKeepsZoomAvailableThroughPhoneGesturesOrDesktopButtons(int width, int height)
    {
        using PlaceSearchViewModel search = new(new SearchFixture());
        MemoryData data = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        using MapViewModel vm = new(new NavigationHost(), session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            vm.AddMode = true;
            MapOverlayControlsView overlay = view.FindControl<MapOverlayControlsView>("MapOverlay")!;
            using HeadlessTouch touch = new(window);
            foreach (bool open in new[] { false, true })
            {
                if (open)
                {
                    await search.Open.Execute().ToTask();
                    search.Query = "Город";
                    await search.Completion;
                    Assert.NotEmpty(search.Results);
                }
                if (width < 760)
                {
                    Assert.False(overlay.FindControl<Button>("ZoomInButton")!.IsEffectivelyVisible);
                    Assert.False(overlay.FindControl<Button>("ZoomOutButton")!.IsEffectivelyVisible);
                    double before = map.Map.Navigator.Viewport.Resolution;
                    touch.Pinch(map, 2);
                    await HeadlessTouch.UntilAsync(() => map.Map.Navigator.Viewport.Resolution < before,
                        "The phone pinch gesture did not change the scale.");
                    Assert.Empty(vm.Points);
                    continue;
                }
                foreach (string name in new[] { "ZoomInButton", "ZoomOutButton" })
                {
                    Button zoom = overlay.FindControl<Button>(name)!;
                    Assert.True(zoom.IsEffectivelyVisible);
                    Avalonia.Point target = await touch.TargetAsync(zoom);
                    double before = map.Map.Navigator.Viewport.Resolution;
                    window.MouseDown(target, Avalonia.Input.MouseButton.Left);
                    window.MouseUp(target, Avalonia.Input.MouseButton.Left);
                    await HeadlessTouch.UntilAsync(() => name == "ZoomInButton"
                        ? map.Map.Navigator.Viewport.Resolution < before
                        : map.Map.Navigator.Viewport.Resolution > before,
                        "The map zoom control did not change the scale.");
                    Assert.Empty(vm.Points);
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(412, 860)]
    [InlineData(1024, 768)]
    public async Task SearchSelectionHighlightsMappedGeometryFramesItAndPreservesRoutePoints(int width, int height)
    {
        using PlaceSearchViewModel search = new(new SearchFixture());
        NavigationHost host = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        MemoryData data = new();
        using MapViewModel vm = new(host, session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl control = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await vm.AddPoint.Execute(TestData.P(10, 10)).ToTask();
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await search.Completion;
        await search.Choose.Execute(search.Results[0]).ToTask();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Single(vm.Points);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Assert.Equal(2, selection.Features.Count());
        GeometryFeature outline = selection.Features.OfType<GeometryFeature>().First();
        Assert.IsType<LineString>(outline.Geometry);
        Assert.True(control.Map.Navigator.Viewport.Resolution < 10);
        Viewport selectedViewport = control.Map.Navigator.Viewport;
        search.Query = "Новый запрос в закрытом поиске";
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(selectedViewport.CenterX, control.Map.Navigator.Viewport.CenterX);
        await search.ClearSelection.Execute().ToTask();
        Assert.Empty(selection.Features);
        Assert.False(search.HasSelection);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(412, 860, 0)]
    [InlineData(412, 860, 30)]
    [InlineData(412, 860, 45)]
    [InlineData(412, 860, 90)]
    [InlineData(412, 860, 135)]
    [InlineData(412, 860, 180)]
    [InlineData(412, 860, 270)]
    [InlineData(1024, 768, 45)]
    public void SearchSelectionFitsEveryProjectedCornerWhilePreservingRotation(int width, int height, double rotation)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        Window window = new() { Content = control, Width = width, Height = height };
        window.Show();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        adapter.InitializeViewport();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        control.Map.Navigator.SetViewport(control.Map.Navigator.Viewport with { Rotation = rotation }, 0);
        // Approximately 10 km north/south and 100 m east/west in projected metres.
        // A quarter-turn moves its long axis onto the phone's narrow screen axis.
        PlaceSearchResult result = NarrowArea(27);

        adapter.SetSearchResult(result);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(rotation, viewport.Rotation, 6);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Coordinate[] coordinates = selection.Features.OfType<GeometryFeature>()
            .SelectMany(feature => feature.Geometry!.Coordinates).ToArray();
        Assert.NotEmpty(coordinates);
        AssertScreenContainment(viewport, coordinates);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(26.001, 54, 45, false)]
    [InlineData(26.001, 54, 45, true)]
    [InlineData(27.9981, 54, 45, false)]
    [InlineData(27, 53.001, 135, false)]
    [InlineData(27, 54.9463, 315, false)]
    [InlineData(26.001, 53.001, 45, false)]
    [InlineData(27.9981, 54.9463, 225, false)]
    [InlineData(26, 54, 45, false)]
    public void BoundarySearchFitsFinalLimitedViewportWithoutResettingRotation(
        double west, double south, double rotation, bool beforeLayout)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        adapter.InitializeViewport();
        Window window = new() { Content = control, Width = 412, Height = 860 };
        if (!beforeLayout)
        {
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        control.Map.Navigator.SetViewport(control.Map.Navigator.Viewport with { Rotation = rotation }, 0);
        adapter.SetSearchResult(NarrowArea(west, south));
        if (beforeLayout)
        {
            window.Show();
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(rotation, viewport.Rotation, 6);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Coordinate[] coordinates = selection.Features.OfType<GeometryFeature>()
            .SelectMany(feature => feature.Geometry!.Coordinates).ToArray();
        Assert.NotEmpty(coordinates);
        AssertScreenContainment(viewport, coordinates);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackageSizedGeometryAndCornerMarkerFitTheFinalOverview(bool markerOnly)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        Window window = new() { Content = control, Width = 412, Height = 860 };
        window.Show();
        adapter.InitializeViewport();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        control.Map.Navigator.SetViewport(control.Map.Navigator.Viewport with { Rotation = 45 }, 0);
        GeometryFactory factory = new();
        Geometry geometry = markerOnly ? factory.CreatePoint(new Coordinate(26, 55))
            : factory.CreatePolygon([new Coordinate(26, 53), new Coordinate(28, 53),
                new Coordinate(28, 55), new Coordinate(26, 55), new Coordinate(26, 53)]);
        PlaceSearchResult result = new("relation/102", PlaceKind.Settlement, "Граница пакета",
            "Геометрическая фикстура", "", new WKBWriter().Write(geometry), new(26, 53, 28, 55),
            markerOnly ? new(55, 26) : new(54, 27), "Отмеченная точка");

        adapter.SetSearchResult(result);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(45, viewport.Rotation, 6);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Coordinate[] coordinates = selection.Features.OfType<GeometryFeature>()
            .SelectMany(feature => feature.Geometry!.Coordinates).ToArray();
        Assert.NotEmpty(coordinates);
        AssertScreenContainment(viewport, coordinates);
        window.Close();
    }

    [AvaloniaFact]
    public void ImpossibleFocusBeforeLayoutKeepsTheRestoredCameraAndReportsTheResult()
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        Coordinate center = MapsuiMapAdapter.Project(new(54.1, 27.1));
        MapViewportState saved = new(center.X, center.Y, 100, 30);
        adapter.InitializeViewport(saved);
        PlaceSearchResult? failure = null;
        using IDisposable subscription = adapter.SearchFocusFailedStream.Subscribe(result => failure = result);
        PlaceSearchResult outside = NarrowArea(29);
        adapter.SetSearchResult(outside);
        Assert.Same(outside, failure);
        Window window = new() { Content = control, Width = 412, Height = 860 };

        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(saved.CenterX, viewport.CenterX, 6);
        Assert.Equal(saved.CenterY, viewport.CenterY, 6);
        Assert.Equal(saved.Resolution, viewport.Resolution, 6);
        Assert.Equal(saved.Rotation, viewport.Rotation, 6);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Assert.Empty(selection.Features);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableFocusUnderAnActiveCameraConstraintReportsFailure(bool beforeLayout)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        adapter.InitializeViewport();
        Window window = new() { Content = control, Width = 412, Height = 860 };
        if (!beforeLayout)
        {
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        control.Map.Navigator.SetViewport(control.Map.Navigator.Viewport with { Resolution = 1, Rotation = 45 }, 0);
        Viewport fixedCamera = control.Map.Navigator.Viewport;
        control.Map.Navigator.Limiter = new FixedCameraLimiter(fixedCamera);
        PlaceSearchResult? failure = null;
        using IDisposable subscription = adapter.SearchFocusFailedStream.Subscribe(result => failure = result);
        PlaceSearchResult result = NarrowArea(26.001);
        adapter.SetSearchResult(result);
        if (beforeLayout)
        {
            window.Show();
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Same(result, failure);
        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(fixedCamera.CenterX, viewport.CenterX);
        Assert.Equal(fixedCamera.CenterY, viewport.CenterY);
        Assert.Equal(fixedCamera.Resolution, viewport.Resolution);
        Assert.Equal(fixedCamera.Rotation, viewport.Rotation);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Assert.Empty(selection.Features);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("geometry")]
    [InlineData("false-bounds")]
    [InlineData("marker")]
    public async Task ImpossibleSearchFocusReportsFailureWithoutChangingCameraOrRoute(string scenario)
    {
        PlaceSearchResult outside = scenario switch
        {
            "marker" => PlaceSearchViewModelTests.Result("way/1", "Город") with { Coordinate = new(54, 29) },
            "false-bounds" => NarrowArea(29) with { Bounds = new(27, 54, 27.002, 54.001), Coordinate = TestData.P(50, 0) },
            _ => NarrowArea(29)
        };
        using PlaceSearchViewModel search = new(new SearchFixture(firstResult: outside));
        NavigationHost host = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        MemoryData data = new();
        using MapViewModel vm = new(host, session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((map, bounds) => new MapsuiMapAdapter(map, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl control = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = 412, Height = 860 };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await vm.AddPoint.Execute(TestData.P(10, 10)).ToTask();
        await search.Open.Execute().ToTask();
        search.Query = "Место";
        await search.Completion;
        Viewport previous = control.Map.Navigator.Viewport;

        await search.Choose.Execute(search.Results[0]).ToTask();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Null(search.SelectedResult);
        Assert.True(search.IsOpen);
        Assert.Contains("целиком", search.Status);
        Assert.Equal(previous, control.Map.Navigator.Viewport);
        Assert.Single(vm.Points);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        Assert.Empty(selection.Features);
        search.Query = "Садовая";
        await search.Completion;
        await search.Choose.Execute(search.Results[1]).ToTask();
        Assert.Equal("way/2", search.SelectedResult!.SourceId);
        Assert.False(search.IsOpen);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SearchBeforeFirstLayoutKeepsLatestFocusOrRestoresOverviewWhenCleared(bool clear)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        adapter.InitializeViewport();
        double rotation = clear ? 0 : 90;
        control.Map.Navigator.SetViewport(control.Map.Navigator.Viewport with { Rotation = rotation }, 0);
        adapter.SetSearchResult(NarrowArea(26.4));
        adapter.SetSearchResult(NarrowArea(27.4));
        if (clear)
        {
            adapter.SetSearchResult(null);
        }
        Window window = new() { Content = control, Width = 412, Height = 860 };

        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(rotation, viewport.Rotation, 6);
        MemoryLayer selection = control.Map.Layers.OfType<MemoryLayer>().Single(layer => layer.Name == "Результат поиска");
        if (clear)
        {
            Assert.Empty(selection.Features);
            Coordinate lower = MapsuiMapAdapter.Project(new(53, 26));
            Coordinate upper = MapsuiMapAdapter.Project(new(55, 28));
            AssertScreenContainment(viewport, [lower, upper]);
        }
        else
        {
            Coordinate[] coordinates = selection.Features.OfType<GeometryFeature>()
                .SelectMany(feature => feature.Geometry!.Coordinates).ToArray();
            Assert.NotEmpty(coordinates);
            AssertScreenContainment(viewport, coordinates);
        }
        window.Close();
    }

    [AvaloniaFact]
    public void ClearingSearchBeforeFirstLayoutPreservesTheRestoredCamera()
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new GeoBounds(26, 53, 28, 55));
        Coordinate center = MapsuiMapAdapter.Project(new(54.1, 27.1));
        MapViewportState saved = new(center.X, center.Y, 100, 30);
        adapter.InitializeViewport(saved);
        adapter.SetSearchResult(NarrowArea(27.4));
        adapter.SetSearchResult(null);
        Window window = new() { Content = control, Width = 412, Height = 860 };

        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Viewport viewport = control.Map.Navigator.Viewport;
        Assert.Equal(saved.CenterX, viewport.CenterX, 6);
        Assert.Equal(saved.CenterY, viewport.CenterY, 6);
        Assert.Equal(saved.Resolution, viewport.Resolution, 6);
        Assert.Equal(saved.Rotation, viewport.Rotation, 6);
        window.Close();
    }

    [AvaloniaFact]
    public async Task InvalidIndexedGeometryShowsErrorWithoutChangingRouteOrThrowing()
    {
        using PlaceSearchViewModel search = new(new SearchFixture(invalid: true));
        NavigationHost host = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        MemoryData data = new();
        using MapViewModel vm = new(host, session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl control = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = 1024, Height = 768 };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await search.Completion;
        await search.Choose.Execute(search.Results[0]).ToTask();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Null(search.SelectedResult);
        Assert.True(search.IsOpen);
        Assert.Contains("геометри", search.Status);
        Assert.Empty(vm.Points);
        search.Query = "Садовая улица";
        await search.Completion;
        await search.Choose.Execute(search.Results[1]).ToTask();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal("way/2", search.SelectedResult!.SourceId);
        Assert.False(search.IsOpen);
        window.Close();
    }

    [AvaloniaFact]
    public async Task EscapeClosesSearchAndCancelsItsPendingRequest()
    {
        using PlaceSearchViewModel search = new(new SearchFixture());
        PlaceSearchView view = new() { ViewModel = search };
        Window window = new() { Content = view, Width = 412, Height = 860 };
        window.Show();
        await search.Open.Execute().ToTask();
        view.FindControl<TextBox>("PlaceQuery")!.Focus();
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
        Assert.False(search.IsOpen);
        window.Close();
    }

    private static PlaceSearchResult NarrowArea(double west, double south = 54)
    {
        double east = west + 0.0009;
        double north = south + 0.0527;
        Polygon geometry = new GeometryFactory().CreatePolygon([
            new Coordinate(west, south), new Coordinate(east, south),
            new Coordinate(east, north), new Coordinate(west, north), new Coordinate(west, south)]);
        return new("relation/101", PlaceKind.Settlement, "Условный участок",
            "Геометрическая фикстура", "", new WKBWriter().Write(geometry), new(west, south, east, north),
            new((south + north) / 2, west + 0.00045), "Точка внутри участка");
    }

    private static void AssertScreenContainment(Viewport viewport, IEnumerable<Coordinate> coordinates)
    {
        foreach (Coordinate coordinate in coordinates)
        {
            MPoint screen = viewport.WorldToScreen(coordinate.X, coordinate.Y);
            const double ScreenTolerancePixels = 0.001;
            Assert.InRange(screen.X, -ScreenTolerancePixels, viewport.Width + ScreenTolerancePixels);
            Assert.InRange(screen.Y, -ScreenTolerancePixels, viewport.Height + ScreenTolerancePixels);
        }
    }

    private sealed class FixedCameraLimiter(Viewport camera) : IViewportLimiter
    {
        public Viewport Limit(Viewport viewport, MRect? panBounds, MMinMax? zoomBounds) => viewport with
        {
            CenterX = camera.CenterX,
            CenterY = camera.CenterY,
            Resolution = camera.Resolution,
            Rotation = camera.Rotation
        };
    }

    private sealed class SearchFixture(bool invalid = false, PlaceSearchResult? firstResult = null) : IPlaceSearch
    {
        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaceSearchResponse(PlaceSearchAvailability.Available,
                [firstResult ?? PlaceSearchViewModelTests.Result("way/1", "Город") with
                { Wkb = invalid ? [1, 2] : PlaceSearchViewModelTests.Result("way/1", "Город").Wkb },
                PlaceSearchViewModelTests.Result("way/2", "Деревня")]));
    }

    private sealed class NamedPlaces : IPlaceSearch
    {
        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaceSearchResponse(PlaceSearchAvailability.Available,
                [PlaceSearchViewModelTests.Result(query == "Минск" ? "node/1" : "node/2", "Беларусь") with
                { Kind = PlaceKind.Settlement, Name = query }]));
    }

    private sealed class ManyPlaces : IPlaceSearch
    {
        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaceSearchResponse(PlaceSearchAvailability.Available,
                Enumerable.Range(1, 20).Select(index => PlaceSearchViewModelTests.Result($"node/{index}",
                    $"Минск — населённый пункт с длинным названием {index}")).ToArray()));
    }
}
