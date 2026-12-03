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
using Mapsui.Nts;
using NetTopologySuite.Geometries;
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

    private sealed class SearchFixture(bool invalid = false) : IPlaceSearch
    {
        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(new PlaceSearchResponse(PlaceSearchAvailability.Available,
                [PlaceSearchViewModelTests.Result("way/1", "Город") with
                { Wkb = invalid ? [1, 2] : PlaceSearchViewModelTests.Result("way/1", "Город").Wkb },
                PlaceSearchViewModelTests.Result("way/2", "Деревня")]));
    }
}
