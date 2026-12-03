using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Extensions;
using Mapsui.Nts;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class PlaceSearchUiTests
{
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

    private static PlaceSearchResult NarrowArea(double west)
    {
        double east = west + 0.0009;
        Polygon geometry = new GeometryFactory().CreatePolygon([
            new Coordinate(west, 54), new Coordinate(east, 54),
            new Coordinate(east, 54.0527), new Coordinate(west, 54.0527), new Coordinate(west, 54)]);
        return new("relation/101", PlaceKind.Settlement, "Условный участок",
            "Геометрическая фикстура", "", new WKBWriter().Write(geometry), new(west, 54, east, 54.0527),
            new(54.02635, west + 0.00045), "Точка внутри участка");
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

    private sealed class SearchFixture(bool invalid = false) : IPlaceSearch
    {
        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaceSearchResponse(PlaceSearchAvailability.Available,
                [PlaceSearchViewModelTests.Result("way/1", "Город") with
                { Wkb = invalid ? [1, 2] : PlaceSearchViewModelTests.Result("way/1", "Город").Wkb },
                PlaceSearchViewModelTests.Result("way/2", "Деревня")]));
    }
}
